using System;
using System.IO;
using System.Text.RegularExpressions;

namespace Pel
{
    internal static class LogPaths
    {
        internal const string LauncherCategory = "launcher";
        internal const string StartupCategory = "startup";
        internal const string GameCategory = "games";
        internal const string DownloadCategory = "downloads";

        internal static string Launcher { get { return Path.Combine(Store.LogsDir, LauncherCategory); } }
        internal static string Startup { get { return Path.Combine(Store.LogsDir, StartupCategory); } }
        internal static string Games { get { return Path.Combine(Store.LogsDir, GameCategory); } }
        internal static string Downloads { get { return Path.Combine(Store.LogsDir, DownloadCategory); } }

        internal static string UnifiedFile
        {
            get
            {
                string hostPath = Environment.GetEnvironmentVariable("PEL_BOOTSTRAP_LOG");
                if (!string.IsNullOrWhiteSpace(hostPath) && Path.IsPathRooted(hostPath)) return hostPath;
                return Path.Combine(Distribution.LogsRoot, LauncherCategory, "launcher-" + DateTime.Now.ToString("yyyyMMdd") + ".log");
            }
        }

        private static readonly object WriteGate = new object();
        internal static void Append(string category, string message)
        {
            try
            {
                AppendRedacted(category, DiagnosticLogs.Redact(message ?? ""));
            }
            catch { /* A failed redaction must never fall back to raw text. */ }
        }

        // Geode.Core.Log already redacts its shared file/UI/feedback line.
        internal static void AppendRedacted(string category, string safeMessage)
        {
            try
            {
                string path = UnifiedFile;
                string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " [" + category + "] "
                    + safeMessage + Environment.NewLine;
                lock (WriteGate)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                    using (var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false))) writer.Write(line);
                }
            }
            catch { /* Diagnostics must not prevent startup. */ }
        }

        internal static void EnsureCategories()
        {
            Directory.CreateDirectory(Launcher);
            Directory.CreateDirectory(Startup);
            Directory.CreateDirectory(Games);
            Directory.CreateDirectory(Downloads);
            MigrateLegacyFiles();
        }

        private static void MigrateLegacyFiles()
        {
            try
            {
                if (!Directory.Exists(Store.LogsDir) || (File.GetAttributes(Store.LogsDir) & FileAttributes.ReparsePoint) != 0) return;
                foreach (var file in new DirectoryInfo(Store.LogsDir).GetFiles("*", SearchOption.TopDirectoryOnly))
                {
                    if ((file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) continue;
                    string destination = null;
                    if (file.Name == "startup-latest.txt" || file.Name == "bootstrap.log" || file.Name == "update.log"
                        || file.Name == "normal-launch-result.txt" || file.Name == "repair-details.log") destination = Startup;
                    else if (file.Name == "web.log" || file.Name == "launcher-errors.log" || file.Name == "data-migration.log"
                        || Regex.IsMatch(file.Name, @"^launcher-(?:[0-9]{8}|archive-).*[.]log$", RegexOptions.IgnoreCase)) destination = Launcher;
                    else if (file.Name.StartsWith("download-performance-", StringComparison.OrdinalIgnoreCase)
                        && file.Extension.Equals(".json", StringComparison.OrdinalIgnoreCase)) destination = Downloads;
                    else if (Regex.IsMatch(file.Name, @"^.+-[0-9a-f]{8}-\d{4}-\d{2}-\d{2}-\d{6}(?:-[0-9a-f]{8})?[.]log$", RegexOptions.IgnoreCase)) destination = Games;
                    if (destination == null) continue;
                    string target = Path.Combine(destination, file.Name);
                    if (File.Exists(target)) continue;
                    try { file.MoveTo(target); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
            }
            catch { /* Log organization must never block startup. */ }
        }

        internal static string RelativeName(string fullPath)
        {
            string relative = fullPath.Substring(Store.LogsDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Length)
                .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return relative.Replace(Path.DirectorySeparatorChar, '/').Replace(Path.AltDirectorySeparatorChar, '/');
        }
    }
}
