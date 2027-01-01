using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace SVN.Core
{
    [Serializable]
    public class SVNProject
    {
        public string projectId = string.Empty;
        public string projectName = string.Empty;
        public string repoUrl = string.Empty;
        public string workingDir = string.Empty;
        public string privateKeyPath = string.Empty;
        public string mergeToolPath = string.Empty;
        public string resolveToolPath = string.Empty;
        public string diffToolPath = string.Empty;
        public string blameToolPath = string.Empty;
        public string sshOptions = string.Empty;
        public string cachedWorkingSize = string.Empty;   // ostatnio zmierzony rozmiar projektu
        public string cachedTotalSize = string.Empty;     // ostatnio zmierzony rozmiar repo (całość WC)
        public bool trustUnknownCertificateAuthorities = false;

        // === Path Settings (per projekt) ===
        public string repoRootUrl = string.Empty;
        public bool autoDetectRepoRoot = true;
        public string layoutRoot = string.Empty;
        public string trunkPath = "trunk";
        public string branchesPath = "branches";
        public string tagsPath = "tags";
        public string wcAnchorLocalPath = string.Empty;
        public string mergeSourcePath = string.Empty;
        public string additionalBranchPatterns = "";
        public string additionalTagPatterns = "";

        [SerializeField]
        private string lastOpenedString = string.Empty;

        public DateTime lastOpened
        {
            get
            {
                if (string.IsNullOrWhiteSpace(lastOpenedString))
                    return default(DateTime);

                if (DateTime.TryParse(
                        lastOpenedString,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind,
                        out DateTime dt))
                {
                    return dt;
                }

                return default(DateTime);
            }
            set
            {
                if (value == default(DateTime))
                {
                    lastOpenedString = string.Empty;
                    return;
                }

                DateTime normalized = value.Kind == DateTimeKind.Unspecified
                    ? DateTime.SpecifyKind(value, DateTimeKind.Utc)
                    : value;

                lastOpenedString = normalized.ToString("o", CultureInfo.InvariantCulture);
            }
        }

        public void NormalizeDefaults()
        {
            projectId = projectId ?? string.Empty;
            projectName = projectName ?? string.Empty;
            repoUrl = (repoUrl ?? string.Empty).Trim();
            workingDir = (workingDir ?? string.Empty).Trim();
            privateKeyPath = (privateKeyPath ?? string.Empty).Trim();
            mergeToolPath = (mergeToolPath ?? string.Empty).Trim();
            resolveToolPath = (resolveToolPath ?? string.Empty).Trim();
            diffToolPath = (diffToolPath ?? string.Empty).Trim();
            blameToolPath = (blameToolPath ?? string.Empty).Trim();
            sshOptions = (sshOptions ?? string.Empty).Trim();
            cachedWorkingSize = cachedWorkingSize ?? string.Empty;
            cachedTotalSize = cachedTotalSize ?? string.Empty;

            repoRootUrl = (repoRootUrl ?? string.Empty).Trim();
            layoutRoot = (layoutRoot ?? string.Empty).Trim();
            trunkPath = string.IsNullOrWhiteSpace(trunkPath) ? "trunk" : trunkPath.Trim();
            branchesPath = string.IsNullOrWhiteSpace(branchesPath) ? "branches" : branchesPath.Trim();
            tagsPath = string.IsNullOrWhiteSpace(tagsPath) ? "tags" : tagsPath.Trim();
            wcAnchorLocalPath = (wcAnchorLocalPath ?? string.Empty).Trim();
            mergeSourcePath = (mergeSourcePath ?? string.Empty).Trim();
            lastOpenedString = lastOpenedString ?? string.Empty;
        }
    }

    [Serializable]
    public class SVNProjectList
    {
        public List<SVNProject> projects = new List<SVNProject>();

        public void NormalizeDefaults()
        {
            if (projects == null)
                projects = new List<SVNProject>();

            for (int i = projects.Count - 1; i >= 0; i--)
            {
                if (projects[i] == null)
                {
                    projects.RemoveAt(i);
                    continue;
                }

                projects[i].NormalizeDefaults();
            }
        }
    }
}
