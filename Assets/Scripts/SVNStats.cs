using System.Text;

namespace SVN.Core
{
    public struct SvnStats
    {
        public int FolderCount;
        public int FileCount;
        public int ModifiedCount;
        public int AddedCount;

        /// <summary>
        /// UWAGA (nazwa myląca): to liczba plików UNVERSIONED ('?'), nie
        /// "nowo dodanych". Historyczna nazwa — zmiana na UnversionedCount
        /// byłaby breaking change dla serializacji JSON.
        /// </summary>
        public int NewFilesCount;

        public int DeletedCount;        // D, !
        public int ConflictsCount;       // C
        public int IgnoredCount;
        public int LockedByMeCount;      // K
        public int LockedByOthersCount;  // O
        public int IgnoredFileCount;
        public int IgnoredFolderCount;
        public int ReplacedCount;        // R — replaced (delete + add together)
        public int ObstructedCount;      // ~ — obstructed (invalid object type, blocks commit)

        public bool HasConflicts => ConflictsCount > 0 || ObstructedCount > 0;

        public bool HasChanges =>
            ModifiedCount > 0 ||
            AddedCount > 0 ||
            NewFilesCount > 0 ||
            DeletedCount > 0 ||
            ConflictsCount > 0 ||
            ReplacedCount > 0 ||
            ObstructedCount > 0;

        public string ToRichText(bool isIgnoredView)
        {
            if (isIgnoredView)
            {
                return $"<color={SVNColors.Dim}><b>VIEW: IGNORED</b></color> | Total Ignored: <color={SVNColors.StatusDefault}>{IgnoredCount}</color>";
            }

            var sb = new StringBuilder(256);
            sb.Append("Folders: ").Append(FolderCount)
              .Append(" | Files: ").Append(FileCount)
              .Append(" | <color=").Append(SVNColors.StatusModified).Append(">Mod (M): ").Append(ModifiedCount).Append("</color>")
              .Append(" | <color=").Append(SVNColors.StatusAdded).Append(">Add (A): ").Append(AddedCount).Append("</color>")
              .Append(" | <color=").Append(SVNColors.StatusUnversioned).Append(">New (?): ").Append(NewFilesCount).Append("</color>")
              .Append(" | <color=").Append(SVNColors.StatusDeleted).Append(">Del (D/!): ").Append(DeletedCount).Append("</color>")
              .Append(" | <color=").Append(SVNColors.StatusConflict).Append(">Conf (C): ").Append(ConflictsCount).Append("</color>");

            if (LockedByMeCount > 0 || LockedByOthersCount > 0)
            {
                sb.Append(" | <color=").Append(SVNColors.StatusLockedByMe).Append(">Lock (Me): ").Append(LockedByMeCount).Append("</color>")
                  .Append(" | <color=").Append(SVNColors.StatusLockedByOther).Append(">Lock (Other): ").Append(LockedByOthersCount).Append("</color>");
            }

            return sb.ToString();
        }
    }
}
