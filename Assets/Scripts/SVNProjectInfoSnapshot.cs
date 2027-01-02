using System;
using System.Globalization;

namespace SVN.Core
{
    /// <summary>
    /// Plain DTO with project information captured at one point in time.
    /// All original fields are kept for compatibility. New code should call
    /// Normalize() after filling the object and IsForWorkingDir() before
    /// applying an old snapshot to the currently loaded project.
    /// </summary>
    public class SVNProjectInfoSnapshot
    {
        public string ProjectName;

        public string Revision;
        public string RemoteRevision;

        public string Author;
        public string Date;

        public string Branch;
        public string Server;

        public string RepoRoot;
        public string Url;
        public string RelativeUrl;

        public string WorkingCopySize;
        public string RepoTotalSize;

        public bool IsOutdated;

        public bool IsValid;

        public string AppVersion;
        public string SvnVersion;

        public string CurrentUser;

        public bool IsUpdating;
        public bool IsCanceled;
        public bool HasChanges;

        public bool WasCanceled;
        public string LastOperation;
        public double DurationSeconds;

        public bool CheckoutIncomplete;

        public bool UpdateInterrupted;
        public string UpdateInterruptedReason;
        public string WorkingDir;

        // Added fields. They are optional for old callers.
        public string RepositoryUuid;
        public string CapturedAtUtc;

        public long RevisionNumber => ParseRevision(Revision);
        public long RemoteRevisionNumber => ParseRevision(RemoteRevision);

        public void Normalize()
        {
            ProjectName = TrimOrNull(ProjectName);
            Revision = NormalizeRevision(Revision);
            RemoteRevision = NormalizeRevision(RemoteRevision);
            Author = TrimOrNull(Author);
            Date = TrimOrNull(Date);
            Branch = TrimOrNull(Branch);
            Server = TrimOrNull(Server);
            RepoRoot = TrimUrl(RepoRoot);
            Url = TrimUrl(Url);
            RelativeUrl = TrimOrNull(RelativeUrl);
            WorkingCopySize = TrimOrNull(WorkingCopySize);
            RepoTotalSize = TrimOrNull(RepoTotalSize);
            AppVersion = TrimOrNull(AppVersion);
            SvnVersion = TrimOrNull(SvnVersion);
            CurrentUser = TrimOrNull(CurrentUser);
            LastOperation = TrimOrNull(LastOperation);
            UpdateInterruptedReason = TrimOrNull(UpdateInterruptedReason);
            WorkingDir = TrimOrNull(WorkingDir);
            RepositoryUuid = TrimOrNull(RepositoryUuid);
            CapturedAtUtc = TrimOrNull(CapturedAtUtc);

            if (DurationSeconds < 0 || double.IsNaN(DurationSeconds) || double.IsInfinity(DurationSeconds))
                DurationSeconds = 0;

            // IsCanceled and WasCanceled historically meant almost the same
            // thing. Keep both fields, but never let them disagree after
            // normalization.
            WasCanceled = WasCanceled || IsCanceled;
            IsCanceled = IsCanceled || WasCanceled;

            if (string.IsNullOrWhiteSpace(CapturedAtUtc))
                CapturedAtUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
        }

        public bool IsForWorkingDir(string workingDir)
        {
            if (string.IsNullOrWhiteSpace(WorkingDir) || string.IsNullOrWhiteSpace(workingDir))
                return false;

            return string.Equals(
                NormalizeDirectory(WorkingDir),
                NormalizeDirectory(workingDir),
                StringComparison.OrdinalIgnoreCase);
        }

        public SVNProjectInfoSnapshot Clone()
        {
            return new SVNProjectInfoSnapshot
            {
                ProjectName = ProjectName,
                Revision = Revision,
                RemoteRevision = RemoteRevision,
                Author = Author,
                Date = Date,
                Branch = Branch,
                Server = Server,
                RepoRoot = RepoRoot,
                Url = Url,
                RelativeUrl = RelativeUrl,
                WorkingCopySize = WorkingCopySize,
                RepoTotalSize = RepoTotalSize,
                IsOutdated = IsOutdated,
                IsValid = IsValid,
                AppVersion = AppVersion,
                SvnVersion = SvnVersion,
                CurrentUser = CurrentUser,
                IsUpdating = IsUpdating,
                IsCanceled = IsCanceled,
                HasChanges = HasChanges,
                WasCanceled = WasCanceled,
                LastOperation = LastOperation,
                DurationSeconds = DurationSeconds,
                CheckoutIncomplete = CheckoutIncomplete,
                UpdateInterrupted = UpdateInterrupted,
                UpdateInterruptedReason = UpdateInterruptedReason,
                WorkingDir = WorkingDir,
                RepositoryUuid = RepositoryUuid,
                CapturedAtUtc = CapturedAtUtc
            };
        }

        private static long ParseRevision(string value)
        {
            string normalized = NormalizeRevision(value);
            if (normalized == null)
                return -1;

            return long.TryParse(normalized, NumberStyles.None, CultureInfo.InvariantCulture, out long revision)
                ? revision
                : -1;
        }

        private static string NormalizeRevision(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;

            string trimmed = value.Trim();
            if (trimmed.StartsWith("r", StringComparison.OrdinalIgnoreCase))
                trimmed = trimmed.Substring(1).Trim();

            if (trimmed.Length == 0)
                return null;

            for (int i = 0; i < trimmed.Length; i++)
            {
                if (trimmed[i] < '0' || trimmed[i] > '9')
                    return null;
            }

            return trimmed.TrimStart('0') is string noLeadingZeros && noLeadingZeros.Length > 0
                ? noLeadingZeros
                : "0";
        }

        private static string TrimOrNull(string value)
        {
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }

        private static string TrimUrl(string value)
        {
            string trimmed = TrimOrNull(value);
            return trimmed?.TrimEnd('/');
        }

        private static string NormalizeDirectory(string value)
        {
            return (value ?? string.Empty)
                .Trim()
                .Replace('\\', '/')
                .TrimEnd('/');
        }
    }
}
