using System;
using UnityEngine;

namespace SVN.Core
{
    public sealed class SVNCommitUi
    {
        private readonly SVNUI _ui;
        private readonly Func<bool> _isInactive;
        private readonly Action<Action> _postToMainThread;

        // TMP z bardzo dlugim tekstem robi sie wolny przy kazdym appendzie.
        // Po przekroczeniu limitu ucinamy poczatek loga do ostatniej czesci.
        private const int MaxLogChars = 80000;
        private const int KeepLogChars = 60000;

        public SVNCommitUi(SVNUI ui, Func<bool> isInactive, Action<Action> postToMainThread)
        {
            _ui = ui;
            _isInactive = isInactive ?? (() => false);
            _postToMainThread = postToMainThread ?? (action => action?.Invoke());
        }

        public void PostSafe(Action action)
        {
            if (action == null || SafeIsInactive()) return;

            try
            {
                _postToMainThread(() =>
                {
                    if (SafeIsInactive()) return;

                    try
                    {
                        action();
                    }
                    catch
                    {
                        // Zniszczony obiekt UI albo wyjatek w akcji nie moze
                        // wywalic kolejki dispatchera dla kolejnych akcji.
                    }
                });
            }
            catch
            {
                // Dispatcher moze juz nie istniec przy zamykaniu aplikacji.
            }
        }

        private bool SafeIsInactive()
        {
            try
            {
                return _isInactive();
            }
            catch
            {
                return true;
            }
        }

        public void Log(string msg)
        {
            // Tylko koncowe znaki nowej linii. Trim() zjadal wciecia
            // pierwszej linii, np. list sciezek z guarda.
            string normalized = msg?.TrimEnd('\r', '\n') ?? string.Empty;
            if (string.IsNullOrWhiteSpace(normalized)) return;

            PostSafe(() =>
            {
                var field = _ui?.CommitConsoleContent;
                if (field == null) return;

                SVNLogBridge.UpdateUIField(field, normalized + "\n", append: true);

                string text = field.text;
                if (text != null && text.Length > MaxLogChars)
                    field.text = TrimLogStart(text);
            });
        }

        private static string TrimLogStart(string text)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= KeepLogChars)
                return text ?? string.Empty;

            int start = text.Length - KeepLogChars;
            int newline = text.IndexOf('\n', start);
            if (newline >= 0 && newline + 1 < text.Length)
                start = newline + 1;

            return text.Substring(start);
        }

        public void ClearCommitConsole() => PostSafe(() =>
        {
            if (_ui?.CommitConsoleContent != null)
                _ui.CommitConsoleContent.text = string.Empty;
        });

        public void ShowProgressBar(float initialValue) => PostSafe(() =>
        {
            if (_ui?.OperationProgressBar == null) return;
            _ui.OperationProgressBar.gameObject.SetActive(true);
            _ui.OperationProgressBar.value = Mathf.Clamp01(initialValue);
        });

        public void UpdateProgress(float value) => PostSafe(() =>
        {
            if (_ui?.OperationProgressBar != null)
                _ui.OperationProgressBar.value = Mathf.Clamp01(value);
        });

        public void HideProgressBar() => PostSafe(() =>
        {
            if (_ui?.OperationProgressBar != null)
            {
                _ui.OperationProgressBar.value = 0f;
                _ui.OperationProgressBar.gameObject.SetActive(false);
            }
        });

        public void SetCommitCurrentFileText(string message)
        {
            if (string.IsNullOrWhiteSpace(message)) return;

            PostSafe(() =>
            {
                if (_ui?.CommitCurrentFileText != null)
                    _ui.CommitCurrentFileText.text = message;
            });
        }
    }
}