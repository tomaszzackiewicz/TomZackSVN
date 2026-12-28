using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace SVN.Core
{
    public class SVNConflictCache
    {
        private readonly ConcurrentDictionary<string, SVNConflictData> _cache =
            new(StringComparer.OrdinalIgnoreCase);

        public SVNConflictData Get(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return null;

            _cache.TryGetValue(SVNPathUtilities.NormalizePath(path), out var data);
            return data;
        }

        public void AddOrUpdate(SVNConflictData data)
        {
            if (data == null || string.IsNullOrWhiteSpace(data.Path))
                return;

            string norm = SVNPathUtilities.NormalizePath(data.Path);
            data.Path = norm;
            _cache[norm] = data;
        }

        public void Remove(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;

            _cache.TryRemove(SVNPathUtilities.NormalizePath(path), out _);
        }

        public void Clear() => _cache.Clear();

        public IEnumerable<SVNConflictData> Values => _cache.Values;

        public void SynchronizeFrom(List<SVNConflictData> latest)
        {
            if (latest == null) return;

            if (latest.Count == 0)
            {
                _cache.Clear();
                return;
            }

            var valid = new HashSet<string>(latest.Count, StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < latest.Count; i++)
            {
                var c = latest[i];
                if (c == null || string.IsNullOrWhiteSpace(c.Path))
                    continue;

                string norm = SVNPathUtilities.NormalizePath(c.Path);
                c.Path = norm;
                _cache[norm] = c;
                valid.Add(norm);
            }

            foreach (var kvp in _cache)
            {
                if (!valid.Contains(kvp.Key))
                    _cache.TryRemove(kvp.Key, out _);
            }
        }
    }
}