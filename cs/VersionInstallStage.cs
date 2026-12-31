using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace Pel
{
    // External installers must see a real Minecraft root, but may only write
    // their profiles in the private workspace, never the user's version store.
    internal sealed class VersionInstallStage : IDisposable
    {
        private readonly string targetRoot, workspace, marker;
        private readonly BorrowedAssetFiles borrowedAssets;
        private string published;
        private bool committed;
        private const uint InvalidFileAttributes = 0xffffffff;
        private const uint ReparsePoint = 0x400;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetFileAttributesW")]
        private static extern uint GetFileAttributesNative(string path);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "MoveFileExW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool MoveFileExNative(string source, string target, uint flags);
        public string Root { get; }
        internal IDisposable UseDownloadReuse() => new StagedDownloadReuse(Root, targetRoot, borrowedAssets);
        // This folder is private to the staging workspace. Keep its name short:
        // deeply nested modpack overrides can otherwise cross .NET Framework's
        // legacy MAX_PATH limit before the instance is published.
        public string Id { get; } = "s";

        public VersionInstallStage()
        {
            targetRoot = Path.GetFullPath(Store.McDir);
            // Keep the private workspace compact: modpack override paths can
            // already approach MAX_PATH, so every extra staging component
            // consumes space needed by the actual archive entry.
            var parent = Path.Combine(targetRoot, ".pel");
            VersionLifecycle.RequirePathLength(parent, directory: true);
            Directory.CreateDirectory(parent);
            CheckNormal(parent);
            string token;
            string workspacePath;
            do
            {
                token = Guid.NewGuid().ToString("N");
                workspacePath = Path.Combine(parent, token.Substring(0, 10));
            }
            while (Directory.Exists(workspacePath) || File.Exists(workspacePath));
            using (var process = Process.GetCurrentProcess()) marker = process.Id + ":" + token;
            workspace = workspacePath;
            // The workspace itself is a valid game root; the redundant
            // ".minecraft" child used to add another 11 characters to every
            // extracted file path without providing isolation.
            Root = workspace;
            VersionLifecycle.RequirePathLength(Path.Combine(Root, "versions", Id, Id + ".json.tmp-" + token));
            Directory.CreateDirectory(Root);
            borrowedAssets = new BorrowedAssetFiles(targetRoot, Root);
        }

        public string Publish(Settings settings, string stagedId, string finalId)
        {
            if (published != null) throw new InvalidOperationException("安装已发布");
            string source = Child(Path.Combine(Root, "versions"), stagedId);
            CheckNormal(source);
            string sourceJson = Path.Combine(source, stagedId + ".json");
            var data = Json.Obj(Json.Parse(File.ReadAllText(sourceJson, Encoding.UTF8)));
            string jar = Path.Combine(source, stagedId + ".jar");
            if (data == null || Json.Str(Json.Pick(data, "id")) != stagedId || !File.Exists(jar)
                || new FileInfo(jar).Length == 0 || data.ContainsKey("inheritsFrom") || data.ContainsKey("jar"))
                throw new IOException("实例未生成独立的版本配置和游戏核心");

            using (Store.UseResolvedGameDir(targetRoot))
            {
                string versionRoot = Store.VersionsDir(settings);
                if (Directory.Exists(versionRoot)) CheckNormal(versionRoot);
                string target = VersionLifecycle.CheckedDirectory(settings, finalId);
                VersionLifecycle.RequireInstanceDirectory(target, finalId);
                VersionLifecycle.RequirePathLength(Path.Combine(source, finalId + ".json"));
                if (Instances.Find(finalId) != null || Directory.Exists(target) || File.Exists(target))
                    throw new IOException("已存在同名版本，未覆盖：" + finalId);
                MergeDependencies(data);
                Tasks.ThrowIfCancelled();
                if (!string.Equals(stagedId, finalId, StringComparison.Ordinal))
                {
                    data["id"] = finalId;
                    if (Json.Str(Pel.VersionBranding.Read(data, Pel.VersionBranding.Modpack)) == stagedId) data[Pel.VersionBranding.Modpack] = finalId;
                    File.Move(jar, Path.Combine(source, finalId + ".jar"));
                    File.Move(sourceJson, Path.Combine(source, finalId + ".json"));
                    string natives = Path.Combine(source, stagedId + "-natives");
                    if (Directory.Exists(natives))
                    {
                        string targetNatives = Path.Combine(source, finalId + "-natives");
                        VersionLifecycle.RequirePathLength(targetNatives, directory: true);
                        Directory.Move(natives, targetNatives);
                    }
                }
                Pel.VersionBranding.Normalize(data);
                // Also persist metadata adjustments when stagedId == finalId.
                File.WriteAllText(Path.Combine(source, finalId + ".json"), Json.Stringify(data), new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(source, ".installing"), marker);
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                MoveVersionDirectory(source, target);
                published = target;
                return target;
            }
        }

        internal void MergeDependencies(Dictionary<string, object> data)
        {
                // An index ID can refer to different revisions of the same index.
                // Verify the new instance's index even without a shared conflict.
                PrepareAssetIndexes(data, Path.Combine(Root, "assets"), Path.Combine(targetRoot, "assets"));
                foreach (string shared in new[] { "libraries", "assets", "resources" })
                {
                    var staged = Path.Combine(Root, shared);
                    if (!Directory.Exists(staged)) continue;
                    var digests = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    if (shared == "libraries")
                    {
                        foreach (var row in McVersion.RuntimeLibraries(data, OsCtx.Current(), new Dictionary<string, object>()))
                        {
                            var lib = LaunchLibrary.FromMetadata(row, staged);
                            if (lib == null || !LaunchDependencies.HasDigest(lib.Sha1)) continue;
                            if (digests.TryGetValue(lib.Path, out var previous) &&
                                !string.Equals(previous, lib.Sha1, StringComparison.OrdinalIgnoreCase))
                                digests[lib.Path] = "";
                            else digests[lib.Path] = lib.Sha1;
                        }
                    }
                    MergeShared(staged, Path.Combine(targetRoot, shared), digests,
                        shared == "assets" ? Path.Combine(staged, "objects") : null);
                }
        }

        private static void MoveVersionDirectory(string source, string target)
        {
            int[] retryDelayMs = { 150, 350, 700, 1200, 2000 };
            for (int attempt = 0; ; attempt++)
            {
                Tasks.ThrowIfCancelled();
                CheckNormal(source);
                CheckNormal(Path.GetDirectoryName(target));
                if (Directory.Exists(target) || File.Exists(target))
                    throw new IOException("已存在同名版本，未覆盖：" + Path.GetFileName(target));
                // No replace or copy flags: publication must stay atomic and
                // must never overwrite a directory created by another task.
                if (MoveFileExNative(Geode.Core.U.IoPath(source), Geode.Core.U.IoPath(target), 0)) return;
                int error = Marshal.GetLastWin32Error();
                bool sharing = error == 5 || error == 32 || error == 33;
                if (!sharing || attempt >= retryDelayMs.Length)
                    throw new IOException(sharing
                        ? "无法提交版本目录：Windows 拒绝重命名暂存目录。请关闭占用该目录的程序或检查目录权限后重试。"
                        : "无法提交版本目录（Windows 错误 " + error + "）。未覆盖现有版本。", new Win32Exception(error));
                if (attempt == 0) Geode.Core.Log.Info("版本目录暂时无法重命名，短暂等待后重试（Windows 错误 " + error + "）");
                if (Tasks.Token.WaitHandle.WaitOne(retryDelayMs[attempt])) Tasks.ThrowIfCancelled();
            }
        }

        internal async System.Threading.Tasks.Task VerifyLaunchAsync(Settings settings, string finalId, string loader = null)
        {
            if (published == null) throw new InvalidOperationException("安装尚未发布");
            using (Store.UseResolvedGameDir(targetRoot))
            {
                var command = await Launcher.BuildInstallCheckAsync(finalId, settings, OsCtx.Current()).ConfigureAwait(false);
                loader = loader ?? Json.Str(Pel.VersionBranding.Read(command.Version, Pel.VersionBranding.Loader), "vanilla");
                var liteLoader = LiteLoaderSupport.PinnedInProfile(command.Version, false);
                if (liteLoader != null && !LiteLoaderSupport.IsVerified(
                    LaunchLibrary.ResolvePath(Store.LibrariesDir(settings), liteLoader.Relative), liteLoader))
                    throw new IOException("安装后 LiteLoader 的 SHA-256 校验未通过。");

                // Modrinth imports can finish all downloads and flatten their Fabric
                // parent into the instance JSON, yet a Fabric profile may be omitted
                // from that flattened metadata. In that case the launch command still
                // names KnotClient, but the resolved classpath has no fabric-loader
                // provider at all (main-not-found with no provider coordinate). Repair
                // only this unambiguous PEL Fabric case from Fabric's versioned profile;
                // VerifyInstallationAsync will then download/validate any libraries the
                // canonical profile introduces before the instance is committed.
                if (string.Equals(loader, "fabric", StringComparison.OrdinalIgnoreCase))
                {
                    var check = LaunchDependencies.Inspect(command, "fabric", Tasks.Token);
                    if (LaunchDependencies.NeedsFabricProviderRecovery(check, loader))
                    {
                        string mc = Json.Str(Pel.VersionBranding.Read(command.Version, Pel.VersionBranding.Minecraft));
                        string loaderVersion = Json.Str(Pel.VersionBranding.Read(command.Version, Pel.VersionBranding.LoaderVersion));
                        if (!string.IsNullOrWhiteSpace(mc) && !string.IsNullOrWhiteSpace(loaderVersion))
                        {
                            Geode.Core.Log.Warn("整合包启动预检发现 Fabric 入口缺少对应加载器库，将按已声明版本补齐 Fabric profile：" + finalId);
                            await InstanceService.RepairFabricInstanceAsync(new InstanceRecord
                            {
                                Id = finalId, Mc = mc, Loader = "fabric", LoaderVersion = loaderVersion,
                            }, settings, Tasks.Token).ConfigureAwait(false);
                            command = await Launcher.BuildInstallCheckAsync(finalId, settings, OsCtx.Current()).ConfigureAwait(false);
                        }
                    }
                }
                await LaunchDependencies.VerifyInstallationAsync(command, Store.LibrariesDir(settings), loader, Tasks.Token)
                    .ConfigureAwait(false);
            }
        }

        public void Commit()
        {
            if (published == null) throw new InvalidOperationException("安装尚未发布");
            File.Delete(Path.Combine(published, ".installing"));
            committed = true;
        }

        private static string Child(string parent, string name)
        {
            if (string.IsNullOrWhiteSpace(name) || name == "." || name == ".." || Path.GetFileName(name) != name
                || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new IOException("无效的安装目录名");
            return Path.Combine(parent, name);
        }

        private static void CheckNormal(string path)
        {
            // File.GetAttributes on .NET Framework rejects the \\?\ prefix as an
            // invalid path. Cleanup uses extended paths for long modpack entries,
            // so query attributes through Win32, which accepts both normal and
            // extended paths, while retaining the reparse-point safety check.
            uint attributes = GetFileAttributesNative(Geode.Core.U.IoPath(path));
            if (attributes == InvalidFileAttributes)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法检查安装路径");
            if ((attributes & ReparsePoint) != 0)
                throw new IOException("安装不跟随重解析路径：" + path);
        }

        private void MergeShared(string source, string destination, Dictionary<string, string> digests, string assetObjects)
        {
            CheckNormal(source);
            Geode.Core.U.EnsureDir(destination);
            CheckNormal(destination);
            foreach (var fileIo in Directory.EnumerateFiles(Geode.Core.U.IoPath(source)))
            {
                Tasks.ThrowIfCancelled();
                string name = Path.GetFileName(fileIo);
                string file = Path.Combine(source, name);
                CheckNormal(file);
                string target = Geode.Core.U.IoPath(Path.Combine(destination, name));
                if (!File.Exists(target)) File.Move(Geode.Core.U.IoPath(file), target);
                else
                {
                    CheckNormal(target);
                    if (SameFile(file, target)) continue;
                    // Vignette / binarypatcher may emit a different ZIP order or
                    // timestamps on every run. Never relax a declared digest or
                    // overwrite an earlier instance's file on this basis.
                    if (!digests.ContainsKey(file) && SameForgeOutput(Path.Combine(Root, "libraries"), file, target)) continue;
                    string digest;
                    bool contentAddressed = assetObjects != null && LaunchDependencies.HasDigest(name)
                        && string.Equals(source, Path.Combine(assetObjects, name.Substring(0, 2)), StringComparison.OrdinalIgnoreCase);
                    if (contentAddressed) digest = name;
                    else digests.TryGetValue(file, out digest);

                    // A valid but different JAR might belong to another instance.
                    bool canRepair = LaunchDependencies.HasDigest(digest)
                        && Geode.Core.FileTransfer.IsUsable(file, digest, -1)
                        && (contentAddressed || (string.Equals(Path.GetExtension(target), ".jar", StringComparison.OrdinalIgnoreCase)
                            && !Geode.Core.FileTransfer.IsUsable(target, null, -1)));
                    if (!canRepair)
                        throw new IOException("已有共享文件与新实例需要的文件不一致，未覆盖：" + target);
                    Tasks.ThrowIfCancelled();
                    lock (Launcher.OptionsGate)
                    {
                        lock (Launcher.Running)
                            if (LaunchPreparation.Inspecting || Launcher.Running.Values.Any(game =>
                                ConfigurationTargets.SameDirectory(game.GameDir, targetRoot)))
                                throw new IOException("游戏正在使用共享目录，未替换损坏的依赖：" + name);
                        File.Replace(Geode.Core.U.IoPath(file), target, null);
                    }
                    Geode.Core.Log.Info("已按摘要修复损坏的共享文件：" + name);
                }
            }
            foreach (var dir in Directory.EnumerateDirectories(Geode.Core.U.IoPath(source)))
            {
                string name = Path.GetFileName(dir);
                MergeShared(Path.Combine(source, name), Path.Combine(destination, name), digests, assetObjects);
            }
        }

        private static void PrepareAssetIndexes(Dictionary<string, object> version,
            string stagedAssets, string targetAssets)
        {
            var assetIndex = Json.Obj(Json.Pick(version, "assetIndex"));
            string id = Json.Str(assetIndex != null && assetIndex.ContainsKey("id") ? assetIndex["id"] : null,
                Json.Str(version.ContainsKey("assets") ? version["assets"] : null));
            string stagedIndexes = Path.Combine(stagedAssets, "indexes");
            string targetIndexes = Path.Combine(targetAssets, "indexes");
            if (string.IsNullOrWhiteSpace(id) || !Directory.Exists(stagedIndexes)) return;
            CheckNormal(stagedIndexes);
            if (Directory.Exists(targetIndexes)) CheckNormal(targetIndexes);

            // Conflicting indexes not referenced by the final flattened version
            // are intermediate installer leftovers; they are not required by the
            // published instance and must not block it.
            foreach (string stagedFile in Directory.GetFiles(stagedIndexes, "*.json"))
            {
                // An identical intermediate alias may have been removed above.
                if (!File.Exists(stagedFile)) continue;
                CheckNormal(stagedFile);
                string fileId = Path.GetFileNameWithoutExtension(stagedFile);
                string existing = Path.Combine(targetIndexes, Path.GetFileName(stagedFile));
                bool sharedExists = File.Exists(existing);
                if (sharedExists) CheckNormal(existing);
                if (!string.Equals(fileId, id, StringComparison.OrdinalIgnoreCase))
                {
                    if (sharedExists && !SameFile(stagedFile, existing))
                    {
                        File.Delete(stagedFile);
                        Geode.Core.Log.Info("跳过未被新实例引用且与共享目录冲突的中间资源索引：" + fileId);
                    }
                    continue;
                }

                long expectedSize = Json.Long(assetIndex == null ? null : Json.Pick(assetIndex, "size"));
                string expectedSha1 = Json.Str(assetIndex == null ? null : Json.Pick(assetIndex, "sha1"));
                var info = new FileInfo(stagedFile);
                string actualSha1 = Geode.Core.U.FileSha1(stagedFile);
                if ((expectedSize > 0 && info.Length != expectedSize)
                    || (!string.IsNullOrWhiteSpace(expectedSha1)
                        && !string.Equals(actualSha1, expectedSha1, StringComparison.OrdinalIgnoreCase)))
                    throw new IOException("暂存资源索引与版本清单不一致，未发布实例或覆盖共享文件"
                        + "（索引 ID=" + fileId + "，清单大小=" + expectedSize + "，实际大小=" + info.Length
                        + "，清单 SHA-1=" + (expectedSha1 ?? "") + "，实际 SHA-1=" + actualSha1 + "）");
                var parsed = Json.Obj(Json.Parse(File.ReadAllText(stagedFile, Encoding.UTF8)));
                if (parsed == null || Json.Obj(Json.Pick(parsed, "objects")) == null)
                    throw new IOException("新实例所需的资源索引内容无效，未覆盖共享文件：" + existing);

                var selected = AssetIndexPaths.Resolve(targetIndexes, fileId, actualSha1, info.Length);
                if (string.Equals(selected.Id, fileId, StringComparison.OrdinalIgnoreCase)) continue;

                string isolatedId = selected.Id;
                string isolatedFile = Path.Combine(stagedIndexes, isolatedId + ".json");
                string isolatedTarget = selected.Path;
                if (File.Exists(isolatedTarget))
                {
                    CheckNormal(isolatedTarget);
                    if (!SameFile(stagedFile, isolatedTarget))
                        throw new IOException("资源索引隔离文件已存在但内容不一致，未覆盖：" + isolatedTarget);
                    File.Delete(stagedFile);
                }
                else if (File.Exists(isolatedFile))
                {
                    CheckNormal(isolatedFile);
                    if (!SameFile(stagedFile, isolatedFile))
                        throw new IOException("暂存区资源索引隔离文件内容不一致，未覆盖：" + isolatedFile);
                    File.Delete(stagedFile);
                }
                else File.Move(stagedFile, isolatedFile);

                AssetIndexPaths.Apply(version, assetIndex, isolatedId);
                Geode.Core.Log.Warn("共享资源索引「" + fileId + ".json」内容与新版本不同；已为新实例使用独立索引「"
                    + isolatedId + ".json」，保留原文件不变");
            }
        }

        private static bool SameFile(string left, string right)
        {
            var a = new FileInfo(Geode.Core.U.IoPath(left));
            var b = new FileInfo(Geode.Core.U.IoPath(right));
            return a.Length == b.Length && string.Equals(Geode.Core.U.FileSha1(left),
                Geode.Core.U.FileSha1(right), StringComparison.OrdinalIgnoreCase);
        }

        private static bool SameForgeOutput(string libraries, string staged, string existing)
        {
            string version = Path.GetFileName(Path.GetDirectoryName(staged));
            string expected = staged.EndsWith("-srg.jar", StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(libraries, "net", "minecraft", "client", version, "client-" + version + "-srg.jar")
                : Path.Combine(libraries, "net", "minecraftforge", "forge", version, "forge-" + version + "-client.jar");
            if (!string.Equals(staged, expected, StringComparison.OrdinalIgnoreCase)) return false;

            try
            {
                using var left = ZipFile.OpenRead(Geode.Core.U.IoPath(staged));
                using var right = ZipFile.OpenRead(Geode.Core.U.IoPath(existing));
                if (left.Entries.Count == 0 || left.Entries.Count != right.Entries.Count) return false;
                var names = new HashSet<string>(StringComparer.Ordinal);
                using var sha = SHA256.Create();
                long remaining = 512L * 1024 * 1024;
                foreach (var entry in left.Entries)
                {
                    Tasks.ThrowIfCancelled();
                    var match = right.GetEntry(entry.FullName);
                    if (match == null || !names.Add(entry.FullName) ||
                        entry.Length != match.Length || entry.Length > remaining) return false;
                    remaining -= entry.Length;
                    using var a = entry.Open();
                    using var b = match.Open();
                    if (!sha.ComputeHash(a).SequenceEqual(sha.ComputeHash(b))) return false;
                }
                return true;
            }
            catch (InvalidDataException) { return false; }
            catch (IOException) { return false; }
        }

        private static void RemoveTree(string path)
        {
            path = Geode.Core.ModpackInstaller.ExtendedArchiveIoPath(path);
            CheckNormal(path);
            foreach (var dir in Directory.GetDirectories(path)) RemoveTree(dir);
            foreach (var file in Directory.GetFiles(path)) { CheckNormal(file); File.Delete(file); }
            Directory.Delete(path);
        }

        public void Dispose()
        {
            borrowedAssets.Dispose();
            try
            {
                if (!committed && published != null && Directory.Exists(published))
                {
                    CheckNormal(published);
                    string ownership = Path.Combine(published, ".installing");
                    if (File.Exists(ownership) && File.ReadAllText(ownership) == marker) RemoveTree(published);
                }
            }
            finally
            {
                try
                {
                    if (Directory.Exists(workspace)) RemoveTree(workspace);
                    string parent = Path.GetDirectoryName(workspace);
                    if (Directory.Exists(parent))
                    {
                        CheckNormal(parent);
                        // Non-recursive: another installation may still own a workspace.
                        try { Directory.Delete(parent, false); } catch (IOException) { }
                    }
                }
                catch (Exception e) { Geode.Core.Log.Warn("版本库外的安装暂存目录未能清理：" + e.Message); }
            }
        }
    }
}
