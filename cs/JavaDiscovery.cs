using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace Geode.Core
{
    internal static class JavaDiscovery
    {
        private static readonly string[] Keywords = { "java", "jdk", "jre", "jbr", "runtime", "minecraft", "launcher", "pcl", "hmcl", "prism", "modrinth", "curse", "game", "program", "tools", "zulu", "adoptium", "temurin", "corretto", "graal", "dragonwell", "bellsoft", "semeru", "软件", "程序", "环境", "游戏", "我的世界", "启动器", ".jdks", "scoop" };
        private static readonly HashSet<string> Skip = new HashSet<string>(new[] { "Windows", "$Recycle.Bin", "System Volume Information", "node_modules", ".git", "assets", "libraries", "mods", "saves", "resourcepacks", "shaderpacks", "WinSxS", "wv2profile", "EBWebView", "Cache", "Code Cache", "GPUCache", "logs" }, StringComparer.OrdinalIgnoreCase);

        public static bool Relevant(string name)
        {
            foreach (var keyword in Keywords)
                if (name.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        // Some games ship a private JRE (for example, <game>\\jre64\\bin\\java.exe).
        // Keep it as a compatibility fallback, but prefer a normal Java install
        // when an otherwise equally suitable runtime is available.
        internal static bool IsLikelyApplicationBundledRuntime(string javaPath)
        {
            if (string.IsNullOrWhiteSpace(javaPath)) return false;
            try
            {
                string full = Path.GetFullPath(javaPath).Replace('/', '\\');
                string lower = full.ToLowerInvariant();
                if (lower.Contains(@"\.minecraft\runtime\")
                    || lower.Contains(@"\peacefulecolauncher\java\")
                    || lower.Contains(@"\prismlauncher\java\")
                    || lower.Contains(@"\.hmcl\java\")
                    || lower.Contains(@"\modrinthapp\meta\java_versions\")) return false;

                var segments = full.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
                // Do not treat the executable name itself (java.exe) as a standard-install marker.
                bool standardInstall = segments.Take(Math.Max(0, segments.Length - 1)).Any(segment =>
                    segment.StartsWith("jdk", StringComparison.OrdinalIgnoreCase)
                    || segment.StartsWith("java", StringComparison.OrdinalIgnoreCase)
                    || segment.StartsWith("zulu", StringComparison.OrdinalIgnoreCase)
                    || segment.StartsWith("temurin", StringComparison.OrdinalIgnoreCase)
                    || segment.StartsWith("adoptium", StringComparison.OrdinalIgnoreCase)
                    || segment.StartsWith("corretto", StringComparison.OrdinalIgnoreCase)
                    || segment.StartsWith("graalvm", StringComparison.OrdinalIgnoreCase)
                    || segment.StartsWith("bellsoft", StringComparison.OrdinalIgnoreCase)
                    || segment.StartsWith("dragonwell", StringComparison.OrdinalIgnoreCase)
                    || segment.StartsWith("semeru", StringComparison.OrdinalIgnoreCase));
                if (standardInstall) return false;

                return segments.Any(segment => string.Equals(segment, "jre64", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(segment, "runtime", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(segment, "redist", StringComparison.OrdinalIgnoreCase));
            }
            catch { return false; }
        }

        public static string Executable(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            try
            {
                string p = Environment.ExpandEnvironmentVariables(value.Trim().Trim('"'));
                if (Directory.Exists(p))
                    p = File.Exists(Path.Combine(p, "java.exe")) ? Path.Combine(p, "java.exe") : Path.Combine(p, "bin", "java.exe");
                if (string.Equals(Path.GetFileName(p), "javaw.exe", StringComparison.OrdinalIgnoreCase)) p = Path.Combine(Path.GetDirectoryName(p), "java.exe");
                return File.Exists(p) ? Path.GetFullPath(p) : null;
            }
            catch { return null; }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle handle, StringBuilder path, uint size, uint flags);

        public static string Canonical(string path)
        {
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var text = new StringBuilder(32768);
                    uint length = GetFinalPathNameByHandle(stream.SafeFileHandle, text, (uint)text.Capacity, 0);
                    if (length > 0 && length < text.Capacity)
                    {
                        string p = text.ToString();
                        if (p.StartsWith(@"\\?\UNC\")) return @"\\" + p.Substring(8);
                        return p.StartsWith(@"\\?\") ? p.Substring(4) : p;
                    }
                }
            }
            catch { }
            return path;
        }

        private static IEnumerable<string> RuntimeRoots()
        {
            string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return new[] {
                Path.Combine(roaming, ".minecraft", "runtime"), Path.Combine(roaming, ".hmcl", "java"),
                Path.Combine(roaming, "PrismLauncher", "java"), Path.Combine(roaming, "ModrinthApp", "meta", "java_versions"),
                Path.Combine(roaming, "ATLauncher", "runtimes"), Path.Combine(local, ".ftba", "bin", "runtime"),
                Path.Combine(local, "Packages", "Microsoft.4297127D64EC6_8wekyb3d8bbwe", "LocalCache", "Local", "runtime"),
                Path.Combine(user, "curseforge", "minecraft", "Install", "runtime"), Path.Combine(user, ".jdks"),
                Path.Combine(user, ".sdkman", "candidates", "java"), Path.Combine(user, ".jabba", "jdk"),
            };
        }

        // The first-run wizard only inspects local installations. Do not run java.exe,
        // walk entire drives, or write the launcher's validated Java cache here.
        internal static IEnumerable<string> InstalledCandidates(IEnumerable<string> configured)
        {
            var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var fixedDrives = new HashSet<string>(DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed)
                .Select(d => d.Name), StringComparer.OrdinalIgnoreCase);
            bool Local(string path) => !string.IsNullOrEmpty(path) && fixedDrives.Contains(Path.GetPathRoot(path));
            void Add(string value)
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(value)) return;
                    var path = Environment.ExpandEnvironmentVariables(value.Trim().Trim('"'));
                    if (!Local(path)) return;
                    var exe = Executable(path);
                    if (!string.Equals(Path.GetFileName(exe), "java.exe", StringComparison.OrdinalIgnoreCase)) return;
                    var canonical = Canonical(exe);
                    if (Local(canonical)) found.Add(canonical);
                }
                catch { /* Ignore a malformed or inaccessible entry. */ }
            }
            foreach (var path in configured) Add(path);
            foreach (var name in new[] { "JAVA_HOME", "JDK_HOME", "JRE_HOME", "PATH" })
                foreach (var path in (Environment.GetEnvironmentVariable(name) ?? "").Split(';')) Add(path);
            RegistryCandidates(Add);

            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Inspect(string dir, int depth)
            {
                if (visited.Count >= 1024 || !Local(dir) || !visited.Add(dir) || !Directory.Exists(dir)) return;
                try
                {
                    if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) return;
                    Add(dir);
                    if (depth == 0 || File.Exists(Path.Combine(dir, "bin", "java.exe"))) return;
                    foreach (var child in Directory.EnumerateDirectories(dir).Take(128)) Inspect(child, depth - 1);
                }
                catch { /* The normal Java page still offers the full scan. */ }
            }
            foreach (var drive in fixedDrives) Inspect(Path.Combine(drive, "PeacefulEcoLauncher", "Java"), 3);
            Inspect(Paths.JavaCacheDir, 4);
            Inspect(Paths.RuntimesDir, 4);
            Inspect(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "java"), 3);
            foreach (var dir in RuntimeRoots()) Inspect(dir, 4);
            foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs") })
            {
                Inspect(Path.Combine(root, "Minecraft Launcher", "runtime"), 4);
                foreach (var vendor in new[] { "Java", "Eclipse Adoptium", "AdoptOpenJDK", "Zulu", "Amazon Corretto", "BellSoft", "Microsoft" })
                    Inspect(Path.Combine(root, vendor), 1);
            }
            foreach (var name in new[] { "java-installs.txt", "java-detected.txt" })
            {
                try
                {
                    var file = new FileInfo(Path.Combine(Paths.DataRoot, name));
                    if (file.Exists && file.Length < 65536) foreach (var line in File.ReadLines(file.FullName).Take(128)) Add(line);
                }
                catch { }
            }
            return found;
        }

        public static List<string> Candidates(bool registry, IEnumerable<string> extra)
        {
            var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var roots = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var resolved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Action<string> addExe = p => { if (p != null && resolved.Add(p)) candidates.Add(Canonical(p)); };
            Action<string> add = value => addExe(Executable(value));
            Action<string, int> root = (p, depth) =>
            {
                try { if (!string.IsNullOrWhiteSpace(p) && Directory.Exists(p)) { p = Path.GetFullPath(p); if (!roots.ContainsKey(p) || roots[p] < depth) roots[p] = depth; } } catch { }
            };
            foreach (string p in extra ?? Enumerable.Empty<string>()) { add(p); root(p, 8); }
            foreach (string name in new[] { "JAVA_HOME", "JDK_HOME", "JRE_HOME", "PATH" })
            {
                foreach (string p in (Environment.GetEnvironmentVariable(name) ?? "").Split(';'))
                { add(p); if (name != "PATH") root(p.Trim().Trim('"'), 8); }
            }
            if (registry) RegistryCandidates(add);
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            foreach (string p in new[] { Paths.JavaCacheDir, Paths.Root, Paths.DataRoot, AppDomain.CurrentDomain.BaseDirectory }) root(p, 8);
            foreach (string p in RuntimeRoots()) root(p, 8);
            foreach (string p in new[] { Path.Combine(user, "scoop", "apps"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Curse", "Minecraft", "Install", "runtime") }) root(p, 8);
            foreach (string p in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), Path.Combine(local, "Programs") }) root(p, 1);
            foreach (string p in new[] { Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), Path.GetDirectoryName(AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\')) }) root(p, 2);
            try
            {
                foreach (var drive in DriveInfo.GetDrives())
                    try
                    {
                        var type = drive.DriveType;
                        if ((type != DriveType.Fixed && type != DriveType.Removable) || !drive.IsReady) continue;
                        root(drive.RootDirectory.FullName, 2);
                        root(Path.Combine(drive.RootDirectory.FullName, "PeacefulEcoLauncher", "Java"), 8);
                    }
                    catch { }
            }
            catch { }
            foreach (string name in new[] { "java-installs.txt", "java-detected.txt" })
                try { string file = Path.Combine(Paths.DataRoot, name); if (File.Exists(file)) foreach (string line in File.ReadAllLines(file)) { add(line); root(line.Trim(), 8); } } catch { }

            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in roots.OrderByDescending(r => r.Value)) Walk(entry.Key, entry.Value, 0, addExe, visited);
            if (visited.Count >= 30000) Log.Warn("Java 目录搜索达到上限；优先位置已搜索，部分其他目录未覆盖");
            return candidates.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static void Walk(string directory, int remaining, int depth, Action<string> addExe, HashSet<string> visited)
        {
            if (depth > 12 || visited.Count >= 30000 || !visited.Add(directory)) return;
            // Walk already has a directory. Avoid re-expanding it and probing bin\java.exe twice.
            string direct = Path.Combine(directory, "java.exe");
            bool hasDirect = File.Exists(direct);
            if (hasDirect) addExe(direct);
            string nested = Path.Combine(directory, "bin", "java.exe");
            if (File.Exists(nested))
            {
                if (!hasDirect) addExe(nested);
                return;
            }
            if (remaining <= 0 || string.Equals(Path.GetFileName(directory), "bin", StringComparison.OrdinalIgnoreCase)) return;

            // Enumerated DirectoryInfo already contains the attributes. Keep the original
            // stable, keyword-first order and search limits without sorting/statting every child.
            var preferred = new List<DirectoryInfo>();
            var other = new List<DirectoryInfo>();
            try
            {
                foreach (var child in new DirectoryInfo(directory).EnumerateDirectories())
                {
                    if (Skip.Contains(child.Name)) continue;
                    (Relevant(child.Name) ? preferred : other).Add(child);
                }
            }
            catch { return; }
            void Visit(List<DirectoryInfo> children, int next)
            {
                foreach (var child in children)
                {
                    try
                    {
                        if ((child.Attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            addExe(Executable(child.FullName));
                            continue;
                        }
                    }
                    catch { continue; }
                    Walk(child.FullName, next, depth + 1, addExe, visited);
                }
            }
            Visit(preferred, Math.Max(remaining - 1, 7));
            Visit(other, remaining - 1);
        }

        private static void RegistryCandidates(Action<string> add)
        {
            foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
                try
                {
                    using (var root = RegistryKey.OpenBaseKey(hive, view))
                    {
                        foreach (string vendor in new[] { "JavaSoft", "Eclipse Adoptium", "AdoptOpenJDK", "Azul Systems", "Microsoft\\JDK", "BellSoft", "Amazon Corretto", "Semeru" })
                            try { using (var key = root.OpenSubKey(@"SOFTWARE\" + vendor)) RegistryWalk(key, 4, add); } catch { }
                        using (var key = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"))
                            if (key != null) foreach (string name in key.GetSubKeyNames())
                                try { using (var item = key.OpenSubKey(name)) if (item != null && Relevant(Convert.ToString(item.GetValue("DisplayName")))) add(Convert.ToString(item.GetValue("InstallLocation"))); } catch { }
                    }
                }
                catch { }
        }

        private static void RegistryWalk(RegistryKey key, int depth, Action<string> add)
        {
            if (key == null || depth < 0) return;
            foreach (string value in new[] { "JavaHome", "Path", "InstallationPath", "InstallLocation" }) try { add(Convert.ToString(key.GetValue(value))); } catch { }
            foreach (string name in key.GetSubKeyNames()) try { using (var child = key.OpenSubKey(name)) RegistryWalk(child, depth - 1, add); } catch { }
        }
    }
}
