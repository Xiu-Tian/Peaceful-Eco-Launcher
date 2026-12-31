using System;
using System.IO;
using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Geode.Core
{
    // Pre-1.13 Forge ships its runtime inside the installer. Do not generalize this
    // to modern Forge/NeoForge artifacts which must be produced by processors.
    internal static class LegacyForgeRuntime
    {
        private const string Prefix = "net.minecraftforge:forge:";
        private static readonly Regex Version = new Regex(
            @"^1\.(?:[7-9]|1[012])(?:\.\d+)?-\d+\.\d+\.\d+\.\d+(?:-1\.\d+(?:\.\d+)?)?$",
            RegexOptions.CultureInvariant);

        internal static bool Supports(string version) => version != null && Version.IsMatch(version);

        internal static string RelativePath(string version) =>
            "net/minecraftforge/forge/" + version + "/forge-" + version + ".jar";

        internal static string Identify(string coordinate, string relativePath)
        {
            if (coordinate == null || !coordinate.StartsWith(Prefix, StringComparison.Ordinal)) return null;
            string version = coordinate.Substring(Prefix.Length);
            return Supports(version) && string.Equals(relativePath?.Replace('\\', '/'), RelativePath(version), StringComparison.Ordinal)
                ? version : null;
        }

        internal static async Task<string> GetInstallerAsync(string version, CancellationToken ct)
        {
            if (!Supports(version)) throw new IOException("未知的旧版 Forge 版本");
            string baseUrl = "https://maven.minecraftforge.net/net/minecraftforge/forge/" + version + "/forge-" + version + "-installer.jar";
            // Authenticate mirror downloads against the official sidecar. The
            // installer is only read as an archive, never executed for repair.
            string hash = Downloader.GetString(baseUrl + ".sha1", null, null, ct).Trim();
            if (!Regex.IsMatch(hash, @"\A[0-9a-fA-F]{40}\z")) throw new IOException("Forge 安装器的官方 SHA-1 无效");
            string cache = Path.Combine(Paths.CacheDir, "legacy-forge", hash.ToLowerInvariant() + ".jar");
            if (!FileTransfer.IsUsable(cache, hash, -1))
                await Pel.Net.DownloadAsync(baseUrl, cache, 0, hash, null, ct).ConfigureAwait(false);
            return cache;
        }

        internal static void Restore(string installer, string version, string libraries, string hash, long size, CancellationToken ct)
        {
            if (!Supports(version)) throw new IOException("未知的旧版 Forge 版本");
            string rel = RelativePath(version);
            string destination = Path.Combine(libraries, rel.Replace('/', Path.DirectorySeparatorChar));
            using (var zip = ZipFile.OpenRead(installer))
            {
                var entry = zip.GetEntry("maven/" + rel);
                if (entry == null)
                {
                    var profileEntry = zip.GetEntry("install_profile.json");
                    if (profileEntry != null)
                        using (var reader = new StreamReader(profileEntry.Open()))
                        {
                            var install = Json.Obj(Json.AsObject(Json.Parse(reader.ReadToEnd())), "install");
                            if (Json.Str(install, "path") == Prefix + version)
                                entry = zip.GetEntry(Json.Str(install, "filePath", ""));
                        }
                }
                if (entry == null || entry.Length <= 0 || entry.Length > 64L * 1024 * 1024 || (size > 0 && entry.Length != size))
                    throw new IOException("Forge 官方安装器没有可用于修复的同版本运行库：" + version);

                U.EnsureParent(destination);
                string staged = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    ct.ThrowIfCancellationRequested();
                    entry.ExtractToFile(staged);
                    if (!FileTransfer.IsUsable(staged, hash, size > 0 ? size : entry.Length))
                        throw new IOException("运行库与实例要求的校验值不一致，未覆盖现有文件：" + version);
                    // Validate the JAR itself even when the instance metadata had no hash.
                    using (var jar = ZipFile.OpenRead(staged))
                        if (jar.Entries.Count == 0) throw new IOException("Forge 运行库为空：" + version);
                    ct.ThrowIfCancellationRequested();
                    if (File.Exists(destination)) File.Replace(staged, destination, null);
                    else File.Move(staged, destination);
                    Log.Info("已从官方安装包补齐 Forge 运行库：" + version);
                }
                finally { U.TryDelete(staged); }
            }
        }
    }
}
