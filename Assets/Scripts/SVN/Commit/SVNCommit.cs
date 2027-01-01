using System;
using System.Threading;
using System.Threading.Tasks;

namespace SVN.Core
{
    public class SVNCommit : SVNBase, IDisposable
    {
        private readonly SVNUI _ui;
        private readonly SVNManager _manager;

        private readonly object _stateLock = new object();
        private bool _isProcessing;
        private CancellationTokenSource _cts;
        private int _disposed;

        private readonly SVNCommitUi _uiHelper;
        private readonly SVNCommitGuard _guard;
        private readonly SVNCommitLiveOutput _liveOutput;
        private readonly SVNCommitConflictCheck _conflictCheck;
        private readonly SVNCommitPreview _preview;
        private readonly SVNCommitPreparation _preparation;
        private readonly SVNCommitContext _context;
        private readonly SVNCommitAllOperation _allOperation;
        private readonly SVNCommitSelectedOperation _selectedOperation;

        public SVNCommit(SVNUI ui, SVNManager manager)
            : base(ui, manager)
        {
            _ui = ui;
            _manager = manager;

            _uiHelper = new SVNCommitUi(
                ui,
                IsInactiveState,
                PostToMainThread);

            _guard = new SVNCommitGuard(
                manager,
                _uiHelper);

            _liveOutput = new SVNCommitLiveOutput(
                ui,
                manager,
                _uiHelper,
                IsInactiveState);

            _conflictCheck = new SVNCommitConflictCheck(
                manager,
                _uiHelper);

            _preview = new SVNCommitPreview(
                ui,
                manager,
                _uiHelper,
                IsInactiveState,
                TryEnterProcessing,
                ExitProcessing);

            _preparation = new SVNCommitPreparation(
                ui,
                manager,
                _uiHelper,
                _liveOutput,
                IsInactiveState,
                TryEnterProcessing,
                ExitProcessing,
                ReplaceCts,
                ClearCts,
                IsProcessingState);

            _context = new SVNCommitContext(
                ui,
                manager,
                _uiHelper,
                _guard,
                _liveOutput,
                _conflictCheck,
                _preparation,
                IsInactiveState,
                IsProcessingState,
                TryEnterProcessing,
                ExitProcessing,
                ReplaceCts,
                ClearCts);

            _allOperation = new SVNCommitAllOperation(_context);
            _selectedOperation = new SVNCommitSelectedOperation(_context);

            UnityMainThreadDispatcher.EnsureExists();

            PostToMainThread(() =>
            {
                if (svnUI?.OperationProgressBar != null)
                    svnUI.OperationProgressBar.gameObject.SetActive(false);
            });
        }

        public void CommitAll()
        {
            _allOperation.ExecuteEntry();
        }

        public Task CommitAllAsync()
        {
            return _allOperation.ExecuteAsync();
        }

        public void CommitSelected()
        {
            _selectedOperation.ExecuteEntry();
        }

        public Task ExecuteCommitSelected(string message)
        {
            return _selectedOperation.ExecuteAsync(message);
        }

        public void ExecuteRevertAllMissing()
        {
            _preparation.ExecuteRevertAllMissing();
        }

        public void ShowWhatWillBeCommitted()
        {
            _preview.ShowWhatWillBeCommitted();
        }

        public void CancelOperation()
        {
            CancellationTokenSource current;

            lock (_stateLock)
            {
                current = _cts;
            }

            TryCancel(current);
        }

        public void CancelCommit()
        {
            CancelOperation();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            CancelOperation();

            CancellationTokenSource current = null;

            lock (_stateLock)
            {
                if (!_isProcessing)
                {
                    current = _cts;
                    _cts = null;
                }
            }

            current?.Dispose();
        }

        private void PostToMainThread(Action action)
        {
            if (action == null)
                return;

            try
            {
                UnityMainThreadDispatcher.Enqueue(action);
            }
            catch
            {
                // Dispatcher może już nie istnieć przy zamykaniu aplikacji.
            }
        }

        private bool IsInactiveState()
        {
            return Volatile.Read(ref _disposed) != 0
                || _ui == null
                || _manager == null;
        }

        private bool IsProcessingState()
        {
            lock (_stateLock)
            {
                return _isProcessing;
            }
        }

        private bool TryEnterProcessing()
        {
            lock (_stateLock)
            {
                if (Volatile.Read(ref _disposed) != 0 || _isProcessing)
                    return false;

                _isProcessing = true;
            }

            IsProcessing = true;
            return true;
        }

        private void ExitProcessing()
        {
            lock (_stateLock)
            {
                _isProcessing = false;
            }

            IsProcessing = false;
        }

        private CancellationToken ReplaceCts(
            CancellationTokenSource localCts)
        {
            if (localCts == null)
                return CancellationToken.None;

            CancellationTokenSource previous;
            bool disposed;

            lock (_stateLock)
            {
                previous = _cts;
                _cts = localCts;
                disposed = Volatile.Read(ref _disposed) != 0;
            }

            if (previous != null && previous != localCts)
                TryCancel(previous);

            if (disposed)
                TryCancel(localCts);

            return localCts.Token;
        }

        private void ClearCts(CancellationTokenSource localCts)
        {
            if (localCts == null)
                return;

            lock (_stateLock)
            {
                if (_cts == localCts)
                    _cts = null;
            }

            localCts.Dispose();
        }

        private static void TryCancel(CancellationTokenSource source)
        {
            if (source == null)
                return;

            try
            {
                source.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }
}