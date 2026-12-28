using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace SVN.Core
{
    /// <summary>
    /// Thread-safe dostęp do main-only API Unity (PlayerPrefs, ścieżki Application).
    ///
    /// ZASADY PROJEKTOWE:
    ///  1. Ścieżki Application.* — cache w zwykłych statycznych polach, jawne metody
    ///     resolve per ścieżka. Żadnych generycznych helperów z 'ref' + lambda.
    ///  2. PlayerPrefs — odczyt z puli: Enqueue + krótki grace (100 ms).
    ///     Fallback-wartości prefsów są kosmetyczne — default lepszy niż freeze.
    ///  3. Zapis: fire-and-forget z puli, natychmiastowy na main.
    /// </summary>
    public static class SVNPrefs
    {
        private static readonly TimeSpan PrefsGrace = TimeSpan.FromMilliseconds(100);
        private static readonly TimeSpan PathResolveTimeout = TimeSpan.FromSeconds(2);

        // ===================================================================
        //  PlayerPrefs
        // ===================================================================

        public static string GetString(string key, string defaultValue = "")
        {
            string fallback = defaultValue ?? string.Empty;
            if (string.IsNullOrEmpty(key) || SVNLogBridge.IsShuttingDown)
                return fallback;

            if (UnityMainThreadDispatcher.IsMainThread)
            {
                try { return PlayerPrefs.GetString(key, fallback); }
                catch { return fallback; }
            }

            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                UnityMainThreadDispatcher.Enqueue(() =>
                {
                    try { tcs.TrySetResult(PlayerPrefs.GetString(key, fallback)); }
                    catch (Exception ex) { tcs.TrySetException(ex); }
                });
            }
            catch
            {
                return fallback;
            }

            if (tcs.Task.Wait(PrefsGrace) && tcs.Task.Status == TaskStatus.RanToCompletion)
                return tcs.Task.Result ?? fallback;

            return fallback;
        }

        public static int GetInt(string key, int defaultValue = 0)
        {
            if (string.IsNullOrEmpty(key) || SVNLogBridge.IsShuttingDown)
                return defaultValue;

            if (UnityMainThreadDispatcher.IsMainThread)
            {
                try { return PlayerPrefs.GetInt(key, defaultValue); }
                catch { return defaultValue; }
            }

            var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                UnityMainThreadDispatcher.Enqueue(() =>
                {
                    try { tcs.TrySetResult(PlayerPrefs.GetInt(key, defaultValue)); }
                    catch (Exception ex) { tcs.TrySetException(ex); }
                });
            }
            catch
            {
                return defaultValue;
            }

            if (tcs.Task.Wait(PrefsGrace) && tcs.Task.Status == TaskStatus.RanToCompletion)
                return tcs.Task.Result;

            return defaultValue;
        }

        /// <summary>Zapis — na main thread natychmiastowy, z puli kolejkowany (fire-and-forget).</summary>
        public static void SetString(string key, string value)
        {
            if (string.IsNullOrEmpty(key) || SVNLogBridge.IsShuttingDown)
                return;

            string safeValue = value ?? string.Empty;

            if (UnityMainThreadDispatcher.IsMainThread)
            {
                try
                {
                    PlayerPrefs.SetString(key, safeValue);
                    PlayerPrefs.Save();
                }
                catch { }
                return;
            }

            try
            {
                UnityMainThreadDispatcher.Enqueue(() =>
                {
                    if (SVNLogBridge.IsShuttingDown) return;
                    try
                    {
                        PlayerPrefs.SetString(key, safeValue);
                        PlayerPrefs.Save();
                    }
                    catch { }
                });
            }
            catch { }
        }

        public static void DeleteKey(string key)
        {
            if (string.IsNullOrEmpty(key) || SVNLogBridge.IsShuttingDown)
                return;

            if (UnityMainThreadDispatcher.IsMainThread)
            {
                try
                {
                    PlayerPrefs.DeleteKey(key);
                    PlayerPrefs.Save();
                }
                catch { }
                return;
            }

            try
            {
                UnityMainThreadDispatcher.Enqueue(() =>
                {
                    if (SVNLogBridge.IsShuttingDown) return;
                    try
                    {
                        PlayerPrefs.DeleteKey(key);
                        PlayerPrefs.Save();
                    }
                    catch { }
                });
            }
            catch { }
        }

        // ===================================================================
        //  Ścieżki Application — cached przy pierwszym użyciu, potem zero kosztu.
        //  Jawne resolve per ścieżka; lambda (tylko w resolverze) woła WYŁĄCZNIE
        //  surowe Application.* — nigdy te property → brak rekursji.
        // ===================================================================

        private static string _persistentDataPath;
        private static string _temporaryCachePath;
        private static readonly object PathsLock = new object();

        public static string PersistentDataPath
        {
            get
            {
                string cached = Volatile.Read(ref _persistentDataPath);
                if (cached != null) return cached;

                lock (PathsLock)
                {
                    if (_persistentDataPath != null) return _persistentDataPath;

                    string resolved = UnityMainThreadDispatcher.IsMainThread
                        ? Application.persistentDataPath
                        : ResolveViaDispatcher(nameof(Application.persistentDataPath));

                    Volatile.Write(ref _persistentDataPath, resolved);
                    return resolved;
                }
            }
        }

        public static string TemporaryCachePath
        {
            get
            {
                string cached = Volatile.Read(ref _temporaryCachePath);
                if (cached != null) return cached;

                lock (PathsLock)
                {
                    if (_temporaryCachePath != null) return _temporaryCachePath;

                    string resolved = UnityMainThreadDispatcher.IsMainThread
                        ? Application.temporaryCachePath
                        : ResolveViaDispatcher(nameof(Application.temporaryCachePath));

                    Volatile.Write(ref _temporaryCachePath, resolved);
                    return resolved;
                }
            }
        }

        /// <summary>
        /// Odczyt main-only property przez dispatcher (blokująco z limitem —
        /// ścieżki resolve'ują się RAZ w życiu procesu i wyłącznie z fallbacku
        /// bootstrapowego, nigdy w cyklu z managerLock). Switch po NAZWIE —
        /// jawnie, bez delegat-generyki; każda gałąź woła surowe API i NIC więcej.
        /// </summary>
        private static string ResolveViaDispatcher(string propertyName)
        {
            if (SVNLogBridge.IsShuttingDown)
                throw new OperationCanceledException($"SVNPrefs: shutting down while resolving '{propertyName}'.");

            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

            UnityMainThreadDispatcher.Enqueue(() =>
            {
                try
                {
                    string result = propertyName switch
                    {
                        nameof(Application.persistentDataPath) => Application.persistentDataPath,
                        nameof(Application.temporaryCachePath) => Application.temporaryCachePath,
                        _ => null
                    };
                    tcs.TrySetResult(result);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });

            if (!tcs.Task.Wait(PathResolveTimeout))
                throw new InvalidOperationException($"SVNPrefs: timeout resolving '{propertyName}' via dispatcher.");

            if (tcs.Task.Status == TaskStatus.RanToCompletion && tcs.Task.Result != null)
                return tcs.Task.Result;

            if (tcs.Task.Status == TaskStatus.Faulted)
                throw tcs.Task.Exception?.GetBaseException()
                    ?? new InvalidOperationException($"SVNPrefs: '{propertyName}' resolution failed.");

            throw new InvalidOperationException($"SVNPrefs: '{propertyName}' resolved to null.");
        }
    }
}
