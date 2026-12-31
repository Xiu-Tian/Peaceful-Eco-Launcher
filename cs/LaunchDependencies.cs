using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Geode.Core;

namespace Pel
{
    internal sealed class LaunchLibrary
    {
        internal string Coordinate, Path, Relative, Url, Sha1;
        internal long Size;

        internal static string RelativePath(string coordinate, object artifact, string legacyPath = null)
        {
            string path = Json.Str(Json.Pick(artifact, "path"), "");
            if (!string.IsNullOrWhiteSpace(path)) return path;
            var maven = MavenName.Parse(legacyPath ?? coordinate);
            return maven.IsComplete ? maven.Path : null;
        }

        internal static string ResolvePath(string root, string relative)
        {
            if (string.IsNullOrWhiteSpace(relative)) return null;
            string prefix = System.IO.Path.GetFullPath(root).TrimEnd(System.IO.Path.DirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar;
            if (System.IO.Path.IsPathRooted(relative) || relative.IndexOf(':') >= 0 ||
                relative.Split('\\', '/').Any(part => part == "." || part == ".."))
                throw new InvalidDataException("运行库路径不在 libraries 目录内");
            string path = System.IO.Path.GetFullPath(System.IO.Path.Combine(prefix, relative.Replace('/', System.IO.Path.DirectorySeparatorChar)));
            if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("运行库路径不在 libraries 目录内");
            return path;
        }

        internal static LaunchLibrary FromMetadata(object library, string root)
        {
            string coordinate = Json.Str(Json.Pick(library, "name"), "");
            var artifact = Json.Obj(Json.Pick(library, "downloads", "artifact"));
            // A legacy classifiers-only row supplies extraction natives, not
            // a normal Classpath artifact.
            if (artifact == null && Json.Pick(library, "downloads") != null) return null;
            string relative = RelativePath(coordinate, artifact);
            if (relative == null) return null;
            string repo = Json.Str(Json.Pick(library, "url"), "");
            string url = Json.Str(Json.Pick(artifact, "url"), "");
            if (artifact == null || (!artifact.ContainsKey("url") && !string.IsNullOrWhiteSpace(repo)))
                url = (string.IsNullOrWhiteSpace(repo) ? UrlMap.OriginFor(relative) : repo).TrimEnd('/') + "/" + relative;
            return new LaunchLibrary
            {
                Coordinate = coordinate, Path = ResolvePath(root, relative), Relative = relative, Url = url,
                Sha1 = Json.Str(Json.Pick(artifact, "sha1") ?? Json.Pick(library, "sha1"), ""),
                Size = Json.Long(Json.Pick(artifact, "size") ?? Json.Pick(library, "size"), -1),
            };
        }
    }

    internal static class LaunchDependencies
    {
        internal sealed class Check
        {
            internal string State, Main, Coordinate;
            internal LaunchLibrary Candidate;
            internal Exception ProviderError;
            internal readonly List<LaunchLibrary> MissingLibraries = new List<LaunchLibrary>();
            internal readonly HashSet<string> Damaged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            internal int Entries, Options;
            internal bool ModulePath;
        }

        private static readonly Regex JavaClass = new Regex(@"\A[\p{L}\p{Nl}_$][\p{L}\p{Nl}\p{Nd}_$]*(?:\.[\p{L}\p{Nl}_$][\p{L}\p{Nl}\p{Nd}_$]*)*\z");
        private static readonly Regex SafeCoordinate = new Regex(@"\A[A-Za-z0-9_.:+@-]{1,200}\z");
        private static readonly Regex Sha1 = new Regex(@"\A[0-9a-fA-F]{40}\z");
        internal static bool HasDigest(string value) => !string.IsNullOrEmpty(value) && Sha1.IsMatch(value);

        internal static bool NeedsFabricProviderRecovery(Check check, string loader) =>
            check != null && string.Equals(loader, "fabric", StringComparison.OrdinalIgnoreCase)
            && check.State == "main-not-found"
            && check.Main.StartsWith("net.fabricmc.loader.", StringComparison.Ordinal)
            && string.IsNullOrWhiteSpace(check.Coordinate);

        internal static bool VerifiedArchiveLacksFabricMain(string path, string main)
        {
            if (string.IsNullOrWhiteSpace(main) || !main.StartsWith("net.fabricmc.loader.", StringComparison.Ordinal) ||
                main.Length > 250 || !JavaClass.IsMatch(main)) return false;
            bool indirect = false;
            return Probe(path, main, ref indirect) == "class-missing" && !indirect;
        }

        private static bool ClasspathOption(string value) => value == "-cp" || value == "-classpath" || value == "--class-path";
        private static bool InlineClasspath(string value) => value.StartsWith("--class-path=", StringComparison.Ordinal) ||
            value.StartsWith("-Djava.class.path=", StringComparison.Ordinal);
        internal static void NormalizeGeneratedClasspath(List<string> args, string generated)
        {
            // If there is a custom classpath, retain the original ordering and
            // Java's precedence. Only collapse duplicate PEL-expanded placeholders.
            var parts = new List<int>();
            for (int i = 0; i < args.Count; i++)
            {
                string arg = args[i] ?? "";
                if (!ClasspathOption(arg) && !InlineClasspath(arg)) continue;
                string value = ClasspathOption(arg) ? i + 1 < args.Count ? args[i + 1] : "" : arg.Substring(arg.IndexOf('=') + 1);
                if (value != "${classpath}") return;
                parts.Add(i);
                if (ClasspathOption(arg)) i++;
            }
            if (parts.Count == 0)
            {
                args.Add("-cp"); args.Add(generated);
                return;
            }
            // Keep an existing single placeholder for the caller's expansion.
            for (int i = parts.Count - 2; i >= 0; i--)
            {
                int index = parts[i];
                args.RemoveRange(index, ClasspathOption(args[index]) ? 2 : 1);
            }
        }

        private static bool EntrypointLibrary(string main, string loader, LaunchLibrary lib)
        {
            var m = MavenName.Parse(lib.Coordinate);
            if (m.Extension != "jar" || m.Classifier.Length != 0 || !m.IsComplete) return false;
            if (loader == "fabric" && main.StartsWith("net.fabricmc.loader.", StringComparison.Ordinal))
                return m.Group == "net.fabricmc" && m.Artifact == "fabric-loader";
            if (loader == "quilt" && main.StartsWith("org.quiltmc.loader.", StringComparison.Ordinal))
                return m.Group == "org.quiltmc" && m.Artifact == "quilt-loader";
            if (loader == "forge" || loader == "neoforge")
            {
                if (main == "cpw.mods.bootstraplauncher.BootstrapLauncher") return m.Group == "cpw.mods" && m.Artifact == "bootstraplauncher";
                if (main == "cpw.mods.modlauncher.Launcher") return m.Group == "cpw.mods" && m.Artifact == "modlauncher";
                if (main.StartsWith("net.neoforged.fml.", StringComparison.Ordinal))
                    return m.Group == "net.neoforged.fancymodloader" && m.Artifact == "loader";
            }
            if (main == "net.minecraft.launchwrapper.Launch") return m.Group == "net.minecraft" && m.Artifact == "launchwrapper";
            return false;
        }

        private static void Expand(string value, string workingDir, List<string> paths, ref bool opaque, bool modules)
        {
            if (value == null) return;
            foreach (string segment in value.Split(Path.PathSeparator))
            {
                string entry = segment;
                try
                {
                    if (paths.Count >= 4096) { opaque = true; return; }
                    bool wildcard = entry == "*" || entry.EndsWith("\\*", StringComparison.Ordinal) || entry.EndsWith("/*", StringComparison.Ordinal);
                    if (wildcard) entry = entry.Substring(0, entry.Length - 1);
                    if (entry.Length == 0)
                    {
                        if (modules) continue;
                        entry = workingDir;
                    }
                    string full = Path.GetFullPath(Path.IsPathRooted(entry) ? entry : Path.Combine(workingDir, entry));
                    if ((wildcard || modules) && Directory.Exists(U.IoPath(full)))
                    {
                        var jars = Directory.EnumerateFiles(U.IoPath(full), "*.jar", SearchOption.TopDirectoryOnly).Take(1025).ToArray();
                        if (jars.Length > 1024) opaque = true;
                        paths.AddRange(jars.Take(1024).Select(jar => Path.Combine(full, Path.GetFileName(jar))));
                    }
                    if (!wildcard) paths.Add(full);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
                { opaque |= modules || segment.IndexOf('*') >= 0; }
            }
        }

        // Module paths are intentionally opaque to the classpath provider search,
        // but they are not opaque to basic integrity checks. Java's ModuleFinder
        // rejects missing, unreadable and malformed entries before it can start a
        // delegated Forge/NeoForge launcher, so preflight must reject them too.
        private static string ValidateModulePath(string value, string workingDir, out string invalidPath)
        {
            invalidPath = null;
            if (string.IsNullOrWhiteSpace(value)) return "module-path-empty";
            int archives = 0;
            foreach (string raw in value.Split(Path.PathSeparator))
            {
                string entry = raw;
                if (string.IsNullOrWhiteSpace(entry)) continue;
                bool wildcard = entry == "*" || entry.EndsWith("\\*", StringComparison.Ordinal) || entry.EndsWith("/*", StringComparison.Ordinal);
                if (wildcard) entry = entry.Substring(0, entry.Length - 1);
                string full;
                try { full = Path.GetFullPath(Path.IsPathRooted(entry) ? entry : Path.Combine(workingDir, entry)); }
                catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
                { invalidPath = entry; return "module-path-invalid"; }

                string io = U.IoPath(full);
                invalidPath = full;
                if (!File.Exists(io) && !Directory.Exists(io)) return "module-path-missing";
                try
                {
                    if (Directory.Exists(io))
                    {
                        int localModules = 0;
                        string[] jars = Directory.GetFiles(io, "*.jar", SearchOption.TopDirectoryOnly);
                        foreach (string jar in jars)
                        {
                            string state = ValidateModuleArchive(jar);
                            if (state != null) { invalidPath = jar; return state; }
                            archives++;
                            localModules++;
                        }
                        // Also accept exploded modules (module-info.class in an
                        // immediate child directory), as supported by Java.
                        foreach (string child in Directory.GetDirectories(io, "*", SearchOption.TopDirectoryOnly))
                        {
                            string descriptor = Path.Combine(child, "module-info.class");
                            if (!File.Exists(descriptor)) continue;
                            using (var stream = new FileStream(U.IoPath(descriptor), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                            {
                                if (!HasClassHeader(stream)) { invalidPath = descriptor; return "module-path-invalid-module"; }
                            }
                            archives++;
                            localModules++;
                        }
                        if (localModules == 0) return "module-path-empty";
                    }
                    else
                    {
                        string state = ValidateModuleArchive(io);
                        if (state != null) { invalidPath = full; return state; }
                        archives++;
                    }
                }
                catch (UnauthorizedAccessException) { return "module-path-unreadable"; }
                catch (IOException) { return "module-path-unreadable"; }
                catch (System.Security.SecurityException) { return "module-path-unreadable"; }
            }
            return archives > 0 ? null : "module-path-empty";
        }

        private static string ValidateModuleArchive(string path)
        {
            try
            {
                using (var input = new FileStream(U.IoPath(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (input.Length == 0) return "module-path-empty-jar";
                    using (var zip = new ZipArchive(input, ZipArchiveMode.Read))
                    {
                        if (zip.Entries.Count == 0) return "module-path-empty-jar";
                        var descriptor = zip.GetEntry("module-info.class");
                        if (descriptor != null)
                        {
                            using (var module = descriptor.Open())
                                if (!HasClassHeader(module)) return "module-path-invalid-module";
                        }
                        // A valid non-modular JAR on the module path becomes an
                        // automatic module. Validate its archive readability here;
                        // Java remains authoritative for module-name resolution.
                        return null;
                    }
                }
            }
            catch (InvalidDataException) { return "module-path-invalid-jar"; }
            catch (UnauthorizedAccessException) { return "module-path-unreadable"; }
            catch (IOException) { return "module-path-unreadable"; }
            catch (System.Security.SecurityException) { return "module-path-unreadable"; }
        }

        // Return stable diagnostic codes, not exception messages or local paths.
        private static string Probe(string path, string main, ref bool manifestPath)
        {
            string entry = main.Replace('.', '/') + ".class";
            try
            {
                path = U.IoPath(path);
                if (Directory.Exists(path))
                {
                    string file = U.IoPath(Path.Combine(path, entry.Replace('/', Path.DirectorySeparatorChar)));
                    if (!File.Exists(file)) return "class-missing";
                    using (var input = File.OpenRead(file)) return HasClassHeader(input) ? "ok" : "invalid-class";
                }
                if (!File.Exists(path)) return "file-missing";
                using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var zip = new ZipArchive(input, ZipArchiveMode.Read))
                {
                    var found = zip.GetEntry(entry);
                    if (found != null) using (var bytes = found.Open()) return HasClassHeader(bytes) ? "ok" : "invalid-class";
                    if (!manifestPath)
                    {
                        var mf = zip.GetEntry("META-INF/MANIFEST.MF");
                        if (mf != null && mf.Length > 0 && mf.Length <= 65536)
                            using (var reader = new StreamReader(mf.Open(), Encoding.UTF8))
                            {
                                var lines = reader.ReadToEnd().Split('\n');
                                manifestPath = lines.Any(line => line.StartsWith("Class-Path:", StringComparison.OrdinalIgnoreCase) &&
                                    !string.IsNullOrWhiteSpace(line.Substring("Class-Path:".Length))) ||
                                    (lines.Any(line => string.Equals(line.Trim(), "Multi-Release: true", StringComparison.OrdinalIgnoreCase)) &&
                                     zip.Entries.Any(item => item.FullName.StartsWith("META-INF/versions/", StringComparison.Ordinal) &&
                                         item.FullName.EndsWith("/" + entry, StringComparison.Ordinal)));
                            }
                    }
                    return "class-missing";
                }
            }
            catch (InvalidDataException) { return "invalid-jar"; }
            catch (UnauthorizedAccessException) { return "unreadable"; }
            catch (IOException) { return "unreadable"; }
        }

        private static bool HasClassHeader(Stream stream) =>
            stream.ReadByte() == 0xca && stream.ReadByte() == 0xfe && stream.ReadByte() == 0xba && stream.ReadByte() == 0xbe;

        internal static Check Inspect(LaunchCommand cmd, string loader, CancellationToken ct)
            => InspectCore(cmd, loader, ct, false);

        private static Check InspectCore(LaunchCommand cmd, string loader, CancellationToken ct, bool installation)
        {
            string main = Json.Str(Json.Pick(cmd.Version, "mainClass"), "");
            var result = new Check { Main = main, State = "invalid-main" };
            if (cmd.MainClassIndex < 0 || cmd.MainClassIndex >= cmd.Args.Count ||
                !string.Equals(cmd.Args[cmd.MainClassIndex], main, StringComparison.Ordinal) || main.Length > 250 || !JavaClass.IsMatch(main))
                return result;
            string cp = null, mp = null;
            bool opaque = false, overrideMissing = false;
            for (int i = 0; i < cmd.MainClassIndex; i++)
            {
                string arg = cmd.Args[i] ?? "";
                if (ClasspathOption(arg) || arg == "-p" || arg == "--module-path")
                {
                    bool classpath = ClasspathOption(arg);
                    if (classpath) result.Options++;
                    if (i + 1 >= cmd.MainClassIndex || (cmd.Args[i + 1] ?? "").StartsWith("-", StringComparison.Ordinal))
                    { overrideMissing = true; continue; }
                    if (classpath) cp = cmd.Args[++i]; else mp = cmd.Args[++i];
                }
                else if (InlineClasspath(arg)) { result.Options++; cp = arg.Substring(arg.IndexOf('=') + 1); }
                else if (arg.StartsWith("--module-path=", StringComparison.Ordinal)) mp = arg.Substring("--module-path=".Length);
                else if (arg.StartsWith("@", StringComparison.Ordinal) || arg == "-jar" || arg == "-m" || arg == "--module" ||
                    arg.StartsWith("--module=", StringComparison.Ordinal) || arg.StartsWith("-Xbootclasspath", StringComparison.Ordinal))
                    opaque = true;
            }
            if (overrideMissing) { result.State = "invalid-classpath-option"; return result; }
            result.ModulePath = mp != null;
            var paths = new List<string>();
            Expand(cp ?? "", cmd.WorkingDir, paths, ref opaque, false);
            var modules = new List<string>();
            Expand(mp, cmd.WorkingDir, modules, ref opaque, true);
            result.Entries = paths.Count + modules.Count;
            var library = cmd.LaunchLibraries.FirstOrDefault(lib => EntrypointLibrary(main, loader, lib));
            if (library != null) result.Coordinate = library.Coordinate;
            var actual = new HashSet<string>(paths.Concat(modules), StringComparer.OrdinalIgnoreCase);
            // A launcher can resolve its own main class while another required loader
            // library is absent. Forge's SecureJarHandler then fails later with an
            // opaque "Invalid paths argument" error. Detect missing managed paths
            // before accepting a different JAR's main class.
            foreach (var dependency in cmd.LaunchLibraries)
            {
                if (!actual.Contains(FullPath(dependency.Path))) continue;
                string ioPath = U.IoPath(dependency.Path);
                ct.ThrowIfCancellationRequested();
                bool exists = File.Exists(ioPath);
                bool damaged = installation && exists && !FileTransfer.IsUsable(ioPath, dependency.Sha1, dependency.Size);
                if (damaged) result.Damaged.Add(ioPath);
                if ((damaged || (!exists && !Directory.Exists(ioPath)))
                    && !result.MissingLibraries.Any(item => SamePath(item.Path, dependency.Path)))
                    result.MissingLibraries.Add(dependency);
            }
            if (mp != null)
            {
                string invalidPath;
                string moduleState = ValidateModulePath(mp, cmd.WorkingDir, out invalidPath);
                if (moduleState != null)
                {
                    var managed = cmd.LaunchLibraries.FirstOrDefault(item => SamePath(item.Path, invalidPath));
                    if (managed != null)
                    {
                        if (!result.MissingLibraries.Any(item => SamePath(item.Path, managed.Path)))
                            result.MissingLibraries.Add(managed);
                        result.Damaged.Add(U.IoPath(managed.Path));
                        result.Candidate = managed;
                        result.State = "classpath-library-missing";
                    }
                    else result.State = moduleState;
                    return result;
                }
            }
            if (result.MissingLibraries.Count > 0)
            {
                result.State = "classpath-library-missing";
                result.Candidate = result.MissingLibraries.FirstOrDefault(item => EntrypointLibrary(main, loader, item))
                    ?? result.MissingLibraries[0];
                return result;
            }
            if (opaque) { result.State = "delegated-path"; return result; }
            bool requireKnownProvider = library != null && (loader == "fabric" || loader == "quilt");
            if (requireKnownProvider && !actual.Contains(FullPath(library.Path)))
            { result.State = "loader-not-on-path"; return result; }
            bool indirect = false;
            foreach (string path in paths)
            {
                ct.ThrowIfCancellationRequested();
                string state = Probe(path, main, ref indirect);
                if (state == "invalid-class")
                {
                    result.State = state;
                    if (library != null && SamePath(library.Path, path)) result.Candidate = library;
                    return result;
                }
                if (state == "ok")
                {
                    if (requireKnownProvider && !SamePath(library.Path, path))
                    { result.State = "loader-shadowed"; return result; }
                    return CheckProvider(result, library, path, "ok");
                }
            }
            foreach (string path in modules)
            {
                ct.ThrowIfCancellationRequested();
                if (Probe(path, main, ref indirect) == "ok")
                {
                    if (requireKnownProvider && !SamePath(library.Path, path))
                    { result.State = "loader-shadowed"; return result; }
                    return CheckProvider(result, library, path, "module-class-present");
                }
            }
            if (library != null)
            {
                if (!actual.Contains(FullPath(library.Path))) { result.State = "loader-not-on-path"; return result; }
                result.State = Probe(library.Path, main, ref indirect);
                if (result.State != "unreadable") result.Candidate = library;
                return result;
            }
            result.State = indirect || result.ModulePath ? "delegated-path" : "main-not-found";
            return result;
        }

        private static Check CheckProvider(Check result, LaunchLibrary library, string path, string state)
        {
            result.State = state;
            if (library != null && SamePath(library.Path, path))
            {
                try
                {
                    if (!FileTransfer.IsUsable(path, library.Sha1, library.Size))
                    { result.State = "integrity-mismatch"; result.Candidate = library; }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                { result.State = "unreadable"; result.ProviderError = ex; }
            }
            return result;
        }

        private static string FullPath(string path)
        {
            try { return Path.GetFullPath(path); } catch { return ""; }
        }

        private static bool SamePath(string left, string right) =>
            string.Equals(FullPath(left), FullPath(right), StringComparison.OrdinalIgnoreCase);

        internal static bool CanRepair(LaunchLibrary library, string libraries)
        {
            if (library == null || !UrlMap.TrySplitLibrary(library.Url, out var relative)) return false;
            var maven = MavenName.Parse(library.Coordinate);
            if (!maven.IsComplete || !SafeCoordinate.IsMatch(library.Coordinate) ||
                !string.Equals(relative, maven.Path, StringComparison.Ordinal) ||
                (!string.IsNullOrEmpty(library.Sha1) && !Sha1.IsMatch(library.Sha1))) return false;
            string root = FullPath(libraries), file = FullPath(library.Path);
            if (root.Length == 0 || file.Length == 0) return false;
            root = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!file.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                || !SamePath(file, Path.Combine(root, maven.Path.Replace('/', Path.DirectorySeparatorChar)))) return false;
            for (string current = file; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            {
                string io = U.IoPath(current);
                try
                {
                    if ((File.Exists(io) || Directory.Exists(io)) &&
                        (File.GetAttributes(io) & FileAttributes.ReparsePoint) != 0) return false;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException
                    || ex is ArgumentException || ex is NotSupportedException) { return false; }
            }
            return true;
        }

        private static void Report(string trace, string loader, Check check, string step,
            string failureStage = null, Exception error = null, bool deadline = false)
        {
            var fields = new Dictionary<string, object>
            {
                { "trace", trace }, { "step", step }, { "status", check.State },
                { "main", check.Main.Length <= 250 && JavaClass.IsMatch(check.Main) ? check.Main : "" },
                { "loader", new[] { "vanilla", "fabric", "quilt", "forge", "neoforge" }.Contains(loader) ? loader : "other" },
                { "coordinate", !string.IsNullOrEmpty(check.Coordinate) && SafeCoordinate.IsMatch(check.Coordinate) ? check.Coordinate : "" },
                { "missingLibraries", check.MissingLibraries.Count },
                { "missingCoordinates", check.MissingLibraries.Select(library => library.Coordinate)
                    .Where(coordinate => !string.IsNullOrEmpty(coordinate) && SafeCoordinate.IsMatch(coordinate)).Take(5).ToArray() },
                { "pathEntries", check.Entries }, { "classpathOptions", check.Options }, { "modulePath", check.ModulePath },
                { "errorType", "" },
            };
            if (error != null) LaunchFailure.Add(fields, failureStage, error, deadline);
            else if (check.ProviderError != null) LaunchFailure.Add(fields, "check-provider", check.ProviderError);
            Log.Info("[launch-dependencies] " + Json.Stringify(fields));
        }

        internal static async Task<string> EnsureAsync(LaunchCommand cmd, string libraries, string loader, CancellationToken ct, Action repairing)
        {
            string error = await EnsureWithDownloadAsync(cmd, libraries, loader, ct, repairing, DownloadRepairAsync).ConfigureAwait(false);
            if (error != null) return error;
            try { Geode.Core.ForgeInstaller.EnsureNeoForgeRuntime(cmd, libraries, loader, ct, repairing); }
            catch (Exception ex) when (!ct.IsCancellationRequested && !(ex is OperationCanceledException))
            {
                LaunchFailure.Warn("launch-dependencies", "neoforge-runtime", ex);
                return "无法补齐 NeoForge 的 universal 运行组件。请检查下载源后重试。";
            }
            return null;
        }

        private static Task DownloadRepairAsync(string[] urls, string file, string sha1, long size, CancellationToken token)
            => FileTransfer.DownloadAsync(urls, file, sha1, size, null, token);

        internal static async Task<string> EnsureWithDownloadAsync(LaunchCommand cmd, string libraries, string loader,
            CancellationToken ct, Action repairing, Func<string[], string, string, long, CancellationToken, Task> download)
        {
            string trace = Guid.NewGuid().ToString("N").Substring(0, 10);
            var result = Inspect(cmd, loader, ct);
            Report(trace, loader, result, "preflight");
            if (Accepts(result)) return null;
            return await RepairAsync(cmd, libraries, loader, ct, repairing, download, result, trace).ConfigureAwait(false);
        }

        private static async Task<string> RepairAsync(LaunchCommand cmd, string libraries, string loader,
            CancellationToken ct, Action repairing, Func<string[], string, string, long, CancellationToken, Task> download,
            Check result, string trace, bool installation = false)
        {
            var candidate = result.Candidate;
            var candidates = result.MissingLibraries.Count > 0
                ? result.MissingLibraries
                : candidate == null ? new List<LaunchLibrary>() : new List<LaunchLibrary> { candidate };
            string stage = "plan";
            try
            {
                if (candidates.Count == 0 || candidates.Any(item => !CanRepair(item, libraries))) return Explanation(result);
                bool repairingMain = result.MissingLibraries.Count == 0;
                if (repairingMain && (result.State == "class-missing" || result.State == "invalid-class" || result.State == "invalid-jar") &&
                    HasDigest(candidate.Sha1) && FileTransfer.IsUsable(candidate.Path, candidate.Sha1, candidate.Size))
                {
                    Report(trace, loader, result, "matched-digest-no-download");
                    return "加载器 JAR 已符合清单哈希，但无法提供配置要求的主类。重新下载同一文件无效，请检查加载器配置。";
                }
                repairing?.Invoke();
                Report(trace, loader, result, "repair");
                for (int i = 0; i < candidates.Count; i++)
                {
                    var item = candidates[i];
                    bool requireMain = EntrypointLibrary(result.Main, loader, item);
                    var temp = Path.Combine(Path.GetDirectoryName(item.Path), ".pel-loader-" + trace + "-" + i
                        + Path.GetExtension(item.Path));
                    try
                    {
                        stage = "download";
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        deadline.CancelAfter(TimeSpan.FromSeconds(60));
                        await download(Net.LibraryDownloadCandidates(item.Url, item.Sha1, Store.SourceMode()),
                            temp, item.Sha1, item.Size, deadline.Token).ConfigureAwait(false);
                        stage = "validate";
                        bool indirect = false;
                        if (!FileTransfer.IsUsable(temp, item.Sha1, item.Size)
                            || (installation && Path.GetExtension(item.Path).Equals(".jar", StringComparison.OrdinalIgnoreCase)
                                && !FileTransfer.IsUsable(temp, null, -1))
                            || (requireMain && Probe(temp, result.Main, ref indirect) != "ok"))
                        {
                            Report(trace, loader, result, "repair-content-rejected");
                            return requireMain
                                ? "重新获取的加载器文件不包含所需启动主类，未替换原文件。请检查实例的加载器版本与配置。"
                                : "重新获取的运行库无法通过文件校验，未替换原文件。请检查实例的加载器版本与配置。";
                        }
                        ct.ThrowIfCancellationRequested();
                        stage = "publish";
                        if (!CanRepair(item, libraries)) return Explanation(result);
                        string io = U.IoPath(item.Path), tempIo = U.IoPath(temp);
                        if (File.Exists(io))
                        {
                            if (installation && !repairingMain)
                            {
                                // A concurrent install populated this shared path. Never replace it.
                                if (!FileTransfer.IsUsable(io, item.Sha1, item.Size)
                                    || (requireMain && Probe(item.Path, result.Main, ref indirect) != "ok"))
                                {
                                    if (!result.Damaged.Contains(io))
                                        return "补全期间运行库已被其他任务写入，未覆盖：" + item.Coordinate;
                                    File.Replace(tempIo, io, null);
                                }
                            }
                            else File.Replace(tempIo, io, null);
                        }
                        else File.Move(tempIo, io);
                    }
                    finally { U.TryDelete(temp); }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException
                || ex is OperationCanceledException || ex is System.Net.Http.HttpRequestException || ex is TimeoutException)
            {
                Report(trace, loader, result, "repair-failed", stage, ex, ex is OperationCanceledException);
                return "加载器启动文件补全失败。请检查下载源和文件访问权限后重试，可在诊断日志中查看结果。";
            }
            result = InspectCore(cmd, loader, ct, installation);
            Report(trace, loader, result, "recheck");
            return Accepts(result) ? null : Explanation(result);
        }

        internal static async Task VerifyInstallationAsync(LaunchCommand cmd, string libraries, string loader,
            CancellationToken ct, Func<string[], string, string, long, CancellationToken, Task> download = null)
        {
            ct.ThrowIfCancellationRequested();
            string trace = Guid.NewGuid().ToString("N").Substring(0, 10);
            var result = InspectCore(cmd, loader, ct, true);
            Report(trace, loader, result, "install-precommit");
            if (Accepts(result))
            {
                Geode.Core.ForgeInstaller.EnsureNeoForgeRuntime(cmd, libraries, loader, ct, null);
                return;
            }

            string error = Explanation(result);
            // The final command uses the same resolved library paths as an actual launch.
            // Complete one missing set; only then may we find a broken entrypoint provider.
            if (CanCompleteInstallation(result, libraries, loader))
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(60));
                try
                {
                    var fetch = download ?? DownloadRepairAsync;
                    error = await RepairAsync(cmd, libraries, loader, deadline.Token, null, fetch,
                        result, trace, true).ConfigureAwait(false);
                    if (error != null && result.MissingLibraries.Count > 0)
                    {
                        var recheck = InspectCore(cmd, loader, deadline.Token, true);
                        if (recheck.MissingLibraries.Count == 0 && !Accepts(recheck)
                            && CanCompleteInstallation(recheck, libraries, loader))
                            error = await RepairAsync(cmd, libraries, loader, deadline.Token, null, fetch,
                                recheck, trace, true).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
                {
                    Report(trace, loader, result, "install-repair-timeout", "repair-budget", ex, true);
                    error = "补全最终启动所需的运行库超时，请检查下载源后重试。";
                }
            }
            if (error != null) throw new IOException("安装完成前的启动验证失败：" + error);
            Geode.Core.ForgeInstaller.EnsureNeoForgeRuntime(cmd, libraries, loader, ct, null);
        }

        private static bool CanCompleteInstallation(Check result, string libraries, string loader)
        {
            bool KnownArtifact(LaunchLibrary lib) => CanRepair(lib, libraries)
                && (HasDigest(lib.Sha1) || string.Equals(Path.GetExtension(lib.Path), ".jar", StringComparison.OrdinalIgnoreCase));
            if (result.MissingLibraries.Count > 0) return result.MissingLibraries.All(KnownArtifact);
            var candidate = result.Candidate;
            return candidate != null && EntrypointLibrary(result.Main, loader, candidate) && KnownArtifact(candidate);
        }

        private static bool Accepts(Check result) =>
            result.State == "ok" || result.State == "module-class-present" ||
            (result.State == "delegated-path" && result.ModulePath && result.Entries > 0);

        private static string Explanation(Check result) =>
            result.State == "loader-not-on-path" || result.State == "loader-shadowed" || result.State == "invalid-classpath-option"
                ? "启动参数中的 Classpath 与加载器配置不一致，无法加载启动主类。请检查该实例的版本配置。"
                : result.State == "classpath-library-missing"
                    ? "最终启动路径缺少运行库（" + result.MissingLibraries.Count + " 个"
                        + (result.Candidate != null && !string.IsNullOrEmpty(result.Candidate.Coordinate)
                            && SafeCoordinate.IsMatch(result.Candidate.Coordinate) ? "，例如 " + result.Candidate.Coordinate : "")
                        + "），未能安全补齐。请检查下载源和实例的加载器配置。"
                : !string.IsNullOrEmpty(result.Coordinate) && SafeCoordinate.IsMatch(result.Coordinate)
                    ? "运行库「" + result.Coordinate + "」无法提供启动主类。请检查加载器配置，详见启动依赖诊断。"
                    : "启动路径中找不到可用的游戏主类。请检查实例的启动文件和加载器配置，详见启动依赖诊断。";
    }
}
