using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using static SVN.Core.SVNCommitPathHelpers;

namespace SVN.Core
{
    public sealed class SVNCommitPreview
    {
        private readonly SVNUI _ui;
        private readonly SVNManager _manager;
        private readonly SVNCommitUi _uiHelper;
        private readonly Func<bool> _isInactive;
        private readonly Func<bool> _tryEnterProcessing;
        private readonly Action _exitProcessing;

        public SVNCommitPreview(
            SVNUI ui,
            SVNManager manager,
            SVNCommitUi uiHelper,
            Func<bool> isInactive,
            Func<bool> tryEnterProcessing,
            Action exitProcessing)
        {
            _ui = ui;
            _manager = manager;
            _uiHelper = uiHelper;
            _isInactive = isInactive ?? (() => false);
            _tryEnterProcessing = tryEnterProcessing ?? (() => false);
            _exitProcessing = exitProcessing ?? (() => { });
        }

        public async void ShowWhatWillBeCommitted()
        {
            if (_isInactive() || !_tryEnterProcessing()) return;
            try { await ShowWhatWillBeCommittedAsync().ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { SVNLogBridge.LogError($"[Commit] ShowWhatWillBeCommitted failed: {ex.Message}"); }
            finally { try { _exitProcessing(); } catch { } }
        }

        private async Task ShowWhatWillBeCommittedAsync()
        {
            string root = NormalizeRootForRunner(_manager?.WorkingDir);
            if (string.IsNullOrWhiteSpace(root)) return;

            // includeIgnored: false - wczesniej domyslne true robilo status
            // --no-ignore i listowalo cale Library/Temp tylko po to, zeby
            // odfiltrowac status I, ktorego i tak nie pokazujemy.
            var statusDict = await SvnRunner.GetFullStatusDictionaryAsync(root, includeIgnored: false)
                .ConfigureAwait(false);
            if (_isInactive() || !SameRoot(root, _manager?.WorkingDir)) return;

            var items = new List<(string Path, string Status)>();
            if (statusDict != null)
            {
                foreach (var pair in statusDict)
                {
                    string status = NormalizeStatus(pair.Value.status);
                    if (!StatusIn(status, DisplayStatuses)) continue;
                    string path = pair.Key?.Replace('\\', '/').Trim();
                    if (string.IsNullOrWhiteSpace(path)) continue;
                    items.Add((path, status));
                }
            }

            string text = BuildPreviewText(items, header: "<b>Current working copy changes:</b>",
                payloadBytes: null, conflictsSkippedNote: false);
            PostToConsole(text, append: true, root);
        }

        public async void RefreshCommitList()
        {
            if (_isInactive() || !_tryEnterProcessing()) return;

            try { await RefreshCommitListAsync().ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { SVNLogBridge.LogError($"[Commit] RefreshCommitList failed: {ex.Message}"); }
            finally { try { _exitProcessing(); } catch { } }
        }

        private async Task RefreshCommitListAsync()
        {
            string root = NormalizeRootForRunner(_manager?.WorkingDir);
            if (string.IsNullOrWhiteSpace(root))
            {
                RenderCommitList(null, 0);
                return;
            }

            var statusDict = await SVNStatus.GetChangesDictionaryAsync(root, true).ConfigureAwait(false);
            if (_isInactive() || !SameRoot(root, _manager?.WorkingDir)) return;

            var items = new List<SvnTreeElement>();
            long totalSize = 0;

            if (statusDict != null)
            {
                foreach (var pair in statusDict)
                {
                    string status = NormalizeStatus(pair.Value?.Status);
                    if (!StatusIn(status, DisplayStatuses)) continue;

                    string path = pair.Key?.Replace('\\', '/').Trim();
                    if (string.IsNullOrWhiteSpace(path)) continue;

                    bool isFolder = string.Equals(pair.Value?.Size, "DIR", StringComparison.OrdinalIgnoreCase);
                    long bytes = pair.Value != null && pair.Value.Bytes > 0 ? pair.Value.Bytes : 0;

                    items.Add(new SvnTreeElement
                    {
                        FullPath = path,
                        Status = status,
                        IsFolder = isFolder,
                        IsChecked = true,
                        Bytes = bytes,
                        Size = pair.Value?.Size ?? string.Empty
                    });

                    // Rozmiar bierzemy z danych statusu. Wczesniej kazdy plik
                    // byl ponownie statowany w Task.Run, mimo ze slownik juz
                    // mial policzone Bytes.
                    if (status != "!" && status != "D")
                        totalSize += bytes;
                }
            }

            RenderCommitList(items, totalSize);
        }

        public void RenderCommitList(List<SvnTreeElement> items, long totalSize)
        {
            if (_isInactive()) return;

            var normalized = new List<(string Path, string Status)>();
            if (items != null)
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in items)
                {
                    if (item == null || string.IsNullOrWhiteSpace(item.FullPath)) continue;
                    string path = item.FullPath.Replace('\\', '/').Trim();
                    if (!seen.Add(path)) continue;
                    normalized.Add((path, NormalizeStatus(item.Status)));
                }
            }

            string text = normalized.Count == 0
                ? "No changes to commit."
                : BuildPreviewText(normalized, header: null,
                    payloadBytes: Math.Max(0, totalSize), conflictsSkippedNote: true);

            PostToConsole(text, append: false, root: null);
        }

        // ================= RENDER =================

        private static string BuildPreviewText(
            List<(string Path, string Status)> items,
            string header,
            long? payloadBytes,
            bool conflictsSkippedNote)
        {
            // 4096 to tylko poczatkowa pojemnosc bufora, StringBuilder
            // rosnie sam. To nie jest limit wyswietlania.
            var sb = new StringBuilder(Math.Min(items.Count, 4096) * 48 + 256);

            if (!string.IsNullOrEmpty(header))
                sb.AppendLine(header);

            int conflicts = items.Count(x => x.Status == "C");
            int obstructed = items.Count(x => x.Status == "~");

            if (conflicts > 0)
            {
                sb.AppendLine($"<color={SVNColors.Error}><b>[!] {conflicts} UNRESOLVED CONFLICT(S) - resolve before committing!</b></color>");
                if (conflictsSkippedNote)
                    sb.AppendLine($"<color={SVNColors.Dim}><i>These will be skipped by Commit Selected. Use Resolve panel first.</i></color>");
            }
            if (obstructed > 0)
                sb.AppendLine($"<color={SVNColors.StatusObstructed}><b>[!] {obstructed} OBSTRUCTED ITEM(S) (~) - fix before committing!</b></color>");
            if (conflicts > 0 || obstructed > 0)
                sb.AppendLine();

            if (payloadBytes.HasValue)
            {
                sb.AppendLine($"<b>Files to be committed</b> (Payload: <color={SVNColors.Header}>{FormatCommitSize(payloadBytes.Value)}</color>):");
            }

            if (items.Count == 0)
            {
                sb.AppendLine("No changes to commit.");
                return sb.ToString();
            }

            var sorted = items
                .OrderBy(x => x.Status == "C" ? 0 : x.Status == "~" ? 1 : 2)
                .ThenBy(x => x.Path, StringComparer.OrdinalIgnoreCase);

            foreach (var item in sorted)
            {
                string color = SVNColors.GetStatusHex(item.Status);
                string path = EscapeForTmp(item.Path);
                string status = EscapeForTmp(item.Status);

                if (item.Status == "C")
                    sb.AppendLine($"<color={color}><b>[C]</b></color> {path}  <color={SVNColors.Error}><b>-&gt; RESOLVE FIRST</b></color>");
                else if (item.Status == "~")
                    sb.AppendLine($"<color={color}><b>[~]</b></color> {path}  <color={SVNColors.StatusObstructed}><b>-&gt; FIX FIRST</b></color>");
                else
                    sb.AppendLine($"<color={color}>[{status}]</color> {path}");
            }

            return sb.ToString();
        }

        private void PostToConsole(string text, bool append, string root)
        {
            if (_uiHelper == null || _isInactive()) return;

            _uiHelper.PostSafe(() =>
            {
                if (_isInactive()) return;
                // Projekt mogl sie zmienic, zanim UI wykonalo post.
                if (root != null && !SameRoot(root, _manager?.WorkingDir)) return;
                SVNLogBridge.UpdateUIField(_ui?.CommitConsoleContent, text, append: append);
            });
        }

        // ================= POMOCNICZE =================

        private static string NormalizeStatus(string status)
        {
            if (string.IsNullOrWhiteSpace(status)) return string.Empty;
            string trimmed = status.Trim();
            // Statusy SVN sa jednoznakowe; dluzsze etykiety (np. DIR) zostaja w calosci.
            return trimmed.Length == 1
                ? char.ToUpperInvariant(trimmed[0]).ToString()
                : trimmed.ToUpperInvariant();
        }

        private static string NormalizeRootForRunner(string root)
        {
            string normalized = NormalizeRoot(root) ?? string.Empty;
            if (normalized.Length == 2 && normalized[1] == ':')
                normalized += "/";
            return normalized;
        }

        private static bool SameRoot(string a, string b) =>
            string.Equals(NormalizeRootForRunner(a), NormalizeRootForRunner(b),
                StringComparison.OrdinalIgnoreCase);

        private static string EscapeForTmp(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            if (s.IndexOf('<') < 0 && s.IndexOf('>') < 0) return s;
            return s.Replace("<", "<noparse><</noparse>").Replace(">", "<noparse>></noparse>");
        }
    }
}
