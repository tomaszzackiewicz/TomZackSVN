using System;

namespace SVN.Core
{
    /// <summary>
    /// S5: JEDNA semantyka "brudna kopia" dla całej aplikacji.
    /// Rozróżnia zmiany wersjonowane (blokują) od unversioned (informują).
    /// </summary>
    public sealed class WorkingCopyDirtyState : IEquatable<WorkingCopyDirtyState>
    {
        public bool HasVersionedChanges;   // M/A/D/R/C/!/~/props w kol 0 lub 1
        public int UnversionedCount;       // '?' — NIE blokuje (svn update ich nie rusza)
        public int ConflictedCount;        // C w kol 0 lub 1

        public static WorkingCopyDirtyState Clean => new WorkingCopyDirtyState();

        /// <summary>Cokolwiek lokalnie Modified/Added/Deleted/Renamed/Conflicted/unversioned.</summary>
        public bool IsDirty => HasVersionedChanges || ConflictedCount > 0 || UnversionedCount > 0;

        /// <summary>Tylko to, co realnie blokuje operacje merge/update -r/reintegrate.</summary>
        public bool IsBlockingDirty => HasVersionedChanges || ConflictedCount > 0;

        public bool HasConflicts => ConflictedCount > 0;

        public void Reset()
        {
            HasVersionedChanges = false;
            UnversionedCount = 0;
            ConflictedCount = 0;
        }

        public void Normalize()
        {
            if (UnversionedCount < 0) UnversionedCount = 0;
            if (ConflictedCount < 0) ConflictedCount = 0;
            if (ConflictedCount > 0) HasVersionedChanges = true;
        }

        public WorkingCopyDirtyState Clone()
        {
            return new WorkingCopyDirtyState
            {
                HasVersionedChanges = HasVersionedChanges,
                UnversionedCount = UnversionedCount < 0 ? 0 : UnversionedCount,
                ConflictedCount = ConflictedCount < 0 ? 0 : ConflictedCount
            };
        }

        public bool Equals(WorkingCopyDirtyState other)
        {
            if (ReferenceEquals(null, other)) return false;
            if (ReferenceEquals(this, other)) return true;

            return HasVersionedChanges == other.HasVersionedChanges &&
                   UnversionedCount == other.UnversionedCount &&
                   ConflictedCount == other.ConflictedCount;
        }

        public override bool Equals(object obj) => Equals(obj as WorkingCopyDirtyState);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = HasVersionedChanges ? 1 : 0;
                hash = (hash * 397) ^ UnversionedCount;
                hash = (hash * 397) ^ ConflictedCount;
                return hash;
            }
        }
    }
}
