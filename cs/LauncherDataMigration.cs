using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;

namespace Pel
{
    /// <summary>One-time, non-destructive migration between legacy and current Launcher data locations.</summary>
    internal static class LauncherDataMigration
    {
        private static readonly object Gate = new object();

        // "Launcher" may belong to another application in a shared downloads folder.
        internal static bool IsLauncherDirectory(string path)
        {
            if (!IsPlainDirectory(path)) return false;
            foreach (string marker in new[] { ".writable", "library-folders.json", "account-secrets.dat", "accounts.json",
                "instances.json", "bedrock-accounts.json", "download-history.json", "resource-zh.tsv" })
                if (File.Exists(Path.Combine(path, marker))) return true;
            return false;
        }

        internal static void Migrate(string legacyDir, string appDir, string runtimeDir,
            string logsDir, string modulesDir, string updatesDir, string recoveryDir, string javaDir)
        {
            string source = Full(legacyDir), destination = Full(appDir);
            if (Same(source, destination) || IsWithin(destination, source) || IsWithin(source, destination)
                || !IsPlainDirectory(source)) return;
            lock (Gate)
            {
                Directory.CreateDirectory(destination);
                if (!IsPlainDirectory(destination)) return;
                Directory.CreateDirectory(Distribution.UserDataRoot);
                string legacyPrograms = Path.Combine(Distribution.UserDataRoot, "LegacyDistribution");
                foreach (string entry in SafeEntries(source))
                {
                    string name = Path.GetFileName(entry);
                    // Keep the old marker until the last item moves: a file locked
                    // during an update should be retried on the next launch.
                    if (string.IsNullOrEmpty(name) || name.Equals(".writable", StringComparison.OrdinalIgnoreCase)) continue;
                    FileAttributes attributes;
                    try { attributes = File.GetAttributes(entry); }
                    catch (IOException) { continue; }
                    catch (UnauthorizedAccessException) { continue; }
                    if ((attributes & FileAttributes.ReparsePoint) != 0) continue;

                    string target;
                    bool isDirectory = (attributes & FileAttributes.Directory) != 0;
                    if (isDirectory)
                    {
                        // Cache and staging content is disposable. Do not copy gigabytes of old
                        // downloads just to immediately trim them; incomplete transfers can restart.
                        if (name.Equals("cache", StringComparison.OrdinalIgnoreCase)
                            || name.Equals("staging", StringComparison.OrdinalIgnoreCase))
                        {
                            DiscardDisposableTree(entry);
                            continue;
                        }
                        target = LegacyDirectoryTarget(name, destination, runtimeDir, logsDir,
                            modulesDir, updatesDir, recoveryDir, javaDir);
                        MoveTree(entry, target);
                    }
                    else if (IsDistributionArtifact(name))
                    {
                        target = Path.Combine(legacyPrograms, name);
                        MoveFile(entry, target);
                    }
                    else
                    {
                        target = Path.Combine(destination, name);
                        MoveFile(entry, target);
                    }
                }
                string marker = Path.Combine(source, ".writable");
                if (File.Exists(marker) && SafeEntries(source).All(p => Same(p, marker))
                    && (File.GetAttributes(marker) & FileAttributes.ReparsePoint) == 0)
                    MoveFile(marker, Path.Combine(destination, ".writable"));
                DeleteIfEmpty(source);
                MoveLegacyDataDirectories(destination, runtimeDir, logsDir, modulesDir,
                    updatesDir, recoveryDir, javaDir);
            }
        }

        internal static void RelocateLargeData(string appDir, string runtimeDir,
            string logsDir, string modulesDir, string updatesDir, string recoveryDir, string javaDir, string webViewRoot)
        {
            lock (Gate)
                MoveLegacyDataDirectories(appDir, runtimeDir, logsDir, modulesDir, updatesDir,
                    recoveryDir, javaDir, webViewRoot);
        }

        private static void MoveLegacyDataDirectories(string appDir, string runtimeDir,
            string logsDir, string modulesDir, string updatesDir, string recoveryDir, string javaDir, string webViewRoot = null)
        {
            // The former app-local cache (often hundreds of MB or more) is regenerable.
            // Discard it rather than relocating stale bytes into the new quota-limited cache.
            DiscardChild(appDir, "cache");
            DiscardChild(appDir, "staging");
            MoveChild(appDir, "runtime", runtimeDir);
            MoveChild(appDir, "logs", logsDir);
            MoveChild(appDir, "modules", modulesDir);
            MoveChild(appDir, "updates", updatesDir);
            MoveChild(appDir, "recovery", recoveryDir);
            MoveChild(appDir, "java", javaDir);
            if (webViewRoot != null)
            {
                MoveChild(appDir, "browser-profile", Path.Combine(webViewRoot, "legacy-browser"));
                MoveChild(appDir, "wv2profile", Path.Combine(webViewRoot, "legacy-main"));
            }
        }

        private static void DiscardChild(string root, string child)
        {
            string path = Path.Combine(root, child);
            if (IsPlainDirectory(path)) DiscardDisposableTree(path);
        }

        private static void DiscardDisposableTree(string path)
        {
            if (!IsPlainDirectory(path)) return;
            string discarded = Path.Combine(Distribution.StagingRoot,
                "legacy-discard-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(Distribution.StagingRoot);
                Directory.Move(path, discarded); // Same-volume rename makes the old Launcher folder shrink immediately.
                path = discarded;
            }
            catch (IOException) { } // Cross-volume fallback: delete in the background without blocking first launch.
            catch (UnauthorizedAccessException) { }
            Task.Run(() => DeleteDisposableTree(path));
        }

        private static void DeleteDisposableTree(string path)
        {
            if (!IsPlainDirectory(path)) return;
            foreach (string entry in SafeEntries(path))
            {
                FileAttributes attributes;
                try { attributes = File.GetAttributes(entry); }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }
                // Never recurse through a junction/symlink; the link itself is left untouched.
                if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                if ((attributes & FileAttributes.Directory) != 0) DeleteDisposableTree(entry);
                else
                {
                    try { File.SetAttributes(entry, FileAttributes.Normal); } catch { }
                    try { File.Delete(entry); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
            DeleteIfEmpty(path);
        }

        private static string LegacyDirectoryTarget(string name, string appDir,
            string runtimeDir, string logsDir, string modulesDir, string updatesDir, string recoveryDir, string javaDir)
        {
            switch (name.ToLowerInvariant())
            {
                case "runtime": return runtimeDir;
                case "logs": return logsDir;
                case "modules": return modulesDir;
                case "updates": return updatesDir;
                case "recovery": return recoveryDir;
                case "java": return javaDir;
                case "browser-profile": return Path.Combine(Distribution.UserDataRoot, "WebView2", "legacy-browser");
                case "wv2profile": return Path.Combine(Distribution.UserDataRoot, "WebView2", "legacy-main");
                default: return Path.Combine(appDir, name);
            }
        }

        private static void MoveChild(string root, string child, string target)
        {
            string source = Path.Combine(root, child);
            if (Same(source, target) || !IsPlainDirectory(source)) return;
            MoveTree(source, target);
            DeleteIfEmpty(source);
        }

        private static void MoveTree(string source, string target)
        {
            source = Full(source); target = Full(target);
            if (Same(source, target) || IsWithin(target, source) || !IsPlainDirectory(source)) return;
            try
            {
                if (!Directory.Exists(target))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    Directory.Move(source, target);
                    return;
                }
            }
            catch (IOException) { /* Cross-volume or concurrent target: merge below, retaining source on failure. */ }
            catch (UnauthorizedAccessException) { }

            Directory.CreateDirectory(target);
            if (!IsPlainDirectory(target)) return;
            foreach (string entry in SafeEntries(source))
            {
                FileAttributes attributes;
                try { attributes = File.GetAttributes(entry); }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }
                if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                string destination = Path.Combine(target, Path.GetFileName(entry));
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    MoveTree(entry, destination);
                    DeleteIfEmpty(entry);
                }
                else MoveFile(entry, destination);
            }
            DeleteIfEmpty(source);
        }

        private static void MoveFile(string source, string target)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                if (File.Exists(target))
                {
                    if (SameFile(source, target)) { File.Delete(source); return; }
                    target = target + ".legacy-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + "-" + Guid.NewGuid().ToString("N").Substring(0, 6);
                }
                try { File.Move(source, target); return; }
                catch (IOException) { }

                string temporary = target + ".migrating-" + Guid.NewGuid().ToString("N");
                try
                {
                    File.Copy(source, temporary, false);
                    if (!SameFile(source, temporary)) throw new IOException("迁移校验失败：" + Path.GetFileName(source));
                    File.Move(temporary, target);
                    File.Delete(source);
                }
                finally { try { if (File.Exists(temporary)) File.Delete(temporary); } catch { } }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static bool SameFile(string left, string right)
        {
            try
            {
                var a = new FileInfo(left); var b = new FileInfo(right);
                if (!a.Exists || !b.Exists || a.Length != b.Length) return false;
                using (var sha = SHA256.Create())
                using (var input = File.OpenRead(left))
                using (var other = File.OpenRead(right))
                {
                    byte[] first = sha.ComputeHash(input);
                    byte[] second = sha.ComputeHash(other);
                    return first.SequenceEqual(second);
                }
            }
            catch { return false; }
        }

        private static bool IsDistributionArtifact(string name)
        {
            return (name.StartsWith("PeacefulEcoLauncher", StringComparison.OrdinalIgnoreCase)
                    && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                || name.Equals("update-manifest.json", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("PCL-CE-", StringComparison.OrdinalIgnoreCase);
        }

        private static IEnumerable<string> SafeEntries(string directory)
        {
            try { return Directory.EnumerateFileSystemEntries(directory).ToArray(); }
            catch (IOException) { return new string[0]; }
            catch (UnauthorizedAccessException) { return new string[0]; }
        }

        private static bool IsPlainDirectory(string path)
        {
            try
            {
                return (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint))
                    == FileAttributes.Directory;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        private static void DeleteIfEmpty(string path)
        {
            try { if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path, false); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static string Full(string path) => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        private static bool Same(string left, string right) => string.Equals(Full(left), Full(right), StringComparison.OrdinalIgnoreCase);
        private static bool IsWithin(string candidate, string root) => Full(candidate).StartsWith(Full(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}
