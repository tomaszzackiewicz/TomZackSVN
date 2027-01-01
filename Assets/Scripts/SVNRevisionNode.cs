using System;
using System.Collections.Generic;
using System.Globalization;

namespace SVN.Core
{
    [Serializable]
    public class SVNChangedPath
    {
        public string Action;        // "A", "M", "D", "R" albo "" gdy nieznana
        public string Path;          // np. "/trunk/Assets/file.txt"
        public string Kind;          // "file", "dir" albo ""
        public string CopyFromPath;  // np. "/trunk", puste gdy brak
        public long CopyFromRev;     // 0 gdy brak

        public bool HasCopyFrom =>
            !string.IsNullOrEmpty(CopyFromPath) && CopyFromRev > 0;

        public SVNChangedPath()
        {
            Action = string.Empty;
            Path = string.Empty;
            Kind = string.Empty;
            CopyFromPath = string.Empty;
            CopyFromRev = 0;
        }

        public SVNChangedPath(string action, string path, string kind = null,
            string copyFromPath = null, long copyFromRev = 0)
        {
            Action = NormalizeAction(action);
            Path = NormalizeRepoPath(path);
            Kind = (kind ?? string.Empty).Trim().ToLowerInvariant();
            CopyFromPath = NormalizeRepoPath(copyFromPath);
            CopyFromRev = CopyFromPath.Length > 0 && copyFromRev > 0 ? copyFromRev : 0;
            if (CopyFromRev <= 0)
                CopyFromPath = string.Empty;
        }

        internal static string NormalizeAction(string action)
        {
            if (string.IsNullOrWhiteSpace(action))
                return string.Empty;

            string value = action.Trim().ToUpperInvariant();
            return value.Length == 1 && "AMDR".IndexOf(value[0]) >= 0
                ? value
                : string.Empty;
        }

        internal static string NormalizeRepoPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return string.Empty;

            return path.Trim().Replace('\\', '/');
        }

        public override string ToString()
        {
            string prefix = Action.Length > 0 ? Action + " " : string.Empty;
            string copy = HasCopyFrom ? $" (from {CopyFromPath}@{CopyFromRev})" : string.Empty;
            return prefix + Path + copy;
        }
    }

    [Serializable]
    public class SVNRevisionNode
    {
        public long Revision;
        public string Author;
        public string Date;
        public long DateUtcTicks;
        public string Message;

        // Stara lista samych ścieżek, zostaje dla zgodności z grafem.
        public List<string> ChangedPaths = new List<string>();

        // Nowa lista z akcją, kind i copy-from per ścieżka.
        public List<SVNChangedPath> ChangedPathEntries = new List<SVNChangedPath>();

        public bool HasMergeInfoChange;

        public string CopyFromPath; // "/trunk", puste gdy brak
        public long CopyFromRev;    // 1050, 0 gdy brak

        public bool HasCopyFrom =>
            !string.IsNullOrEmpty(CopyFromPath) && CopyFromRev > 0;

        public int ChangedPathCount
        {
            get
            {
                EnsureInitialized();
                return ChangedPathEntries.Count > 0
                    ? ChangedPathEntries.Count
                    : ChangedPaths.Count;
            }
        }

        public string FirstMessageLine
        {
            get
            {
                if (string.IsNullOrWhiteSpace(Message))
                    return string.Empty;

                string[] lines = Message.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                return lines.Length > 0 ? lines[0].Trim() : string.Empty;
            }
        }

        public SVNRevisionNode()
        {
            Author = string.Empty;
            Date = string.Empty;
            Message = string.Empty;
            CopyFromPath = string.Empty;
        }

        public SVNRevisionNode(long revision) : this()
        {
            Revision = revision;
        }

        // Po deserializacji Unity listy i stringi potrafią wrócić jako null.
        public void EnsureInitialized()
        {
            Author ??= string.Empty;
            Date ??= string.Empty;
            Message ??= string.Empty;
            CopyFromPath ??= string.Empty;
            ChangedPaths ??= new List<string>();
            ChangedPathEntries ??= new List<SVNChangedPath>();

            if (CopyFromRev <= 0)
            {
                CopyFromRev = 0;
                CopyFromPath = string.Empty;
            }
        }

        public void SetCopyFrom(string path, long revision)
        {
            EnsureInitialized();

            string normalized = SVNChangedPath.NormalizeRepoPath(path);
            if (normalized.Length == 0 || revision <= 0)
            {
                ClearCopyFrom();
                return;
            }

            CopyFromPath = normalized;
            CopyFromRev = revision;
        }

        public void ClearCopyFrom()
        {
            CopyFromPath = string.Empty;
            CopyFromRev = 0;
        }

        public void SetDateUtc(DateTime dateUtc)
        {
            DateTime utc = dateUtc.Kind == DateTimeKind.Utc
                ? dateUtc
                : dateUtc.ToUniversalTime();

            DateUtcTicks = utc.Ticks;
            Date = utc.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
        }

        public bool TryGetDateUtc(out DateTime dateUtc)
        {
            dateUtc = default;

            if (DateUtcTicks > 0)
            {
                try
                {
                    dateUtc = new DateTime(DateUtcTicks, DateTimeKind.Utc);
                    return true;
                }
                catch
                {
                    return false;
                }
            }

            if (string.IsNullOrWhiteSpace(Date))
                return false;

            if (DateTime.TryParse(
                    Date,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out DateTime parsed))
            {
                dateUtc = parsed;
                DateUtcTicks = parsed.Ticks;
                return true;
            }

            return false;
        }

        // Dodaje albo aktualizuje wpis. Ta sama ścieżka z tą samą akcją
        // nie dubluje się przy ponownym parsowaniu loga.
        public void AddChangedPath(string action, string path, string kind = null,
            string copyFromPath = null, long copyFromRev = 0)
        {
            EnsureInitialized();

            var entry = new SVNChangedPath(action, path, kind, copyFromPath, copyFromRev);
            if (entry.Path.Length == 0)
                return;

            for (int i = 0; i < ChangedPathEntries.Count; i++)
            {
                var existing = ChangedPathEntries[i];
                if (existing != null &&
                    string.Equals(existing.Path, entry.Path, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(existing.Action, entry.Action, StringComparison.OrdinalIgnoreCase))
                {
                    ChangedPathEntries[i] = entry;
                    RebuildLegacyChangedPaths();
                    return;
                }
            }

            ChangedPathEntries.Add(entry);
            RebuildLegacyChangedPaths();
        }

        // Dla starego kodu, który wypełnia tylko ChangedPaths.
        // Obsługuje format "/trunk/file.txt" oraz "A /trunk/file.txt".
        public void SyncChangedPathEntriesFromLegacyList()
        {
            EnsureInitialized();
            if (ChangedPathEntries.Count > 0)
                return;

            foreach (string raw in ChangedPaths)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    continue;

                string value = raw.Trim();
                string action = string.Empty;
                string path = value;

                if (value.Length > 2 && value[1] == ' ')
                {
                    string maybeAction = SVNChangedPath.NormalizeAction(value.Substring(0, 1));
                    if (maybeAction.Length > 0)
                    {
                        action = maybeAction;
                        path = value.Substring(2).Trim();
                    }
                }

                var entry = new SVNChangedPath(action, path);
                if (entry.Path.Length > 0)
                    ChangedPathEntries.Add(entry);
            }
        }

        public void RebuildLegacyChangedPaths()
        {
            EnsureInitialized();
            ChangedPaths.Clear();

            foreach (var entry in ChangedPathEntries)
            {
                if (entry == null || string.IsNullOrEmpty(entry.Path))
                    continue;

                bool exists = false;
                foreach (string existing in ChangedPaths)
                {
                    if (string.Equals(existing, entry.Path, StringComparison.OrdinalIgnoreCase))
                    {
                        exists = true;
                        break;
                    }
                }

                if (!exists)
                    ChangedPaths.Add(entry.Path);
            }
        }

        public override string ToString()
        {
            string author = string.IsNullOrEmpty(Author) ? "unknown" : Author;
            string copy = HasCopyFrom ? $" copy-from {CopyFromPath}@{CopyFromRev}" : string.Empty;
            return $"r{Revision} by {author}, {ChangedPathCount} path(s){copy}: {FirstMessageLine}";
        }
    }
}