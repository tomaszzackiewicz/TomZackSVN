using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace SVN.Core
{
    /// <summary>
    /// Thread-safe dostęp do main-only API 【entity-Unity¦canonical_name=Unity】 (PlayerPrefs, ścieżki Application).
    ///
    /// ZASADY PROJEKTOWE:
    ///  1. Ścieżki Application.*: cache w zwykłych statycznych polach, jawne metody
    ///     resolve per ścieżka. Żadnych generycznych helperów z 'ref' + lambda.
    ///  2. PlayerPrefs: cache w pamięci procesu. Odczyt trafiający w cache nie
    ///     dotyka dispatchera. Miss z puli: Enqueue + krótki grace (100 ms),
    ///     czyli oczekiwanie do następnej klatki, więc znane klucze warto
    ///     wczytać wcześniej przez WarmUpStrings na głównym wątku.
    ///  3. Zapis: cache aktualizowany natychmiast na wywołującym wątku,
    ///     PlayerPrefs fire-and-forget z puli, natychmiastowy na main.
    ///     Dla kluczy SVNPrefs jedynym piszącym jest SVNPrefs, inaczej
    ///     cache trzymałby starą wartość.
    /// </summary>
    public static class SVNPrefs
    {
        private static readonly TimeSpan PrefsGrace = TimeSpan.FromMilliseconds(100);
        private static readonly TimeSpan PathResolveTimeout = TimeSpan.FromSeconds(2);

        // ===================================================================
        //  PlayerPrefs, cache w pamięci. Wartość null w słowniku znaczy
        //  "klucz sprawdzony, nie istnieje", więc GetString zwraca wtedy
        //  default wywołującego, a nie pusty string z warmupu.
        // ===================================================================

        private static readonly object PrefsCacheLock = new object();
        private static readonly Dictionary<string, string> StringCache =
            new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly Dictionary<string, int?> IntCache =
            new Dictionary<string, int?>(StringComparer.Ordinal);

        private static string ReadStringOnMain(string key)
        {
            // Tylko główny wątek. HasKey odróżnia brak klucza od pustej wartości.
            return PlayerPrefs.HasKey(key)
                ? PlayerPrefs.GetString(key, string.Empty)
                : null;
        }

        private static int? ReadIntOnMain(string key)
        {
            return PlayerPrefs.HasKey(key)
                ? PlayerPrefs.GetInt(key, 0)
                : (int?)null;
        }

        private static void StoreString(string key, string value)
        {
            lock (PrefsCacheLock)
                StringCache[key] = value;
        }

        private static void StoreInt(string key, int? value)
        {
            lock (PrefsCacheLock)
                IntCache[key] = value;
        }

        /// <summary>
        /// Wczytuje klucze do cache jednym przejściem. Na głównym wątku
        /// kosztuje tyle, co same PlayerPrefs, czyli praktycznie zero.
        /// Z puli to jedno oczekiwanie na klatkę za wszystkie klucze naraz,
        /// zamiast jednego na klucz.
        /// </summary>
        public static void WarmUpStrings(params string[] keys)
        {
            if (keys == null || keys.Length == 0 || SVNLogBridge.IsShuttingDown)
                return;

            var unique = new List<string>(keys.Length);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string key in keys)
            {
                if (!string.IsNullOrEmpty(key) && seen.Add(key))
                    unique.Add(key);
            }
            if (unique.Count == 0)
                return;

            if (UnityMainThreadDispatcher.IsMainThread)
            {
                try
                {
                    var values = new List<KeyValuePair<string, string>>(unique.Count);
                    foreach (string key in unique)
                        values.Add(new KeyValuePair<string, string>(key, ReadStringOnMain(key)));

                    lock (PrefsCacheLock)
                    {
                        foreach (var pair in values)
                            StringCache[pair.Key] = pair.Value;
                    }
                }
                catch { }
                return;
            }

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                UnityMainThreadDispatcher.Enqueue(() =>
                {
                    try
                    {
                        var values = new List<KeyValuePair<string, string>>(unique.Count);
                        foreach (string key in unique)
                            values.Add(new KeyValuePair<string, string>(key, ReadStringOnMain(key)));

                        lock (PrefsCacheLock)
                        {
                            foreach (var pair in values)
                                StringCache[pair.Key] = pair.Value;
                        }
                        tcs.TrySetResult(true);
                    }
                    catch (Exception ex) { tcs.TrySetException(ex); }
                });
            }
            catch
            {
                return;
            }

            // Timeout nie szkodzi: akcja i tak wykona się na głównym wątku
            // i wypełni cache dla kolejnych odczytów.
            tcs.Task.Wait(PrefsGrace);
        }

        public static string GetString(string key, string defaultValue = "")
        {
            string fallback = defaultValue ?? string.Empty;
            if (string.IsNullOrEmpty(key) || SVNLogBridge.IsShuttingDown)
                return fallback;

            lock (PrefsCacheLock)
            {
                if (StringCache.TryGetValue(key, out string cached))
                    return cached ?? fallback;
            }

            if (UnityMainThreadDispatcher.IsMainThread)
            {
                try
                {
                    string raw = ReadStringOnMain(key);
                    StoreString(key, raw);
                    return raw ?? fallback;
                }
                catch { return fallback; }
            }

            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                UnityMainThreadDispatcher.Enqueue(() =>
                {
                    try
                    {
                        string raw = ReadStringOnMain(key);
                        StoreString(key, raw);
                        tcs.TrySetResult(raw ?? fallback);
                    }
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

            lock (PrefsCacheLock)
            {
                if (IntCache.TryGetValue(key, out int? cached))
                    return cached ?? defaultValue;
            }

            if (UnityMainThreadDispatcher.IsMainThread)
            {
                try
                {
                    int? raw = ReadIntOnMain(key);
                    StoreInt(key, raw);
                    return raw ?? defaultValue;
                }
                catch { return defaultValue; }
            }

            var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                UnityMainThreadDispatcher.Enqueue(() =>
                {
                    try
                    {
                        int? raw = ReadIntOnMain(key);
                        StoreInt(key, raw);
                        tcs.TrySetResult(raw ?? defaultValue);
                    }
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

        /// <summary>Zapis: cache od razu, PlayerPrefs na main natychmiastowy, z puli kolejkowany (fire-and-forget).</summary>
        public static void SetString(string key, string value)
        {
            if (string.IsNullOrEmpty(key) || SVNLogBridge.IsShuttingDown)
                return;

            string safeValue = value ?? string.Empty;

            lock (PrefsCacheLock)
            {
                StringCache[key] = safeValue;
                IntCache.Remove(key);
            }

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

            lock (PrefsCacheLock)
            {
                StringCache[key] = null;
                IntCache[key] = null;
            }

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
        //  Ścieżki Application: cached przy pierwszym użyciu, potem zero kosztu.
        //  Jawne resolve per ścieżka; lambda (tylko w resolverze) woła WYŁĄCZNIE
        //  surowe Application.*, nigdy te property, więc brak rekursji.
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
        /// Odczyt main-only property przez dispatcher (blokująco z limitem,
        /// ścieżki resolve'ują się RAZ w życiu procesu i wyłącznie z fallbacku
        /// bootstrapowego, nigdy w cyklu z managerLock). Switch po NAZWIE,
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