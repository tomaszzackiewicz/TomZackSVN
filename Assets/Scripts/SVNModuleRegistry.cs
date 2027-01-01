using System;
using System.Collections.Generic;

namespace SVN.Core
{
    public sealed class SVNModuleRegistry
    {
        private readonly object _gate = new object();
        private readonly Dictionary<Type, SVNBase> _modules = new Dictionary<Type, SVNBase>();

        public int Count
        {
            get { lock (_gate) { return _modules.Count; } }
        }

        public void Clear()
        {
            lock (_gate) { _modules.Clear(); }
        }

        public void Register<T>(T module) where T : SVNBase
        {
            lock (_gate) { _modules[typeof(T)] = module; }
        }

        public T Get<T>() where T : SVNBase
        {
            lock (_gate)
            {
                if (_modules.TryGetValue(typeof(T), out var module))
                    return (T)module;
                return null;
            }
        }

        public void DisposeAll()
        {
            List<SVNBase> snapshot;
            lock (_gate)
            {
                snapshot = new List<SVNBase>(_modules.Values);
                _modules.Clear();
            }

            for (int i = 0; i < snapshot.Count; i++)
            {
                if (snapshot[i] is IDisposable disposable)
                {
                    try { disposable.Dispose(); } catch { }
                }
            }
        }
    }
}