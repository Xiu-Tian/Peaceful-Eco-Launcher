using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Pel
{
    internal static partial class LiteLoaderSupport
    {
        private const string Group = "com.mumfrey:liteloader:";
        private const string TweakClass = "com.mumfrey.liteloader.launch.LiteLoaderTweaker";
        private const string LaunchWrapper = "net.minecraft.launchwrapper.Launch";
        private const string MirrorPath = "/maven/com/mumfrey/liteloader";
        private const string Unpinned = "此 LiteLoader 配置未绑定受支持的构建，无法自动补全。请通过 PEL 新建对应实例。";

        internal sealed class Info
        {
            internal readonly string Mc, Version, Build, Route, Sha1, Sha256;
            internal readonly long Size;
            internal readonly string[] Dependencies;
            internal Info(string mc, string version, string build, string route, long size, string sha1, string sha256, params string[] dependencies)
            { Mc = mc; Version = version; Build = build; Route = route; Size = size; Sha1 = sha1; Sha256 = sha256; Dependencies = dependencies; }
            public bool Found => Mc != null;
            internal string Coordinate => Group + Version;
            // Do not overwrite a similarly named legacy SNAPSHOT from another launcher.
            internal string Relative => "pel/liteloader/" + Mc + "/" + Sha256 + "/liteloader-" + Version + ".jar";
        }

        private static readonly Info Missing = new Info(null, "", "", "", 0, "", "");
        internal static string[] SupportedVersions() => Builds.Select(x => x.Mc).ToArray();
        public static Info Latest(string mc) => Builds.FirstOrDefault(x => x.Mc == mc) ?? Missing;

        internal static Info Require(string mc, string version)
        {
            var info = Latest(mc);
            if (!info.Found)
                throw new InvalidOperationException("Minecraft " + mc + " 没有受支持的 LiteLoader 构建。");
            if (!string.IsNullOrWhiteSpace(version) && version != info.Version)
                throw new InvalidOperationException("所选 LiteLoader 构建与 Minecraft " + mc + " 不匹配。请重新选择。");
            return info;
        }

        internal static void ValidateSpec(InstanceSpec spec)
        {
            if (string.Equals(spec.Loader, "liteloader", StringComparison.OrdinalIgnoreCase)) spec.Loader = "liteloader";
            if (spec.Loader != "liteloader" && !spec.AddLiteLoader)
            {
                spec.LiteLoaderVersion = "";
                return;
            }
            if (spec.Loader != "liteloader" && spec.Loader != "forge" && spec.Loader != "optifine")
                throw new InvalidOperationException("LiteLoader 只能独立安装，或作为 Forge / OptiFine 附加组件。");
            var info = Require(spec.Mc, !string.IsNullOrEmpty(spec.LiteLoaderVersion) ? spec.LiteLoaderVersion
                : spec.Loader == "liteloader" ? spec.LoaderVersion : "");
            spec.LiteLoaderVersion = info.Version;
            if (spec.Loader == "liteloader") spec.LoaderVersion = info.Version;
        }

        internal static void ApplyProfile(Dictionary<string, object> json, string parentId, Info info, bool standalone)
        {
            var parent = Geode.Core.VersionMeta.LoadChain(parentId);
            if (parent == null) throw new InvalidOperationException("无法读取 LiteLoader 所需的基础版本 " + parentId);
            ApplyProfile(json, info, standalone, parent.MergedLibraries(), parent.MainClass,
                Geode.Core.Json.Get(parent.ChainField("arguments"), "game") is IList<object>);
        }

        internal static void ApplyProfile(Dictionary<string, object> json, Info info, bool standalone,
            IEnumerable<object> parentLibraries, string parentMain, bool modernArguments)
        {
            if (!standalone && parentMain != LaunchWrapper)
                throw new InvalidOperationException("此加载器不使用旧版 LaunchWrapper，不能叠加 LiteLoader。");
            var libraries = Json.Arr(Json.Pick(json, "libraries")).ToList();
            if (parentLibraries.Concat(libraries).Any(IsLiteLoaderLibrary))
                throw new InvalidOperationException("父配置或实例已声明 LiteLoader。");
            var inherited = new HashSet<string>(parentLibraries.Concat(libraries)
                .Select(x => LibraryKey(Json.Str(Json.Pick(x, "name"), ""))), StringComparer.OrdinalIgnoreCase);
            foreach (string dependency in info.Dependencies)
                if (inherited.Add(LibraryKey(dependency))) libraries.Add(new Dictionary<string, object> { { "name", dependency } });
            libraries.Add(new Dictionary<string, object> {
                { "name", info.Coordinate },
                { "downloads", new Dictionary<string, object> {
                    { "artifact", new Dictionary<string, object> {
                        { "path", info.Relative }, { "url", "" }, { "size", info.Size }, { "sha1", info.Sha1 }, { "sha256", info.Sha256 },
                    }},
                }},
            });
            json["libraries"] = libraries.ToArray();
            json[VersionBranding.Minecraft] = info.Mc;
            if (standalone)
            {
                json["mainClass"] = LaunchWrapper;
                json[VersionBranding.Loader] = "liteloader";
                json[VersionBranding.LoaderVersion] = info.Version;
            }
            if (modernArguments)
            {
                var args = Json.Obj(Json.Pick(json, "arguments")) ?? new Dictionary<string, object>();
                args["game"] = Json.Arr(Json.Pick(args, "game")).Concat(new object[] { "--tweakClass", TweakClass }).ToArray();
                json["arguments"] = args;
            }
            else
            {
                string previous = Json.Str(Json.Pick(json, "minecraftArguments"), "");
                json["minecraftArguments"] = (previous + " --tweakClass " + TweakClass).Trim();
            }
        }

        private static string LibraryKey(string coordinate)
        {
            var name = Geode.Core.MavenName.Parse(coordinate);
            return name.Group + ":" + name.Artifact;
        }

        // Managed JARs have no general-purpose download URL in version.json.
        // Only use immutable catalog entries, never a profile-supplied URL or checksum.
        internal static Info PinnedInProfile(Dictionary<string, object> data, bool strict)
        {
            if (data == null) return null;
            var libraries = Json.Arr(Json.Pick(data, "libraries")).Where(IsLiteLoaderLibrary).ToArray();
            if (libraries.Length == 0
                && !string.Equals(Json.Str(VersionBranding.Read(data, VersionBranding.Loader)), "liteloader", StringComparison.OrdinalIgnoreCase)
                && !HasTweaker(Json.Pick(data, "minecraftArguments")) && !HasTweaker(Json.Pick(data, "arguments", "game"))) return null;
            var info = Latest(Json.Str(VersionBranding.Read(data, VersionBranding.Minecraft)));
            if (info.Found && libraries.Length == 1)
            {
                var lib = libraries[0];
                var artifact = Json.Obj(Json.Pick(lib, "downloads", "artifact"));
                if (artifact != null && Json.Str(Json.Pick(lib, "name")) == info.Coordinate
                    && Json.Str(Json.Pick(artifact, "path")) == info.Relative && Json.Str(Json.Pick(artifact, "url"), "missing") == ""
                    && Json.Long(Json.Pick(artifact, "size")) == info.Size && Json.Str(Json.Pick(artifact, "sha1")) == info.Sha1
                    && Json.Str(Json.Pick(artifact, "sha256")) == info.Sha256
                    && Json.Pick(lib, "rules") == null && Json.Pick(lib, "natives") == null
                    && Json.Pick(lib, "downloads", "classifiers") == null)
                    return info;
            }
            if (strict || libraries.Any(lib => Json.Pick(lib, "downloads", "artifact", "sha256") != null))
                throw new InvalidOperationException(Unpinned);
            return null;
        }

        internal static bool IsVerified(string path, Info info)
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Length != info.Size) return false;
            using (var sha = SHA256.Create())
            using (var stream = file.OpenRead())
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").Equals(info.Sha256, StringComparison.OrdinalIgnoreCase);
        }

        internal static async Task EnsureAsync(Info info, string libraryRoot, CancellationToken token)
        {
            if (info == null) return;
            token.ThrowIfCancellationRequested();
            string destination = LaunchLibrary.ResolvePath(libraryRoot, info.Relative);
            if (IsVerified(destination, info)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(destination));
            string temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var urls = new[] { "https://bmclapi2.bangbang93.com", "https://bmclapi.bangbang93.com" }
                    .Select(host => host + MirrorPath + info.Route);
                await Net.DownloadAsync(urls, temp, info.Size, info.Sha1, null, token).ConfigureAwait(false);
                if (!IsVerified(temp, info)) throw new IOException("LiteLoader 下载的 SHA-256 与清单不一致：" + info.Build);
                token.ThrowIfCancellationRequested();
                if (IsVerified(destination, info)) return;
                if (File.Exists(destination)) File.Replace(temp, destination, null);
                else File.Move(temp, destination);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        private static bool IsLiteLoaderLibrary(object library)
            => Json.Str(Json.Pick(library, "name"), "").StartsWith(Group, StringComparison.OrdinalIgnoreCase)
                || IsLegacyOrigin(Json.Str(Json.Pick(library, "url")))
                || IsLegacyOrigin(Json.Str(Json.Pick(library, "downloads", "artifact", "url")));

        private static bool IsLegacyOrigin(string value)
            => Uri.TryCreate(value, UriKind.Absolute, out var uri)
                && string.Equals(uri.Host, "dl.liteloader.com", StringComparison.OrdinalIgnoreCase);

        private static bool HasTweaker(object value)
        {
            if (value is string text)
                return text.IndexOf("com.mumfrey.liteloader.launch.", StringComparison.OrdinalIgnoreCase) >= 0;
            if (value is Dictionary<string, object> conditional)
                return HasTweaker(Json.Pick(conditional, "value"));
            return value is IEnumerable<object> list && list.Any(HasTweaker);
        }

        public static Dictionary<string, object> ToJson(Info info, string mc)
            => new Dictionary<string, object> {
                { "mc", mc }, { "supported", SupportedVersions() },
                { "found", info.Found }, { "version", info.Version }, { "build", info.Build },
                { "error", info.Found ? "" : "此 Minecraft 版本没有已校验的 LiteLoader 构建。" },
            };
    }
}
