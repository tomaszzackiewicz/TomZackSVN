using System;
using System.Collections.Generic;
using System.Threading;

namespace SVN.Core
{
    public class RepoNode
    {
        public string Name { get; set; } = string.Empty;
        public string FullUrl { get; set; } = string.Empty;
        public bool IsDirectory { get; set; }
        public bool IsLoaded { get; set; }
        public bool IsExpanded { get; set; }
        public int Depth { get; set; }
        public RepoNode Parent { get; set; }
        public string LastChangedRev { get; set; } = string.Empty;
        public string LastChangedAuthor { get; set; } = string.Empty;
        public List<RepoNode> Children { get; set; } = new List<RepoNode>();

        public RepoBrowserItemUI UiInstance { get; set; }

        private int _isLoadingFlag; // 0 = idle, 1 = loading

        public bool IsLoading
        {
            get => Volatile.Read(ref _isLoadingFlag) == 1;
            set => Interlocked.Exchange(ref _isLoadingFlag, value ? 1 : 0);
        }

        /// <summary>
        /// Atomowo przełącza węzeł w stan ładowania. Zwraca false, jeśli inny wątek/klik już ładuje.
        /// </summary>
        public bool TryBeginLoading() =>
            Interlocked.CompareExchange(ref _isLoadingFlag, 1, 0) == 0;

        public void EndLoading() =>
            Interlocked.Exchange(ref _isLoadingFlag, 0);
    }
}
