using System;
using System.Collections.Generic;

namespace SVN.Core
{
    public sealed class SVNPreCommitGuardReport
    {
        public readonly List<string> HardBlockers = new();
        public readonly List<string> Warnings = new();
        public readonly List<string> LockedByOtherTargets = new();
        public readonly List<string> NeedsLockUnlockedTargets = new();
        public readonly List<string> MissingTargets = new();
        public List<string> LockedByMeDeletedTargets { get; } = new List<string>();
        public readonly Dictionary<string, string> LockedByOtherOwners =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public bool HasHardBlockers => HardBlockers.Count > 0;
    }
}