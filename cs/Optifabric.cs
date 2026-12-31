using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Pel
{
    internal sealed class OptifabricCandidate
    {
        public string Mc = "";
        public string Version = "";
        public string FileName = "";
        public string Url = "";
        public long Size;
        public string OptifineVersion = "";
        public string OptifineFileName = "";
        public string FabricLoader = "";
        public string Status = "metadata";
        public string Reason = "";
        public bool LaunchVerified;
    }

    internal sealed class OptifabricResolution
    {
        public string Status = "unknown"; // verified | metadata | incompatible | unknown | missing-*
        public string Reason = "";
        public string Source = "CurseForge file metadata (CFWidget) + BMCLAPI OptiFine builds + Fabric Meta";
        public OptifabricCandidate Selected;
        public List<OptifabricCandidate> Candidates = new List<OptifabricCandidate>();

        public Dictionary<string, object> ToJson()
        {
            var candidates = new List<object>();
            foreach (var c in Candidates) candidates.Add(Optifabric.CandidateJson(c));
            return new Dictionary<string, object>
            {
                { "status", Status },
                { "reason", Reason },
                { "source", Source },
                { "candidate", Selected == null ? null : (object)Optifabric.CandidateJson(Selected) },
                { "candidates", candidates },
                { "fabricApiRequired", false },
                { "fabricApiNote", "Fabric API 不是 OptiFabric 的必需依赖；只有用户选择或某个模组声明依赖时才安装。" },
            };
        }
    }

    /// <summary>
    /// OptiFabric 版本列表来自 CurseForge 文件元数据（CFWidget），OptiFine 来自 BMCLAPI，
    /// Fabric Loader 来自 Fabric Meta。这里不维护 Minecraft 版本白名单。
    /// </summary>
    internal static class Optifabric
    {
        private const string SourceUrl = "https://api.cfwidget.com/minecraft/mc-mods/optifabric";
        private const string CacheKey = "optifabric/files.json";
        private const string MinFabricLoader = "0.8.0";
        private static readonly object Sync = new object();
        private static List<OptifabricSourceFile> _files;
        private static DateTime _filesAt;

        private sealed class OptifabricSourceFile
        {
            public long Id;
            public string Name = "";
            public string Version = "";
            public long Size;
            public string UploadedAt = "";
            public bool HasFabric;
            public List<string> Mc = new List<string>();
        }

        public static async Task<OptifabricResolution> ResolveAsync(string mc, string loaderVersion,
            string optifineVersion, string optifabricVersion, string fabricApiVersion)
        {
            var result = new OptifabricResolution();
            if (string.IsNullOrEmpty(mc))
            {
                result.Status = "unknown";
                result.Reason = "没有选择 Minecraft 版本";
                return result;
            }

            string optifineError;
            var optifines = Geode.Core.OptifineInstaller.FetchBuilds(mc, null, out optifineError);
            if (optifines == null || optifines.Count == 0)
            {
                result.Status = string.IsNullOrEmpty(optifineError) ? "missing-optifine" : "unknown";
                result.Reason = string.IsNullOrEmpty(optifineError)
                    ? "暂时没有适用于 Minecraft " + mc + " 的 OptiFine 版本。"
                    : optifineError;
                return result;
            }

            var selectedOptifine = PickOptifine(optifines, optifineVersion);
            if (selectedOptifine == null)
            {
                result.Status = "missing-optifine";
                result.Reason = "没有找到 OptiFine " + optifineVersion + "（Minecraft " + mc + "）。";
                return result;
            }

            string loaderError = "";
            var loaders = await FabricMeta.LoadersAsync(mc, e => loaderError = e).ConfigureAwait(false);
            if (loaders == null || loaders.Count == 0)
            {
                result.Status = string.IsNullOrEmpty(loaderError) ? "missing-loader" : "unknown";
                result.Reason = string.IsNullOrEmpty(loaderError)
                    ? "暂时没有适用于 Minecraft " + mc + " 的 Fabric Loader 版本。"
                    : "无法获取 Fabric Loader 版本列表：" + loaderError;
                return result;
            }

            var selectedLoader = PickLoader(loaders, loaderVersion);
            if (selectedLoader == null)
            {
                result.Status = "unknown";
                result.Reason = "没有找到 Fabric Loader " + loaderVersion + "（Minecraft " + mc + "）。";
                return result;
            }
            var loader = Json.Str(selectedLoader["version"]);
            if (!string.IsNullOrEmpty(MinFabricLoader)
                && Geode.Core.U.CompareVersion(loader, MinFabricLoader) < 0)
            {
                result.Status = "incompatible";
                result.Reason = "当前的 Fabric Loader " + loader + " 太旧。请改选 "
                    + MinFabricLoader + " 或更高版本，再安装 OptiFabric。";
                return result;
            }

            List<OptifabricSourceFile> files;
            try
            {
                files = await GetFilesAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                result.Status = "unknown";
                result.Reason = "无法从 CurseForge 获取 OptiFabric 版本列表：" + ex.Message;
                return result;
            }
            if (files == null || files.Count == 0)
            {
                result.Status = "unknown";
                result.Reason = "CurseForge 没有返回 OptiFabric 版本列表。请稍后再试。";
                return result;
            }

            var matches = files
                .Where(f => f.HasFabric && f.Mc.Contains(mc, StringComparer.OrdinalIgnoreCase)
                    && !string.IsNullOrEmpty(f.Version))
                .OrderByDescending(f => f.Id)
                .ToList();
            if (matches.Count == 0)
            {
                result.Status = "missing-optifabric";
                result.Reason = "CurseForge 上没有标明支持 Minecraft " + mc + " 的 OptiFabric 版本。";
                return result;
            }

            if (!string.IsNullOrEmpty(optifabricVersion))
            {
                matches = matches.Where(f => string.Equals(f.Version, optifabricVersion,
                    StringComparison.OrdinalIgnoreCase)).ToList();
                if (matches.Count == 0)
                {
                    result.Status = "unknown";
                    result.Reason = "没有找到 OptiFabric " + optifabricVersion
                        + "（Minecraft " + mc + "）。";
                    return result;
                }
            }

            foreach (var file in matches)
            {
                var candidate = new OptifabricCandidate
                {
                    Mc = mc,
                    Version = file.Version,
                    FileName = file.Name,
                    Url = BuildCdnUrl(file.Id, file.Name),
                    Size = file.Size,
                    OptifineVersion = selectedOptifine.CleanDisplay,
                    OptifineFileName = selectedOptifine.FileName,
                    FabricLoader = loader,
                    LaunchVerified = IsKnownLaunchVerified(mc, loader,
                        selectedOptifine.CleanDisplay, file.Version),
                };
                candidate.Status = candidate.LaunchVerified ? "verified" : "metadata";
                candidate.Reason = candidate.LaunchVerified
                    ? "这组版本通过了启动测试。"
                    : "PEL 没有这组版本的启动测试记录。想先确保能玩，可以不勾选 OptiFine。";
                result.Candidates.Add(candidate);
            }

            if (!string.IsNullOrEmpty(optifabricVersion))
            {
                result.Selected = result.Candidates.FirstOrDefault(c =>
                    string.Equals(c.Version, optifabricVersion, StringComparison.OrdinalIgnoreCase));
            }
            if (result.Selected == null) result.Selected = result.Candidates.FirstOrDefault();

            if (result.Selected == null)
            {
                result.Status = "unknown";
                result.Reason = "找到了 OptiFabric，但没有能和当前版本搭配使用的文件。";
                return result;
            }

            result.Status = result.Selected.Status;
            result.Reason = result.Selected.Reason;
            return result;
        }

        private static async Task<List<OptifabricSourceFile>> GetFilesAsync()
        {
            lock (Sync)
            {
                if (_files != null && (DateTime.UtcNow - _filesAt).TotalHours < 1)
                    return _files;
            }

            var data = Json.Obj(await Net.GetJsonAsync(SourceUrl, CacheKey, 1).ConfigureAwait(false));
            var files = new List<OptifabricSourceFile>();
            foreach (var raw in Json.Arr(data != null && data.ContainsKey("files") ? data["files"] : null))
            {
                var o = Json.Obj(raw);
                if (o == null) continue;
                var name = Json.Str(o.ContainsKey("name") ? o["name"] : null);
                if (string.IsNullOrEmpty(name)) continue;
                var version = ParseOptifabricVersion(name);
                if (string.IsNullOrEmpty(version)) continue;

                var item = new OptifabricSourceFile
                {
                    Id = Json.Long(o.ContainsKey("id") ? o["id"] : null),
                    Name = name,
                    Version = version,
                    Size = Json.Long(o.ContainsKey("filesize") ? o["filesize"] : null),
                    UploadedAt = Json.Str(o.ContainsKey("uploaded_at") ? o["uploaded_at"] : null),
                };
                foreach (var v in Json.Arr(o.ContainsKey("versions") ? o["versions"] : null))
                {
                    var s = Json.Str(v);
                    if (string.IsNullOrEmpty(s)) continue;
                    if (string.Equals(s, "Fabric", StringComparison.OrdinalIgnoreCase))
                        item.HasFabric = true;
                    else if (!string.Equals(s, "Client", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(s, "Server", StringComparison.OrdinalIgnoreCase))
                        item.Mc.Add(s);
                }
                if (item.Id > 0 && item.Size > 0 && item.HasFabric) files.Add(item);
            }

            lock (Sync)
            {
                _files = files;
                _filesAt = DateTime.UtcNow;
            }
            return files;
        }

        private static Geode.Core.OptifineBuild PickOptifine(List<Geode.Core.OptifineBuild> builds, string wanted)
        {
            if (!string.IsNullOrEmpty(wanted))
            {
                var exact = builds.FirstOrDefault(b => string.Equals(b.Display, wanted,
                    StringComparison.OrdinalIgnoreCase)
                    || string.Equals(b.CleanDisplay, wanted, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(b.Type + "_" + b.Patch, wanted, StringComparison.OrdinalIgnoreCase));
                if (exact != null) return exact;
            }
            return builds.FirstOrDefault(b => !b.Preview) ?? builds[0];
        }

        private static Dictionary<string, object> PickLoader(List<Dictionary<string, object>> loaders,
            string wanted)
        {
            if (!string.IsNullOrEmpty(wanted))
            {
                var exact = loaders.FirstOrDefault(l => string.Equals(Json.Str(l["version"]), wanted,
                    StringComparison.OrdinalIgnoreCase));
                if (exact != null) return exact;
            }
            return loaders.FirstOrDefault(l => Json.Bool(l["stable"])) ?? loaders[0];
        }

        private static bool IsKnownLaunchVerified(string mc, string loader, string optifine, string optifabric)
        {
            // 这是测试证据记录，不是版本白名单；候选仍然由上游元数据动态产生。
            return string.Equals(mc, "1.16.5", StringComparison.OrdinalIgnoreCase)
                && string.Equals(loader, "0.15.11", StringComparison.OrdinalIgnoreCase)
                && string.Equals(optifine, "HD_U_G8", StringComparison.OrdinalIgnoreCase)
                && string.Equals(optifabric, "1.13.16", StringComparison.OrdinalIgnoreCase);
        }

        private static string ParseOptifabricVersion(string fileName)
        {
            var name = Path.GetFileNameWithoutExtension(fileName);
            const string prefix = "optifabric-";
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return "";
            return name.Substring(prefix.Length);
        }

        private static string BuildCdnUrl(long id, string fileName)
        {
            // 交给 CurseForgeDirect 统一拼接：第二段是 id % 1000 的十进制写法，不能补零，
            // 补零会让 CDN 对余数小于 100 的文件回 403。
            return CurseForgeDirect.Url(id.ToString(System.Globalization.CultureInfo.InvariantCulture), fileName);
        }

        internal static Dictionary<string, object> CandidateJson(OptifabricCandidate c)
        {
            return new Dictionary<string, object>
            {
                { "mc", c.Mc },
                { "version", c.Version },
                { "fileName", c.FileName },
                { "url", c.Url },
                { "size", c.Size },
                { "optifineVersion", c.OptifineVersion },
                { "optifineFileName", c.OptifineFileName },
                { "fabricLoader", c.FabricLoader },
                { "status", c.Status },
                { "reason", c.Reason },
                { "launchVerified", c.LaunchVerified },
                { "verified", c.LaunchVerified },
                { "metadataCompatible", true },
            };
        }

        /// <summary>下载后读取 OptiFabric jar 的真实 fabric.mod.json，避免只凭文件名判定。</summary>
        public static bool ValidatePackage(string path, OptifabricCandidate candidate, out string error)
        {
            error = "";
            try
            {
                using (var archive = ZipFile.OpenRead(path))
                {
                    var entry = archive.GetEntry("fabric.mod.json");
                    if (entry == null)
                    {
                        error = "OptiFabric 文件不完整，缺少 fabric.mod.json。请重新下载。";
                        return false;
                    }
                    string text;
                    using (var reader = new StreamReader(entry.Open(), Encoding.UTF8))
                        text = reader.ReadToEnd();
                    var data = Json.Obj(Json.Parse(text));
                    if (data == null) { error = "读不出 OptiFabric 的版本信息（fabric.mod.json）。请重新下载。"; return false; }
                    if (!string.Equals(Json.Str(data.ContainsKey("id") ? data["id"] : null),
                        "optifabric", StringComparison.OrdinalIgnoreCase))
                    {
                        error = "下载的文件不是所选的 OptiFabric 模组。请重新下载。";
                        return false;
                    }
                    if (!string.Equals(Json.Str(data.ContainsKey("version") ? data["version"] : null),
                        candidate.Version, StringComparison.OrdinalIgnoreCase))
                    {
                        error = "下载的 OptiFabric 和你选择的版本不一致。请重新下载。";
                        return false;
                    }
                    var depends = Json.Obj(data.ContainsKey("depends") ? data["depends"] : null);
                    if (depends == null || !DependsMinecraft(depends, candidate.Mc))
                    {
                        error = "此 OptiFabric 文件没有标明支持 Minecraft " + candidate.Mc + "。请换个版本。";
                        return false;
                    }
                    var loaderRule = Json.Str(depends.ContainsKey("fabricloader")
                        ? depends["fabricloader"] : null);
                    if (!FabricLoaderMatches(loaderRule, candidate.FabricLoader))
                    {
                        error = "OptiFabric jar 要求 Fabric Loader " + (loaderRule ?? "未知")
                            + "，当前为 " + candidate.FabricLoader;
                        return false;
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                error = "无法读取 OptiFabric 文件中的模组信息：" + ex.Message;
                return false;
            }
        }

        private static bool DependsMinecraft(Dictionary<string, object> depends, string mc)
        {
            object raw = depends.ContainsKey("minecraft") ? depends["minecraft"] : null;
            var text = raw as string;
            if (!string.IsNullOrEmpty(text)) return string.Equals(text, mc, StringComparison.OrdinalIgnoreCase);
            foreach (var v in Json.Arr(raw))
                if (string.Equals(Json.Str(v), mc, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static bool FabricLoaderMatches(string rule, string loader)
        {
            if (string.IsNullOrEmpty(rule)) return true;
            var value = rule.Trim();
            if (value.StartsWith(">=", StringComparison.Ordinal))
                return Geode.Core.U.CompareVersion(loader, value.Substring(2).Trim()) >= 0;
            if (value.StartsWith(">", StringComparison.Ordinal))
                return Geode.Core.U.CompareVersion(loader, value.Substring(1).Trim()) > 0;
            if (value.StartsWith("<=", StringComparison.Ordinal))
                return Geode.Core.U.CompareVersion(loader, value.Substring(2).Trim()) <= 0;
            if (value.StartsWith("<", StringComparison.Ordinal))
                return Geode.Core.U.CompareVersion(loader, value.Substring(1).Trim()) < 0;
            return true;
        }
    }
}
