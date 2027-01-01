using System;
using System.Threading;

namespace SVN.Core
{
    public sealed class SVNCommitContext
    {
        private static readonly CancellationToken CanceledToken =
            CreateCanceledToken();

        public SVNUI Ui { get; }
        public SVNManager Manager { get; }
        public SVNCommitUi UiHelper { get; }
        public SVNCommitGuard Guard { get; }
        public SVNCommitLiveOutput LiveOutput { get; }
        public SVNCommitConflictCheck Conflicts { get; }
        public SVNCommitPreparation Preparation { get; }

        public Func<bool> IsInactive { get; }
        public Func<bool> IsProcessing { get; }
        public Func<bool> TryEnterProcessing { get; }
        public Action ExitProcessing { get; }
        public Func<CancellationTokenSource, CancellationToken> ReplaceCts { get; }
        public Action<CancellationTokenSource> ClearCts { get; }

        public bool HasRequiredDependencies =>
            Ui != null &&
            Manager != null &&
            UiHelper != null &&
            Guard != null &&
            LiveOutput != null &&
            Conflicts != null &&
            Preparation != null;

        public SVNCommitContext(
            SVNUI ui,
            SVNManager manager,
            SVNCommitUi uiHelper,
            SVNCommitGuard guard,
            SVNCommitLiveOutput liveOutput,
            SVNCommitConflictCheck conflicts,
            SVNCommitPreparation preparation,
            Func<bool> isInactive,
            Func<bool> isProcessing,
            Func<bool> tryEnterProcessing,
            Action exitProcessing,
            Func<CancellationTokenSource, CancellationToken> replaceCts,
            Action<CancellationTokenSource> clearCts)
        {
            Ui = ui;
            Manager = manager;
            UiHelper = uiHelper;
            Guard = guard;
            LiveOutput = liveOutput;
            Conflicts = conflicts;
            Preparation = preparation;

            IsInactive = () =>
                !HasRequiredDependencies ||
                SafeInvoke(isInactive, fallbackOnNull: false, fallbackOnException: true);

            IsProcessing = () =>
                SafeInvoke(isProcessing, fallbackOnNull: false, fallbackOnException: true);

            TryEnterProcessing = () =>
            {
                if (!HasRequiredDependencies || tryEnterProcessing == null)
                    return false;

                try
                {
                    return tryEnterProcessing();
                }
                catch (Exception ex)
                {
                    LogContextError("TryEnterProcessing", ex);
                    return false;
                }
            };

            ExitProcessing = () =>
            {
                if (exitProcessing == null)
                    return;

                try
                {
                    exitProcessing();
                }
                catch (Exception ex)
                {
                    // Exit jest wolany z finally operacji. Wyjatek tutaj
                    // nie moze przykryc oryginalnego bledu commita.
                    LogContextError("ExitProcessing", ex);
                }
            };

            ReplaceCts = localCts =>
            {
                if (localCts == null)
                    return CancellationToken.None;

                if (replaceCts == null)
                    return SafeToken(localCts);

                try
                {
                    return replaceCts(localCts);
                }
                catch (ObjectDisposedException)
                {
                    return CanceledToken;
                }
                catch (Exception ex)
                {
                    LogContextError("ReplaceCts", ex);
                    return SafeToken(localCts);
                }
            };

            ClearCts = localCts =>
            {
                if (localCts == null)
                    return;

                if (clearCts == null)
                {
                    SafeDispose(localCts);
                    return;
                }

                try
                {
                    clearCts(localCts);
                }
                catch (Exception ex)
                {
                    LogContextError("ClearCts", ex);
                    SafeDispose(localCts);
                }
            };
        }

        public void Log(string msg)
        {
            if (string.IsNullOrWhiteSpace(msg) || UiHelper == null)
                return;

            try
            {
                UiHelper.Log(msg);
            }
            catch
            {
                // UI moglo zostac zniszczone.
            }
        }

        public void SetCurrentFileText(string msg)
        {
            if (string.IsNullOrWhiteSpace(msg) || UiHelper == null)
                return;

            try
            {
                UiHelper.SetCommitCurrentFileText(msg);
            }
            catch
            {
                // Jak wyzej.
            }
        }

        private static bool SafeInvoke(
            Func<bool> func,
            bool fallbackOnNull,
            bool fallbackOnException)
        {
            if (func == null)
                return fallbackOnNull;

            try
            {
                return func();
            }
            catch
            {
                return fallbackOnException;
            }
        }

        private static CancellationToken SafeToken(
            CancellationTokenSource source)
        {
            if (source == null)
                return CancellationToken.None;

            try
            {
                return source.Token;
            }
            catch (ObjectDisposedException)
            {
                return CanceledToken;
            }
        }

        private static void SafeDispose(CancellationTokenSource source)
        {
            if (source == null)
                return;

            try
            {
                source.Dispose();
            }
            catch
            {
                // Dispose w finally nie moze rzucac dalej.
            }
        }

        private static CancellationToken CreateCanceledToken()
        {
            var source = new CancellationTokenSource();
            source.Cancel();
            return source.Token;
        }

        private static void LogContextError(string operation, Exception ex)
        {
            try
            {
                SVNLogBridge.LogErrorToOutput(
                    $"[Commit] Context {operation} failed: {ex.Message}");
            }
            catch
            {
                // Output log nie moze wywrocic operacji.
            }
        }
    }
}