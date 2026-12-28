using System;
using System.Threading;
using System.Threading.Tasks;

namespace SVN.Core
{
    public class AsyncReaderWriterLock : IDisposable
    {
        private readonly object _syncRoot = new();
        private SemaphoreSlim _writeSemaphore = new(1, 1);
        private SemaphoreSlim _readSemaphore = new(1, 1);
        private int _readers;
        private int _disposed;

        public async Task EnterReadAsync(CancellationToken token = default)
        {
            ThrowIfDisposed();

            SemaphoreSlim readSem;
            SemaphoreSlim writeSem;
            lock (_syncRoot)
            {
                ThrowIfDisposed();
                readSem = _readSemaphore;
                writeSem = _writeSemaphore;
            }

            await readSem.WaitAsync(token).ConfigureAwait(false);

            bool enteredWriteForFirstReader = false;
            try
            {
                int currentReaders = Volatile.Read(ref _readers) + 1;
                Volatile.Write(ref _readers, currentReaders);

                if (currentReaders == 1)
                {
                    await writeSem.WaitAsync(token).ConfigureAwait(false);
                    enteredWriteForFirstReader = true;
                }
            }
            catch
            {
                int decremented = Volatile.Read(ref _readers) - 1;
                if (decremented < 0) decremented = 0;
                Volatile.Write(ref _readers, decremented);

                if (enteredWriteForFirstReader)
                {
                    try { writeSem.Release(); }
                    catch (SemaphoreFullException) { }
                    catch (ObjectDisposedException) { }
                }
                throw;
            }
            finally
            {
                try { readSem.Release(); }
                catch (SemaphoreFullException) { }
                catch (ObjectDisposedException) { }
            }
        }

        public void ExitRead()
        {
            if (Volatile.Read(ref _disposed) == 1) return;

            SemaphoreSlim readSem;
            SemaphoreSlim writeSem;
            lock (_syncRoot)
            {
                if (Volatile.Read(ref _disposed) == 1) return;
                readSem = _readSemaphore;
                writeSem = _writeSemaphore;
            }

            readSem.Wait();
            try
            {
                int currentReaders = Volatile.Read(ref _readers) - 1;
                if (currentReaders < 0) currentReaders = 0;
                Volatile.Write(ref _readers, currentReaders);

                if (currentReaders == 0)
                {
                    try { writeSem.Release(); }
                    catch (SemaphoreFullException) { }
                    catch (ObjectDisposedException) { }
                }
            }
            finally
            {
                try { readSem.Release(); }
                catch (SemaphoreFullException) { }
                catch (ObjectDisposedException) { }
            }
        }

        public async Task ExitReadAsync(CancellationToken token = default)
        {
            if (Volatile.Read(ref _disposed) == 1) return;

            SemaphoreSlim readSem;
            SemaphoreSlim writeSem;
            lock (_syncRoot)
            {
                if (Volatile.Read(ref _disposed) == 1) return;
                readSem = _readSemaphore;
                writeSem = _writeSemaphore;
            }

            await readSem.WaitAsync(token).ConfigureAwait(false);
            try
            {
                int currentReaders = Volatile.Read(ref _readers) - 1;
                if (currentReaders < 0) currentReaders = 0;
                Volatile.Write(ref _readers, currentReaders);

                if (currentReaders == 0)
                {
                    try { writeSem.Release(); }
                    catch (SemaphoreFullException) { }
                    catch (ObjectDisposedException) { }
                }
            }
            finally
            {
                try { readSem.Release(); }
                catch (SemaphoreFullException) { }
                catch (ObjectDisposedException) { }
            }
        }

        public async Task EnterWriteAsync(CancellationToken token = default)
        {
            ThrowIfDisposed();

            SemaphoreSlim writeSem;
            lock (_syncRoot)
            {
                ThrowIfDisposed();
                writeSem = _writeSemaphore;
            }

            await writeSem.WaitAsync(token).ConfigureAwait(false);
        }

        public void ExitWrite()
        {
            if (Volatile.Read(ref _disposed) == 1) return;

            SemaphoreSlim writeSem;
            lock (_syncRoot)
            {
                if (Volatile.Read(ref _disposed) == 1) return;
                writeSem = _writeSemaphore;
            }

            try { writeSem.Release(); }
            catch (SemaphoreFullException) { }
            catch (ObjectDisposedException) { }
        }

        public void ResetForEditorReload()
        {
            SemaphoreSlim oldWrite;
            SemaphoreSlim oldRead;

            lock (_syncRoot)
            {
                oldWrite = _writeSemaphore;
                oldRead = _readSemaphore;

                _writeSemaphore = new SemaphoreSlim(1, 1);
                _readSemaphore = new SemaphoreSlim(1, 1);
                Volatile.Write(ref _readers, 0);
                Volatile.Write(ref _disposed, 0);
            }

            try { oldWrite?.Dispose(); } catch { }
            try { oldRead?.Dispose(); } catch { }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1)
                return;

            SemaphoreSlim oldWrite;
            SemaphoreSlim oldRead;

            lock (_syncRoot)
            {
                oldWrite = _writeSemaphore;
                oldRead = _readSemaphore;
                _writeSemaphore = null;
                _readSemaphore = null;
                Volatile.Write(ref _readers, 0);
            }

            try { oldWrite?.Dispose(); } catch { }
            try { oldRead?.Dispose(); } catch { }
            GC.SuppressFinalize(this);
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) == 1)
                throw new ObjectDisposedException(nameof(AsyncReaderWriterLock));
        }
    }
}
