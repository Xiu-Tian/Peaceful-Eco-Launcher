using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Geode.Core
{
    // Per batch, not per socket: retries, queued connections and tiny reads
    // must not leave the final mod pending indefinitely.
    internal sealed class ModpackDownloadWatchdog : IDisposable
    {
        private readonly CancellationTokenSource idle = new CancellationTokenSource();
        private readonly CancellationTokenSource linked;
        private readonly TimeSpan limit;

        internal ModpackDownloadWatchdog(CancellationToken cancellation, TimeSpan limit)
        {
            this.limit = limit;
            linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, idle.Token);
            MadeProgress();
        }

        internal CancellationToken Token => linked.Token;
        internal bool TimedOut => idle.IsCancellationRequested;
        internal void MadeProgress() => idle.CancelAfter(limit);

        public void Dispose()
        {
            idle.Dispose();
            linked.Dispose();
        }
    }

    // The transfer callback reports deltas for the current attempt, including
    // signed rollbacks and positive checkpoint credit. Keep one visible byte
    // position, but never lower the new-progress frontier across a retry.
    internal sealed class ModpackFileProgress
    {
        private readonly object gate = new object();
        private readonly Action<long> publish;
        private readonly Action advance;
        private long offset, highWater;

        internal ModpackFileProgress(Action<long> publish, Action advance)
        { this.publish = publish; this.advance = advance; }

        internal long CreditedBytes { get { lock (gate) return offset; } }

        internal void Report(long bytes, bool restored)
        {
            lock (gate)
            {
                offset += bytes;
                if (restored && bytes > 0) highWater = Math.Max(highWater, offset);
                else if (bytes > 0 && offset - highWater >= 64 * 1024)
                {
                    highWater = offset;
                    advance();
                }
                publish(bytes);
            }
        }

        internal void RewindAttempt()
        {
            lock (gate)
            {
                if (offset != 0) publish(-offset);
                offset = 0;
            }
        }
    }


    /// <summary>
    /// Modrinth 整合包（.mrpack）安装。
    ///
    /// .mrpack 就是一个 zip：
    ///   modrinth.index.json  —— 依赖的 Minecraft / 加载器版本 + 要下载的文件清单
    ///   overrides/           —— 直接覆盖到游戏目录的配置、资源
    ///   client-overrides/    —— 同上，仅客户端
    ///
    /// 安装步骤：装加载器 → 建一个继承自它的版本 → 解压 overrides 到该版本的隔离目录
    /// → 按清单把文件下载进去 → 打开版本隔离。
    /// </summary>
    public static class ModpackInstaller
    {
        internal const int DownloadNoProgressTimeoutSeconds = 240;

        /// <summary>
        /// A cancelled/failed older install may leave a modpack manifest and override files
        /// without a client jar. Such a directory is intentionally hidden from the game list,
        /// but must not permanently reserve its name. Preserve it under Launcher/recovery before
        /// allowing a fresh install; never overwrite an unrelated directory or user files.
        /// </summary>
        public static void PrepareTarget(string packId)
        {
            string dir = Paths.VersionDir(packId);
            if (!Directory.Exists(dir)) return;

            var attributes = File.GetAttributes(dir);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("同名版本目录是链接或重解析点，未修改该目录：" + dir);

            bool markedInstalling = File.Exists(Path.Combine(dir, ".installing"));
            bool hasPackManifest = false;
            try
            {
                string jsonPath = Paths.VersionJson(packId);
                if (File.Exists(jsonPath))
                {
                    var meta = Json.AsObject(Json.Parse(File.ReadAllText(jsonPath, Encoding.UTF8)));
                    hasPackManifest = meta != null
                        && string.Equals(Json.Str(meta, "id"), packId, StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(Pel.Json.Str(Pel.VersionBranding.Read(meta, Pel.VersionBranding.Modpack)));
                }
            }
            catch { /* malformed metadata is not enough evidence to move a folder */ }

            string jar = Paths.VersionJar(packId);
            bool hasClientJar = File.Exists(jar) && new FileInfo(jar).Length > 0;
            if (!markedInstalling && !(hasPackManifest && !hasClientJar))
                throw new IOException("同名版本文件夹已存在，但不是可确认的未完成整合包；为保护其中的文件，未覆盖：" + dir);

            string recovery = Path.Combine(Pel.Store.RecoveryDir, "incomplete-modpacks");
            Directory.CreateDirectory(recovery);
            string backup = Path.Combine(recovery, packId + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.Move(dir, backup);
            Log.Warn("检测到未完成的同名整合包目录，已保留到恢复目录：" + backup);
        }

        public static string Install(ModrinthFile file, ModrinthVersion version, Job job, string installName = null)
        {
            if (file == null || string.IsNullOrEmpty(file.Url))
                throw new Exception("整合包没有可下载的文件");

            // ---------- 1) 下载 .mrpack ----------
            string staging = Path.Combine(Pel.Store.StagingDir, "modpacks");
            U.EnsureDir(staging);
            string extension = Path.GetExtension(Modrinth.SanitizeFileName(file.Filename));
            if (!string.Equals(extension, ".mrpack", StringComparison.OrdinalIgnoreCase)) extension = ".mrpack";
            string packPath = Path.Combine(staging, Guid.NewGuid().ToString("N") + extension);
            try
            {
                using (job == null ? null : job.ScopeProgress(0, 10))
                {
                    if (job != null) job.BeginPhase("下载整合包 " + file.Filename, 1, file.Size);
                    Log.Info("正在下载整合包：" + file.Filename);
                    // Large archives are transient staging files, never persistent cache.
                    Downloader.DownloadFile(file.DownloadUrls(), packPath, file.Sha1,
                        file.Size > 0 ? file.Size : -1, job, true, null);
                }
                using (job == null ? null : job.ScopeProgress(10, 99))
                    return InstallFromFile(packPath, job, installName);
            }
            finally { U.TryDelete(packPath); }
        }

        /// <summary>从本地的 .mrpack 文件安装（下载步骤已在外层完成，便于单独测试）。</summary>
        public static string InstallFromFile(string packPath, Job job, string installName = null)
        {
            using (var process = System.Diagnostics.Process.GetCurrentProcess())
                return InstallFromFileCore(packPath, job, installName, false, process.Id + ":" + Guid.NewGuid().ToString("N"));
        }

        /// <summary>Imports a locally selected pack into a new, uniquely named instance.</summary>
        public static string InstallFreshFromFile(string packPath, Job job, string installName, string markerToken, string baseFolder = "")
        {
            if (string.IsNullOrWhiteSpace(markerToken)) throw new ArgumentException("缺少导入标记");
            try { return InstallFromFileCore(packPath, job, installName, true, markerToken, baseFolder); }
            catch
            {
                CleanupFreshTarget(installName, markerToken);
                throw;
            }
        }

        /// <summary>Keep a freshly imported version hidden until its launcher instance record is committed.</summary>
        public static void CompleteFreshImport(string installName, string markerToken)
        {
            string id = U.NormalizeVersionName((installName ?? "").Trim());
            string dir = Paths.VersionDir(id);
            string marker = Path.Combine(dir, ".installing");
            if (!File.Exists(marker) || !string.Equals(File.ReadAllText(marker), markerToken, StringComparison.Ordinal))
                throw new IOException("整合包安装标记已变化，未发布实例");
            File.Delete(marker);
        }

        /// <summary>Remove only a fresh import directory that still carries this operation's marker.</summary>
        public static void CleanupFreshImport(string installName, string markerToken)
        {
            CleanupFreshTarget(installName, markerToken);
        }

        /// <summary>Create an isolated version folder for importers that download files themselves.</summary>
        public static string CreateFreshVersionForImport(string packId, string parent, string mc, string kind,
            string loaderVersion, string markerToken)
        {
            CreateFreshImportContentStage(packId, markerToken);
            try { return CompleteFreshImportContentStage(packId, parent, mc, kind, loaderVersion, markerToken); }
            catch { CleanupFreshTarget(packId, markerToken); throw; }
        }

        /// <summary>Create a hidden, empty modpack instance directory before its content branches run.</summary>
        public static string CreateFreshImportContentStage(string packId, string markerToken)
        {
            if (string.IsNullOrWhiteSpace(markerToken)) throw new ArgumentException("缺少导入标记");
            EnsureFreshTarget(packId);
            string dir = Paths.VersionDir(packId);
            using (var pinned = new ModpackContentPath.PinnedDirectory(dir, create: true))
            using (var marker = new FileStream(Path.Combine(dir, ".installing"), FileMode.CreateNew, FileAccess.Write))
            using (var writer = new StreamWriter(marker, new UTF8Encoding(false))) writer.Write(markerToken);
            return dir;
        }

        /// <summary>Finalize metadata and client jar after base and loader preparation completes.</summary>
        public static string CompleteFreshImportContentStage(string packId, string parent, string mc, string kind,
            string loaderVersion, string markerToken)
        {
            if (string.IsNullOrWhiteSpace(markerToken)) throw new ArgumentException("缺少导入标记");
            string dir = Paths.VersionDir(packId);
            string marker = Path.Combine(dir, ".installing");
            if (!File.Exists(marker) || !string.Equals(File.ReadAllText(marker), markerToken, StringComparison.Ordinal))
                throw new IOException("整合包安装标记已变化，未写入版本配置");
            var meta = new Dictionary<string, object>();
            meta["id"] = packId;
            meta["inheritsFrom"] = parent;
            meta["type"] = "release";
            meta[Pel.VersionBranding.Modpack] = packId;
            meta[Pel.VersionBranding.Loader] = kind ?? "vanilla";
            meta[Pel.VersionBranding.Minecraft] = mc;
            meta[Pel.VersionBranding.LoaderVersion] = loaderVersion ?? "";
            meta[Pel.VersionBranding.InstalledAt] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            using (var config = new FileStream(Paths.VersionJson(packId), FileMode.CreateNew, FileAccess.Write))
            using (var writer = new StreamWriter(config)) writer.Write(Json.Stringify(meta, true));
            File.Copy(Paths.VersionJar(mc), Paths.VersionJar(packId), false);
            return dir;
        }

        /// <summary>
        /// Moves independent CurseForge-download and archive-override trees into the
        /// private instance. Same-path files are accepted only when byte-identical.
        /// </summary>
        public static void MergeImportContentDirectories(string targetDir, IEnumerable<string> sourceRoots, Job job = null)
        {
            if (string.IsNullOrWhiteSpace(targetDir)) throw new ArgumentException("缺少整合包目标目录");
            using (var pinnedTarget = new ModpackContentPath.PinnedDirectory(targetDir, create: true))
            {
                foreach (string sourceRoot in sourceRoots ?? Enumerable.Empty<string>())
                {
                    if (string.IsNullOrWhiteSpace(sourceRoot) || !Directory.Exists(sourceRoot)) continue;
                    string source = Path.GetFullPath(sourceRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    if (string.Equals(source, Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                        StringComparison.OrdinalIgnoreCase)) throw new IOException("整合包内容暂存目录不能是目标实例目录");
                    if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("整合包内容暂存目录不能是重解析点");

                    var pending = new Stack<string>();
                    pending.Push(source);
                    while (pending.Count > 0)
                    {
                        if (job != null) job.Pump();
                        string current = pending.Pop();
                        foreach (string dir in Directory.GetDirectories(current))
                        {
                            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                                throw new IOException("整合包内容暂存中发现链接目录，已拒绝合并：" + dir);
                            pending.Push(dir);
                        }
                        foreach (string file in Directory.GetFiles(current))
                        {
                            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                                throw new IOException("整合包内容暂存中发现链接文件，已拒绝合并：" + file);
                            string relative = file.Substring(source.Length + 1).Replace('\\', '/');
                            string destination = ResolveDownloadPath(targetDir, relative);
                            using (var parent = new ModpackContentPath.PinnedDirectory(Path.GetDirectoryName(destination), create: true))
                            {
                                if (File.Exists(destination))
                                {
                                    if ((File.GetAttributes(destination) & FileAttributes.ReparsePoint) != 0
                                        || !FilesAreIdentical(file, destination, job))
                                        throw new IOException("CurseForge 清单与覆盖目录包含不同内容的同名文件，未覆盖：" + relative);
                                    File.Delete(file);
                                }
                                else File.Move(file, destination);
                            }
                        }
                    }
                    Directory.Delete(source, true);
                }
            }
        }

        private static bool FilesAreIdentical(string leftPath, string rightPath, Job job)
        {
            var leftInfo = new FileInfo(leftPath);
            var rightInfo = new FileInfo(rightPath);
            if (leftInfo.Length != rightInfo.Length) return false;
            using (var left = File.OpenRead(leftPath))
            using (var right = File.OpenRead(rightPath))
            {
                byte[] a = new byte[64 * 1024], b = new byte[a.Length];
                int count;
                while ((count = left.Read(a, 0, a.Length)) > 0)
                {
                    if (job != null) job.Pump();
                    int offset = 0;
                    while (offset < count)
                    {
                        int read = right.Read(b, offset, count - offset);
                        if (read == 0) return false;
                        offset += read;
                    }
                    for (int i = 0; i < count; i++) if (a[i] != b[i]) return false;
                }
                return right.Position == right.Length;
            }
        }

        public static void ValidateImportArchive(string packPath)
        {
            using (var zip = ZipFile.OpenRead(packPath))
            {
                if (zip.Entries.Count > 100000) throw new IOException("整合包包含过多文件，已停止导入");
                long expanded = 0;
                var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (ZipArchiveEntry entry in zip.Entries)
                {
                    string name = entry.FullName.Replace('\\', '/');
                    bool directory = name.EndsWith("/", StringComparison.Ordinal);
                    string normalized = name.TrimEnd('/');
                    if (normalized.Length > 0) ValidateRelativePath(normalized);
                    if (!directory && !seenFiles.Add(normalized))
                        throw new IOException("整合包归档中存在重复文件路径：" + normalized);
                    int unixMode = (entry.ExternalAttributes >> 16) & 0xF000;
                    if (unixMode == 0xA000) throw new IOException("整合包包含符号链接，已拒绝导入：" + name);
                    if (entry.Length < 0 || entry.Length > 8L * 1024 * 1024 * 1024)
                        throw new IOException("整合包单个文件超过安全上限：" + name);
                    expanded = checked(expanded + entry.Length);
                    if (expanded > 16L * 1024 * 1024 * 1024)
                        throw new IOException("整合包解压总大小超过安全上限");
                    if (!directory && entry.Length > 512L * 1024 * 1024 && entry.CompressedLength > 0
                        && entry.Length / Math.Max(1, entry.CompressedLength) > 1000)
                        throw new IOException("整合包包含异常压缩比文件，已拒绝导入：" + name);
                }
            }
        }

        /// <summary>解压完整游戏客户端到新建的私有目录；清单/包内容的路径校验复用导入安全策略。</summary>
        public static void ExtractFullClientArchive(string zipPath, string targetDir, string baseFolder,
            CancellationToken cancellationToken, Action<long> progress = null)
        {
            ValidateImportArchive(zipPath);
            string prefix = (baseFolder ?? "").Replace('\\', '/').Trim('/');
            if (prefix.Length > 0) prefix += "/";
            Directory.CreateDirectory(targetDir);
            using (var zip = ZipFile.OpenRead(zipPath))
            {
                var files = zip.Entries.Where(entry => !entry.FullName.EndsWith("/", StringComparison.Ordinal)
                    && entry.FullName.Replace('\\', '/').StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToArray();
                long total = 0;
                byte[] buffer = new byte[128 * 1024];
                foreach (var entry in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string archivePath = entry.FullName.Replace('\\', '/');
                    string relative = archivePath.Substring(prefix.Length);
                    if (string.IsNullOrWhiteSpace(relative)) continue;
                    // A complete client archive must preserve launcher-managed roots such
                    // as versions/, libraries/ and assets/. Unlike an instance override,
                    // this destination is a fresh private extraction root, so apply the
                    // same containment/name checks while allowing those top-level folders.
                    string destination = ResolveFullClientPath(targetDir, relative);
                    string parent = Path.GetDirectoryName(destination);
                    using (var pinned = new ModpackContentPath.PinnedDirectory(parent, create: true))
                    using (Stream input = entry.Open())
                    using (var output = new FileStream(destination.Length >= 260 ? ExtendedArchiveIoPath(destination) : destination,
                        FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        if (destination.Length < 260) ModpackContentPath.VerifyHandle(output.SafeFileHandle, destination, false);
                        int read;
                        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            output.Write(buffer, 0, read);
                            total = checked(total + read);
                            if (total > 16L * 1024 * 1024 * 1024) throw new IOException("完整客户端解压体积超过安全上限");
                            if (progress != null) progress(read);
                        }
                    }
                }
            }
        }

        private static string ResolveFullClientPath(string root, string relative)
        {
            string normalized = (relative ?? "").Replace('\\', '/');
            ValidateRelativePath(normalized);
            foreach (string part in normalized.Split('/'))
            {
                string stem = part.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
                if (part.EndsWith(".", StringComparison.Ordinal) || part.EndsWith(" ", StringComparison.Ordinal)
                    || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || part.IndexOf(':') >= 0
                    || stem == "CON" || stem == "PRN" || stem == "AUX" || stem == "NUL"
                    || stem == "CONIN$" || stem == "CONOUT$"
                    || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
                        && "123456789¹²³".IndexOf(stem[3]) >= 0))
                    throw new IOException("完整客户端包含 Windows 不支持的文件名：" + relative);
            }
            string prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string destination = Path.GetFullPath(Path.Combine(root, normalized.Replace('/', Path.DirectorySeparatorChar)));
            if (!destination.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                throw new IOException("完整客户端文件路径超出目标游戏目录：" + relative);
            return destination;
        }

        internal static void ValidateRelativePath(string relative)
        {
            if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.IndexOf(':') >= 0
                || relative.IndexOf('\0') >= 0 || relative.StartsWith("/", StringComparison.Ordinal))
                throw new IOException("整合包包含无效或绝对文件路径：" + relative);
            foreach (string part in relative.Split('/'))
                if (part.Length == 0 || part == "." || part == "..")
                    throw new IOException("整合包包含路径穿越：" + relative);
        }

        private static void CleanupFreshTarget(string installName, string markerToken)
        {
            try
            {
                string id = U.NormalizeVersionName((installName ?? "").Trim());
                string dir = Paths.VersionDir(id);
                if (!Directory.Exists(dir)) return;
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) return;
                string marker = Path.Combine(dir, ".installing");
                if (File.Exists(marker) && string.Equals(File.ReadAllText(marker), markerToken, StringComparison.Ordinal))
                    Directory.Delete(dir, true);
            }
            catch { }
        }

        private static string InstallFromFileCore(string packPath, Job job, string installName, bool freshImport, string markerToken, string baseFolder = "")
        {
            ValidateImportArchive(packPath);
            // ---------- 2) 读索引 ----------
            baseFolder = (baseFolder ?? "").Replace('\\', '/').Trim('/');
            if (baseFolder.Length > 0) baseFolder += "/";
            string indexJson = ReadEntry(packPath, baseFolder + "modrinth.index.json");
            if (string.IsNullOrEmpty(indexJson)) throw new Exception("整合包缺少 modrinth.index.json，无法安装");

            var index = Json.AsObject(Json.Parse(indexJson));
            if (index == null) throw new Exception("整合包索引格式错误");

            string name = Json.Str(index, "name", "Modpack");
            string packVersion = Json.Str(index, "versionId", "");
            var deps = Json.Obj(index, "dependencies");
            if (deps == null) throw new Exception("整合包没有声明依赖版本");

            string mc = Json.Str(deps, "minecraft");
            if (string.IsNullOrEmpty(mc)) throw new Exception("整合包没有指定 Minecraft 版本");

            // A modpack import is always a fresh instance. Check the destination before
            // installing shared base/loader files so a name collision cannot mutate the
            // existing instance as a side effect of a rejected import.
            string packId = U.NormalizeVersionName(string.IsNullOrWhiteSpace(installName)
                ? "pack-" + name + (string.IsNullOrEmpty(packVersion) ? "" : "-" + packVersion)
                : installName.Trim());
            EnsureFreshTarget(packId);

            string kind = null, loaderVer = null;
            string fabric = Json.Str(deps, "fabric-loader");
            string quilt = Json.Str(deps, "quilt-loader");
            string forge = Json.Str(deps, "forge");
            string neoforge = Json.Str(deps, "neoforge");
            int loaderCount = new[] { fabric, quilt, forge, neoforge }.Count(value => !string.IsNullOrWhiteSpace(value));
            if (loaderCount > 1) throw new IOException("整合包声明了多个游戏加载器，无法安全确定安装方式");
            if (!string.IsNullOrEmpty(fabric)) { kind = "fabric"; loaderVer = fabric; }
            else if (!string.IsNullOrEmpty(quilt)) { kind = "quilt"; loaderVer = quilt; }
            else if (!string.IsNullOrEmpty(forge)) { kind = "forge"; loaderVer = forge; }
            else if (!string.IsNullOrEmpty(neoforge)) { kind = "neoforge"; loaderVer = neoforge; }

            if (!index.TryGetValue("files", out var rawFiles) || !(rawFiles is List<object> files))
                throw new IOException("Modrinth 整合包索引缺少 files 数组或格式错误，已停止导入");
            ValidatePackagePathsAtRoot(packPath, files, Paths.VersionDir(packId), baseFolder);

            // Create the private instance directory before starting independent work.
            // Its marker keeps partial content hidden and lets fresh imports clean up
            // safely if any parallel branch fails.
            string dir = Paths.VersionDir(packId);
            if (Directory.Exists(dir)) throw new IOException("不可与现有游戏实例重名：" + packId);
            using var pinnedInstance = new ModpackContentPath.PinnedDirectory(dir, create: true);
            using (var markerFile = new FileStream(Path.Combine(dir, ".installing"), FileMode.CreateNew, FileAccess.Write))
            using (var writer = new StreamWriter(markerFile)) writer.Write(markerToken);

            string parent = null;
            TaskProgress preparedProgress;
            if (job != null)
            {
                preparedProgress = PreparePackBranches(job, mc, kind, loaderVer, out parent,
                    new ParallelInstallBranches.Branch("整合包文件", 0.5, child =>
                        DownloadModrinthFiles(files, dir, child), estimateDownload: true),
                    new ParallelInstallBranches.Branch("配置解压", 0.1, child =>
                        ExtractOverrides(packPath, dir, child, baseFolder)));
            }
            else
            {
                parent = PrepareBase(mc, null);
                DownloadModrinthFiles(files, dir, null);
                ExtractOverrides(packPath, dir, null, baseFolder);
                preparedProgress = new TaskProgress { Phase = "并行准备整合包：完成" };
            }

            // ---------- 3) 装加载器 ----------
            if (kind != null && !(job != null && CanOverlapPackLoader(kind)))
            {
                if (job != null) job.Phase = "安装 " + kind + " " + loaderVer;
                try
                {
                    var choice = new LoaderChoice
                    {
                        Kind = kind,
                        GameVersion = mc,
                        LoaderVersion = loaderVer
                    };
                    using (job == null ? null : job.ScopeProgress(60, 82))
                        parent = Loaders.Install(choice, job);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { throw new IOException("整合包加载器安装失败：" + ex.Message, ex); }
            }

            // ---------- 4) 建整合包版本 ----------
            var meta = new Dictionary<string, object>();
            meta["id"] = packId;
            meta["inheritsFrom"] = parent;
            meta["type"] = "release";
            meta[Pel.VersionBranding.Modpack] = name;
            meta[Pel.VersionBranding.Loader] = kind ?? "vanilla";
            meta[Pel.VersionBranding.Minecraft] = mc;
            meta[Pel.VersionBranding.LoaderVersion] = loaderVer ?? "";
            meta[Pel.VersionBranding.InstalledAt] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            using (var configFile = new FileStream(Paths.VersionJson(packId), FileMode.CreateNew, FileAccess.Write))
            using (var writer = new StreamWriter(configFile)) writer.Write(Json.Stringify(meta, true));
            Log.Info("已创建整合包版本：" + packId + "（继承自 " + parent + "）");

            // ---------- 5) 下载清单里的文件与解压 overrides 已并行完成 ----------
            // The content branches write disjoint paths after ValidatePackagePaths.
            // Remove the temporary download directory left by the downloader only
            // after all workers have joined.
            string downloadDirectory = Path.Combine(dir, ModpackContentPath.DownloadDirectory);
            if (Directory.Exists(downloadDirectory)) Directory.Delete(downloadDirectory, false);

            // ---------- 6) 打开版本隔离 ----------
            // 整合包的 mods/config 都在自己的目录里，必须隔离才不污染其它版本
            try { Config.Current.Set("isolated", true); }
            catch { }

            if (job != null) job.Phase = "整理整合包版本文件";
            if (job != null) job.Pump();
            File.Copy(Paths.VersionJar(mc), Paths.VersionJar(packId), false);
            if (!freshImport) File.Delete(Path.Combine(dir, ".installing"));
            if (job != null) job.ReportProgressSnapshot(preparedProgress, 100, "整合包安装完成");

            return packId;
        }

        private static bool CanRetryModrinthFile(Exception error)
        {
            if (FileTransfer.IsDiskFull(error)) return false;
            for (var cause = error; cause != null; cause = cause.InnerException)
            {
                if (cause is CurseForgeFileUnavailableException || cause is InvalidDataException || cause is UnauthorizedAccessException ||
                    cause is ArgumentException || cause is NotSupportedException) return false;
                if (cause is HttpStatusException status)
                    return status.Status == 408 || status.Status == 429 || status.Status >= 500;
            }
            // Keep the existing bounded recovery for opaque transport failures,
            // including route exhaustion that has no structured HTTP status.
            return true;
        }


        private static void DownloadModrinthFiles(List<object> files, string dir, Job job)
        {
            using var routeHealth = new ModpackRouteHealth();
            if (files != null && files.Count > 0)
            {
                bool exactByteTotal = files.All(item =>
                {
                    var fd = Json.AsObject(item);
                    if (fd == null || Json.Str(Json.Obj(fd, "env"), "client") == "unsupported"
                        || string.IsNullOrEmpty(Json.Str(fd, "path")) || Json.Long(fd, "fileSize", 0) <= 0) return false;
                    var downloads = Json.Arr(fd, "downloads");
                    return downloads != null && downloads.Count > 0;
                });
                long totalBytes = exactByteTotal
                    ? files.Sum(f => Json.Long(Json.AsObject(f), "fileSize", 0)) : 0;
                if (job != null) job.BeginPhase("下载整合包内容（" + files.Count + " 个文件）", files.Count,
                    totalBytes, exactByteTotal);
                var activeFiles = new ConcurrentDictionary<string, byte>();
                int workerCount = Math.Min(files.Count, Math.Max(1, Math.Min(64, Pel.Store.LoadSettings().DownloadThreads)));
                // Start the few largest artifacts early so they overlap with the
                // rest of the pack instead of becoming a single-file tail.
                // Preserve manifest order for every other item (including ties).
                const int largeFileHeadStartCount = 16;
                var indexed = files.Select((item, index) => new
                {
                    Item = item,
                    Index = index,
                    Size = Json.Long(Json.AsObject(item), "fileSize", 0)
                }).ToArray();
                var headStart = indexed.OrderByDescending(x => x.Size).ThenBy(x => x.Index)
                    .Take(Math.Min(largeFileHeadStartCount, indexed.Length)).Select(x => x.Index).ToHashSet();
                var ordered = indexed.Where(x => headStart.Contains(x.Index))
                    .OrderByDescending(x => x.Size).ThenBy(x => x.Index)
                    .Concat(indexed.Where(x => !headStart.Contains(x.Index)).OrderBy(x => x.Index))
                    .Select(x => x.Item).ToArray();
                var userCancellation = job == null ? CancellationToken.None : job.CancellationToken;
                using var watchdog = new ModpackDownloadWatchdog(userCancellation,
                    TimeSpan.FromSeconds(DownloadNoProgressTimeoutSeconds));
                var ct = watchdog.Token;
                int next = -1, failed = 0;
                var phaseGate = new object();
                var phaseThrottle = new Throttle(250);
                void ReportActive()
                {
                    if (job == null) return;
                    lock (phaseGate)
                    {
                        var names = activeFiles.Keys;
                        if (names.Count != 0 && phaseThrottle.Check())
                            job.Phase = "正在处理 " + names.Count + " 个文件：" + string.Join("、", names.Take(2));
                    }
                }
                async Task DownloadItemAsync(object item)
                {
                    var fd = Json.AsObject(item);
                    if (fd == null) { if (job != null) job.AddFile(0); return; }
                    if (job != null) job.Pump();
                    var env = Json.Obj(fd, "env");
                    if (Json.Str(env, "client") == "unsupported") { if (job != null) job.AddFile(0); return; }
                    string rel = Json.Str(fd, "path");
                    if (string.IsNullOrEmpty(rel)) { if (job != null) job.AddFile(0); return; }

                    List<object> downloads = Json.Arr(fd, "downloads");
                    if (downloads == null || downloads.Count == 0) throw new IOException("整合包文件缺少下载地址：" + rel);

                    string dest = ResolveDownloadPath(dir, rel);
                    string scratch = Path.Combine(dir, ModpackContentPath.DownloadDirectory);
                    using var pinnedScratch = new ModpackContentPath.PinnedDirectory(scratch, create: true);
                    string stagedFile = Path.Combine(scratch, Guid.NewGuid().ToString("N") + Path.GetExtension(dest));
                    long size = Json.Long(fd, "fileSize", 0);
                    var hashes = Json.Obj(fd, "hashes");
                    string sha1 = Json.Str(hashes, "sha1");
                    var candidates = downloads.OfType<string>().Select(s => s.Trim())
                        .Where(s => Uri.TryCreate(s, UriKind.Absolute, out var uri) &&
                            (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) && uri.UserInfo.Length == 0)
                        .Distinct(StringComparer.Ordinal).ToArray();
                    if (candidates.Length == 0) throw new IOException("整合包文件没有可用的 HTTP 下载地址：" + rel);
                    try
                    {
                        activeFiles.TryAdd(rel, 0);
                        ReportActive();
                        var fileProgress = new ModpackFileProgress(n => job?.AddBytes(n), watchdog.MadeProgress);
                        // Keep the existing file-level recovery budget for network
                        // failures, but don't repeat a known deterministic rejection.
                        for (int fileAttempt = 1; ; fileAttempt++)
                        {
                            try
                            {
                                await FileTransfer.DownloadVerifiedPackArtifactAsync(candidates, stagedFile,
                                    sha1, size, ArtifactSizePolicy.Hint, n =>
                                    {
                                        job?.Pump();
                                        fileProgress.Report(n, FileTransfer.RestoredProgress.Value);
                                    }, ct).ConfigureAwait(false);
                                break;
                            }
                            catch (OperationCanceledException) { throw; }
                            catch (Exception retryError) when (fileAttempt < 4 && CanRetryModrinthFile(retryError))
                            {
                                // The next transfer credits its saved prefix again.
                                // Undo this attempt's displayed bytes, not its checkpoint.
                                fileProgress.RewindAttempt();
                                Log.Warn("整合包文件下载失败，第 " + fileAttempt + " 次重试：" + rel
                                    + "；原因=" + retryError.Message);
                                await Task.Delay(1500, ct).ConfigureAwait(false);
                            }
                        }
                        long actual = U.FileSize(stagedFile);
                        if (actual <= 0) throw new IOException("下载失败：文件为空");
                        ct.ThrowIfCancellationRequested();
                        ModpackContentPath.PublishDownload(stagedFile, dest);
                        if (job != null)
                        {
                            if (exactByteTotal) job.AdjustTotalBytes(actual - size);
                            else job.AddFileTotalBytes(actual);
                            long remainingCredit = actual - fileProgress.CreditedBytes;
                            if (remainingCredit != 0)
                            {
                                // A reused file counts toward completion, not network speed.
                                bool previous = FileTransfer.RestoredProgress.Value;
                                try { FileTransfer.RestoredProgress.Value = true; job.AddBytes(remainingCredit); }
                                finally { FileTransfer.RestoredProgress.Value = previous; }
                            }
                            job.AddFile(0);
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        throw new IOException("整合包文件下载失败：" + rel + " —— " + ex.Message, ex);
                    }
                    finally
                    {
                        try { File.Delete(stagedFile); } catch { }
                        byte ignored;
                        activeFiles.TryRemove(rel, out ignored);
                        ReportActive();
                    }
                }
                async Task WorkerAsync()
                {
                    try
                    {
                        while (Volatile.Read(ref failed) == 0)
                        {
                            ct.ThrowIfCancellationRequested();
                            int index = Interlocked.Increment(ref next);
                            if (index >= ordered.Length) return;
                            await DownloadItemAsync(ordered[index]).ConfigureAwait(false);
                            watchdog.MadeProgress();
                        }
                    }
                    catch { Volatile.Write(ref failed, 1); throw; }
                }
                try { Task.WhenAll(Enumerable.Range(0, workerCount).Select(_ => WorkerAsync())).GetAwaiter().GetResult(); }
                catch (OperationCanceledException) when (watchdog.TimedOut && !userCancellation.IsCancellationRequested)
                {
                    string stalled = string.Join("、", activeFiles.Keys.Take(3));
                    throw new IOException("整合包文件下载连续 " + DownloadNoProgressTimeoutSeconds
                        + " 秒无有效进展" + (stalled.Length == 0 ? "" : "（当前文件：" + stalled + "）")
                        + "，已停止本次安装。请检查下载线路后重试。");
                }
                Log.Info("整合包文件下载完成：" + files.Count + " 个清单项（文件并行上限 " + workerCount + "）");
            }
        }

        internal static void ValidatePackagePaths(string packPath, List<object> files, string instanceRoot)
            => ValidatePackagePathsAtRoot(packPath, files, instanceRoot, "");

        private static void ValidatePackagePathsAtRoot(string packPath, List<object> files, string instanceRoot, string baseFolder)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var zip = ZipFile.OpenRead(packPath))
            {
                if (zip.Entries.Count > 100000) throw new IOException("整合包包含过多文件，已停止导入");
                foreach (ZipArchiveEntry entry in zip.Entries)
                {
                    string name = entry.FullName.Replace('\\', '/');
                    if (!name.StartsWith(baseFolder, StringComparison.OrdinalIgnoreCase)) continue;
                    name = name.Substring(baseFolder.Length);
                    string relative = null;
                    if (name.StartsWith("overrides/", StringComparison.OrdinalIgnoreCase)) relative = name.Substring(10);
                    else if (name.StartsWith("client-overrides/", StringComparison.OrdinalIgnoreCase)) relative = name.Substring(17);
                    if (string.IsNullOrEmpty(relative)) continue;
                    bool directory = relative.EndsWith("/", StringComparison.Ordinal);
                    string key = ModpackContentPath.Resolve(instanceRoot, directory ? relative.Substring(0, relative.Length - 1) : relative);
                    if (directory) continue;
                    if (!seen.Add(key)) throw new IOException("整合包覆盖目录中存在重名文件：" + relative);
                }
            }
            if (files == null) return;
            foreach (object raw in files)
            {
                var fd = Json.AsObject(raw);
                if (fd == null) throw new IOException("整合包文件清单格式错误");
                var env = Json.Obj(fd, "env");
                if (Json.Str(env, "client") == "unsupported") continue;
                string relative = Json.Str(fd, "path");
                if (string.IsNullOrWhiteSpace(relative)) throw new IOException("整合包文件缺少路径");
                string key = ResolveDownloadPath(instanceRoot, relative);
                if (!seen.Add(key)) throw new IOException("整合包清单与覆盖目录包含同名文件：" + relative);
            }
        }

        /// <summary>确保原版父版本已安装，返回可继承的版本 id。</summary>
        public static string PrepareBaseForImport(string mc, Job job)
        {
            return PrepareBase(mc, job);
        }

        internal static bool CanOverlapPackLoader(string kind) =>
            Pel.StagedDownloadReuse.IsActive && Loaders.SupportsStagedPackInstall(kind);

        internal static TaskProgress PreparePackBranches(Job job, string mc, string kind, string loaderVersion,
            out string versionParent, params ParallelInstallBranches.Branch[] content)
        {
            bool overlapLoader = CanOverlapPackLoader(kind);
            bool useStagedResources = overlapLoader || (Pel.StagedDownloadReuse.IsActive
                && (string.IsNullOrEmpty(kind) || kind == "vanilla"));
            using var baseReady = new ManualResetEventSlim(false);
            using var runtimeReady = new ManualResetEventSlim(false);
            bool runtimeSucceeded = false, baseSucceeded = false;
            string vanilla = null, loader = null;
            var branches = new List<ParallelInstallBranches.Branch>
            {
                new ParallelInstallBranches.Branch("游戏本体", 0.4, child =>
                {
                    child.Phase = "准备 Minecraft " + mc;
                    try
                    {
                        vanilla = PrepareBase(mc, child, useStagedResources ? (Action)(() =>
                        {
                            runtimeSucceeded = true;
                            runtimeReady.Set();
                        }) : null);
                        baseSucceeded = true;
                    }
                    finally
                    {
                        // Also wake waiters on a cancelled/failed base branch.
                        runtimeReady.Set();
                        baseReady.Set();
                    }
                }),
            };
            if (overlapLoader)
            {
                branches.Add(new ParallelInstallBranches.Branch(kind + " 准备与安装", 0.3, child =>
                {
                    try
                    {
                        loader = Loaders.InstallForStagedPack(new LoaderChoice
                        {
                            Kind = kind, GameVersion = mc, LoaderVersion = loaderVersion
                        }, child, (worker, readiness) =>
                        {
                            bool runtimeOnly = readiness == PackBaseReadiness.Runtime;
                            (runtimeOnly ? runtimeReady : baseReady).Wait(worker.CancellationToken);
                            if (!(runtimeOnly ? runtimeSucceeded : baseSucceeded)) throw new OperationCanceledException();
                        });
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { throw new IOException("整合包 " + kind + " 安装失败：" + ex.Message, ex); }
                }));
            }
            branches.AddRange(content);
            var progress = ParallelInstallBranches.Run(job, "并行准备整合包", 0,
                overlapLoader ? 90 : 60, branches.ToArray());
            versionParent = overlapLoader ? loader : vanilla;
            return progress;
        }

        private static void EnsureFreshTarget(string packId)
        {
            if (string.IsNullOrWhiteSpace(packId)) throw new IOException("整合包实例名称无效");
            if (Pel.VersionDeletionService.IsDeleting(Pel.Store.McDir, packId))
                throw new IOException("这个版本仍有删除清理任务，暂时不能安装同名整合包");
            if (Directory.Exists(Paths.VersionDir(packId)))
                throw new IOException("不可与现有游戏实例重名：" + packId);
            if (Pel.Instances.Find(packId) != null
                || Pel.Store.ListInstalled(Pel.Store.LoadSettings()).Any(v =>
                    string.Equals(Json.Str(v, "id"), packId, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("不可与现有游戏实例重名：" + packId);
        }

        private static string PrepareBase(string mc, Job job, Action runtimeReady = null)
        {
            try
            {
                if (runtimeReady == null) Installer.EnsureInstalled(mc, job, false);
                else Installer.EnsureInstalledForStagedPack(mc, job, runtimeReady);
                return mc;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                throw new IOException("整合包需要 Minecraft " + mc + "，自动安装失败：" + ex.Message, ex);
            }
        }

        private static string ResolveDownloadPath(string root, string relative)
        {
            string dest = ModpackContentPath.Resolve(root, relative);
            if (dest.Length >= 260) throw new IOException("整合包下载目标路径过长：" + relative);
            return dest;
        }

        private static string ResolvePackagePath(string root, string relative, bool archiveOverride)
        {
            if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative)
                || relative.IndexOf(':') >= 0 || relative.IndexOf('\0') >= 0)
                throw new IOException("整合包包含无效或绝对文件路径：" + relative);
            if (archiveOverride)
            {
                var normalized = relative.Replace('\\', '/');
                ValidateRelativePath(normalized);
                foreach (string part in normalized.Split('/'))
                {
                    string stem = part.Split('.')[0].TrimEnd().ToUpperInvariant();
                    if (part.EndsWith(".") || part.EndsWith(" ") || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                        || stem == "CON" || stem == "PRN" || stem == "AUX" || stem == "NUL"
                        || stem == "CONIN$" || stem == "CONOUT$"
                        || (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT"))
                            && "123456789¹²³".IndexOf(stem[3]) >= 0))
                        throw new IOException("整合包包含 Windows 不支持的文件名：" + relative);
                }
            }
            string prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string result = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!result.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) throw new IOException("整合包文件路径超出实例目录：" + relative);
            // PEL targets .NET Framework 4.8 without opting into Windows' long-path
            // manifest policy. Fail with a useful explanation instead of letting
            // Directory.CreateDirectory/FileStream surface a misleading path error.
            if (!archiveOverride && result.Length >= 260)
                throw new IOException("整合包中的文件路径超过 Windows 传统路径长度限制（"
                    + result.Length + " 个字符）。请将 Minecraft 游戏目录移到更短的路径后重试：" + relative);
            return result;
        }

        // Use extended paths only for filesystem IO, not in version metadata or Java arguments.
        internal static string ExtendedArchiveIoPath(string absolutePath)
        {
            if (absolutePath.StartsWith(@"\\?\", StringComparison.Ordinal)) return absolutePath;
            return absolutePath.StartsWith(@"\\", StringComparison.Ordinal)
                ? @"\\?\UNC\" + absolutePath.Substring(2)
                : @"\\?\" + absolutePath;
        }

        private static void ExtractOverrideEntry(ZipArchiveEntry entry, string root, string relative, Job job,
            bool allowIdenticalExisting = false)
        {
            string destination = ResolvePackagePath(root, relative, true);
            string parent = Path.GetDirectoryName(destination);
            if (destination.Length >= 260 || parent.Length >= 248)
            {
                parent = ExtendedArchiveIoPath(parent);
                destination = ExtendedArchiveIoPath(destination);
            }
            U.EnsureDir(parent);
            if (allowIdenticalExisting && File.Exists(destination))
            {
                if (!ArchiveEntryMatches(entry, destination, job))
                    throw new IOException("CurseForge 整合包的归档与下载清单包含不同内容的同名文件，未覆盖：" + relative);
                return;
            }
            CopyArchiveEntry(entry, destination, job, reportProgress: job != null);
        }

        private static bool ArchiveEntryMatches(ZipArchiveEntry entry, string destination, Job job)
        {
            using (var existing = File.OpenRead(destination))
            using (var archived = entry.Open())
            {
                if (existing.Length != entry.Length) return false;
                byte[] left = new byte[64 * 1024], right = new byte[left.Length];
                int count;
                while ((count = archived.Read(left, 0, left.Length)) > 0)
                {
                    if (job != null) job.Pump();
                    int offset = 0;
                    while (offset < count)
                    {
                        int read = existing.Read(right, offset, count - offset);
                        if (read == 0) return false;
                        offset += read;
                    }
                    for (int i = 0; i < count; i++) if (left[i] != right[i]) return false;
                }
                return existing.Position == existing.Length;
            }
        }

        /// <summary>读取 zip 里的一个文本条目。</summary>
        public static string ReadImportEntry(string zipPath, string entryName, int maxBytes)
        {
            using (var zip = ZipFile.OpenRead(zipPath))
            {
                ZipArchiveEntry entry = zip.GetEntry(entryName);
                if (entry == null) return null;
                if (entry.Length > maxBytes) throw new IOException("整合包索引文件超过安全上限：" + entryName);
                using (var input = entry.Open())
                using (var output = new MemoryStream())
                {
                    byte[] buffer = new byte[81920];
                    int read;
                    while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        if (output.Length + read > maxBytes) throw new IOException("整合包索引文件超过安全上限：" + entryName);
                        output.Write(buffer, 0, read);
                    }
                    return Encoding.UTF8.GetString(output.ToArray());
                }
            }
        }

        private static string ReadEntry(string zipPath, string entryName)
        {
            return ReadImportEntry(zipPath, entryName, 16 * 1024 * 1024);
        }

    /// <summary>Extract a CurseForge override root with the same path checks as MRPACK.</summary>
    public static void ExtractCurseForgeOverrides(string zipPath, string targetDir, string overrideRoot, Job job = null)
    {
        if (string.IsNullOrWhiteSpace(overrideRoot)) throw new IOException("整合包未指定有效的配置目录");
        string root = overrideRoot.Replace('\\', '/').Trim('/');
        ValidateRelativePath(root);
        using (var zip = ZipFile.OpenRead(zipPath))
        {
            string prefix = root + "/";
            var entries = zip.Entries.Where(entry =>
            {
                string name = entry.FullName.Replace('\\', '/');
                return name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                    && name.Length > prefix.Length && !name.EndsWith("/", StringComparison.Ordinal);
            }).ToArray();
            if (job != null) job.BeginPhase("解压整合包配置（" + entries.Length + " 个文件）", entries.Length,
                entries.Sum(entry => entry.Length), true);
            foreach (ZipArchiveEntry entry in entries)
            {
                if (job != null) job.Pump();
                string name = entry.FullName.Replace('\\', '/');
                if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                string rel = name.Substring(prefix.Length);
                if (string.IsNullOrEmpty(rel) || rel.EndsWith("/", StringComparison.Ordinal)) continue;
                ExtractOverrideEntry(entry, targetDir, rel, job, allowIdenticalExisting: true);
                if (job != null) job.AddFile(entry.Length);
            }
        }
    }

        /// <summary>把 overrides 与 client-overrides 铺到目标目录。</summary>
    private static void ExtractOverrides(string zipPath, string targetDir, Job job, string baseFolder = "")
        {
            baseFolder = (baseFolder ?? "").Replace('\\', '/').Trim('/');
            if (baseFolder.Length > 0) baseFolder += "/";
            using (var zip = ZipFile.OpenRead(zipPath))
            {
                var entries = zip.Entries.Where(entry =>
                {
                    string name = entry.FullName.Replace('\\', '/');
                    return (name.StartsWith(baseFolder + "overrides/", StringComparison.OrdinalIgnoreCase)
                        || name.StartsWith(baseFolder + "client-overrides/", StringComparison.OrdinalIgnoreCase))
                        && !name.EndsWith("/", StringComparison.Ordinal);
                }).ToArray();
                if (job != null)
                    job.BeginPhase("解压整合包配置（" + entries.Length + " 个文件）", entries.Length,
                        entries.Sum(entry => entry.Length), true);
                foreach (ZipArchiveEntry entry in entries)
                {
                    if (job != null) job.Pump();
                    string name = entry.FullName.Replace('\\', '/');
                    string rel = null;
                    if (name.StartsWith(baseFolder + "overrides/", StringComparison.OrdinalIgnoreCase))
                        rel = name.Substring((baseFolder + "overrides/").Length);
                    else if (name.StartsWith(baseFolder + "client-overrides/", StringComparison.OrdinalIgnoreCase))
                        rel = name.Substring((baseFolder + "client-overrides/").Length);

                    if (string.IsNullOrEmpty(rel) || rel.EndsWith("/")) continue;

                    string destination = ModpackContentPath.Resolve(targetDir, rel);
                    using (var pinnedParent = new ModpackContentPath.PinnedDirectory(Path.GetDirectoryName(destination), create: true))
                        CopyArchiveEntry(entry, destination.Length >= 260 ? ExtendedArchiveIoPath(destination) : destination,
                            job, destination, reportProgress: true);
                    if (job != null) job.AddFile(entry.Length);
                }
            }
        }

        private static void CopyArchiveEntry(ZipArchiveEntry entry, string dest, Job job, string expectedFinalPath = null,
            bool reportProgress = false)
        {
            // CreateNew prevents an archive override from silently replacing an existing file.
            using (Stream input = entry.Open())
            using (var output = new FileStream(dest, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                if (expectedFinalPath != null) ModpackContentPath.VerifyHandle(output.SafeFileHandle, expectedFinalPath, false);
                byte[] buffer = new byte[128 * 1024];
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (job != null) job.Pump();
                    output.Write(buffer, 0, read);
                    TransferMetrics.Written(read);
                    if (reportProgress && job != null) job.AddBytes(read);
                }
            }
        }
    }
}
