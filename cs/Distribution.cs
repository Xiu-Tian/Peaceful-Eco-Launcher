using System;
using System.IO;
namespace Pel
{
    internal static class Distribution
    {
        internal static string UserDataRoot
        {
            get
            {
                string configured = AbsoluteEnvironmentPath("PEL_USER_DATA_ROOT");
                if (configured != null) return configured;
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrWhiteSpace(local)) local = Path.GetTempPath();
                string current = Path.Combine(local, "PEL");
                string legacy = Path.Combine(local, "MCL");
                // Existing fallback accounts/settings stay in place. New users use PEL.
                return !HasAppData(current) && HasAppData(legacy) ? legacy : current;
            }
        }

        internal static string DefaultAppDirectory(string root) => Path.Combine(root, "PEL");

        private static bool HasAppData(string root) =>
            Directory.Exists(DefaultAppDirectory(root)) || Directory.Exists(Path.Combine(root, "Launcher"));

        internal static string LauncherDataDirectory(string distributionRoot)
        {
            string configured = AbsoluteEnvironmentPath("PEL_APP_DIR");
            // Keep launcher settings beside the executable. Large/rebuildable data
            // (cache, runtime, logs, Java, modules) has its own external roots below.
            return configured ?? DefaultAppDirectory(distributionRoot);
        }

        /// <summary>PCL-like per-user temporary cache root; cache files are disposable and quota-limited.</summary>
        internal static string CacheRoot
        {
            get
            {
                string configured = AbsoluteEnvironmentPath("PEL_CACHE_DIR");
                if (configured != null) return configured;
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                string tempRoot = string.IsNullOrWhiteSpace(local) ? Path.GetTempPath() : Path.Combine(local, "Temp");
                return Path.Combine(tempRoot, "PEL", "Cache");
            }
        }

        internal static string StagingRoot
        {
            get
            {
                string configured = AbsoluteEnvironmentPath("PEL_STAGING_DIR");
                if (configured != null) return configured;
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                string tempRoot = string.IsNullOrWhiteSpace(local) ? Path.GetTempPath() : Path.Combine(local, "Temp");
                return Path.Combine(tempRoot, "PEL", "Staging");
            }
        }

        internal static string RuntimeRoot
        {
            get { return AbsoluteEnvironmentPath("PEL_RUNTIME_DIR") ?? Path.Combine(UserDataRoot, "Runtime"); }
        }

        internal static string LogsRoot
        {
            get { return AbsoluteEnvironmentPath("PEL_LOG_DIR") ?? Path.Combine(UserDataRoot, "Logs"); }
        }

        internal static string ModulesRoot
        {
            get { return AbsoluteEnvironmentPath("PEL_MODULES_DIR") ?? Path.Combine(UserDataRoot, "Modules"); }
        }

        internal static string UpdatesRoot
        {
            get { return AbsoluteEnvironmentPath("PEL_UPDATES_DIR") ?? Path.Combine(UserDataRoot, "Updates"); }
        }

        internal static string RecoveryRoot
        {
            get { return AbsoluteEnvironmentPath("PEL_RECOVERY_DIR") ?? Path.Combine(UserDataRoot, "Recovery"); }
        }

        internal static string JavaRoot
        {
            get { return AbsoluteEnvironmentPath("PEL_JAVA_DIR") ?? Path.Combine(UserDataRoot, "Java"); }
        }

        internal static string RuntimeConfigRoot
        {
            get { return AbsoluteEnvironmentPath("PEL_RUNTIME_CONFIG_DIR") ?? Path.Combine(UserDataRoot, "RuntimeConfig"); }
        }

        internal static string Root
        {
            get { var root = Environment.GetEnvironmentVariable("PEL_DISTRIBUTION_ROOT");
                return !string.IsNullOrWhiteSpace(root) && Path.IsPathRooted(root) ? root : AppDomain.CurrentDomain.BaseDirectory; }
        }

        private static string AbsoluteEnvironmentPath(string name)
        {
            string value = Environment.GetEnvironmentVariable(name);
            return !string.IsNullOrWhiteSpace(value) && Path.IsPathRooted(value) ? Path.GetFullPath(value) : null;
        }
    }
}
