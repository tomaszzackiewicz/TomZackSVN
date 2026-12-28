using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace SVN.Core
{
    // UWAGA: [Serializable] pozostaje dla kompatybilności, ale JsonUtility NIE
    // serializuje Dictionary — klasa jest wyłącznie runtime-cachesem.
    [Serializable]
    public class SVNLockCache
    {
        private readonly object _syncLock = new object();

        private Dictionary<string, SVNLockDetails> _locks =
            new Dictionary<string, SVNLockDetails>(StringComparer.OrdinalIgnoreCase);

        private DateTime _lastRefreshUtc = DateTime.MinValue;
        private long _lastRefreshTimestamp;

        /// <summary>
        /// Zwraca aktualny, niemodyfikowany przez cache snapshot blokad.
        /// Nie mutuj zwracanego słownika.
        /// </summary>
        public Dictionary<string, SVNLockDetails> Locks
        {
            get
            {
                lock (_syncLock)
                {
                    return _locks;
                }
            }
        }

        public DateTime LastRefreshUtc
        {
            get
            {
                lock (_syncLock)
                {
                    return _lastRefreshUtc;
                }
            }
        }

        public bool IsValid(double maxSeconds = 60.0)
        {
            if (maxSeconds <= 0.0 || double.IsNaN(maxSeconds) || double.IsInfinity(maxSeconds))
                return false;

            lock (_syncLock)
            {
                if (_lastRefreshTimestamp == 0)
                    return false;

                long now = Stopwatch.GetTimestamp();
                double elapsedSeconds = (double)(now - _lastRefreshTimestamp) / Stopwatch.Frequency;
                return elapsedSeconds >= 0.0 && elapsedSeconds < maxSeconds;
            }
        }

        public void Clear()
        {
            var empty = new Dictionary<string, SVNLockDetails>(StringComparer.OrdinalIgnoreCase);

            lock (_syncLock)
            {
                _locks = empty;
                _lastRefreshUtc = DateTime.MinValue;
                _lastRefreshTimestamp = 0;
            }
        }

        /// <summary>
        /// Atomowa podmiana zawartości i znacznika czasu pod jednym lockiem.
        /// Buduj nowy słownik lokalnie i przekaż — nie mutuj zwracanego przez Locks.
        /// </summary>
        public void ReplaceAll(IDictionary<string, SVNLockDetails> newLocks)
        {
            var snapshot = new Dictionary<string, SVNLockDetails>(StringComparer.OrdinalIgnoreCase);

            if (newLocks != null && newLocks.Count > 0)
            {
                foreach (var kvp in newLocks)
                {
                    if (string.IsNullOrWhiteSpace(kvp.Key) || kvp.Value == null)
                        continue;

                    string normalizedKey = kvp.Key.Replace('\\', '/').Trim().TrimStart('/');
                    if (normalizedKey.Length == 0)
                        continue;

                    snapshot[normalizedKey] = kvp.Value;
                }
            }

            DateTime utcNow = DateTime.UtcNow;
            long timestamp = Stopwatch.GetTimestamp();

            lock (_syncLock)
            {
                _locks = snapshot;
                _lastRefreshUtc = utcNow;
                _lastRefreshTimestamp = timestamp;
            }
        }

        public bool TryGetLock(string path, out SVNLockDetails details)
        {
            details = null;
            if (string.IsNullOrWhiteSpace(path))
                return false;

            string normalizedKey = path.Replace('\\', '/').Trim().TrimStart('/');
            if (normalizedKey.Length == 0)
                return false;

            Dictionary<string, SVNLockDetails> current;
            lock (_syncLock)
            {
                current = _locks;
            }

            return current.TryGetValue(normalizedKey, out details);
        }
    }

    [Serializable]
    public class SVNLockDetails
    {
        public string Path = string.Empty;
        public string FullPath = string.Empty;
        public string Owner = string.Empty;
        public string CreationDate = string.Empty;
        public string Comment = string.Empty;

        public SVNLockDetails Clone()
        {
            return new SVNLockDetails
            {
                Path = Path ?? string.Empty,
                FullPath = FullPath ?? string.Empty,
                Owner = Owner ?? string.Empty,
                CreationDate = CreationDate ?? string.Empty,
                Comment = Comment ?? string.Empty
            };
        }
    }
}
