using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Geode.Core;
using CoreModrinth = Geode.Core.Modrinth;

namespace Pel
{
    // Cross-catalog resource cart: release/beta files with a confirmed opt-in for legacy Forge candidates.
    internal static class ModCart
    {
        private static readonly string[] Loaders = { "vanilla", "fabric", "forge", "neoforge" };
        private const int MaxProjects = 150;
        // Explicit supported runtime integration, not a guessed replacement for OptiFine/Oculus.
        private const string SodiumProjectId = "AANobbMI";
        private const string IrisProjectId = "YL57xq9U";
        private const string FabricApiProjectId = "P7dR8mSH";
        private const string CurseForgeFabricApiKey = "cf-306612";
        private static bool IsFabricApiProject(string id)
        {
            return string.Equals(id, FabricApiProjectId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(id, CurseForgeFabricApiKey, StringComparison.OrdinalIgnoreCase)
                || string.Equals(id, "306612", StringComparison.OrdinalIgnoreCase);
        }
        private static readonly string[] ResourceTypes = { "mod", "shader", "resourcepack" };
        private static readonly SemaphoreSlim AnalysisGate = new SemaphoreSlim(1, 1);
        private static readonly object Gate = new object();
        private sealed class AnalysisJob
        {
            internal readonly CancellationTokenSource Stop = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            internal volatile string Phase = "正在准备检查";
            internal volatile bool UserCancelled;
            internal readonly DateTime Started = DateTime.UtcNow;
        }
        private static readonly object JobsGate = new object();
        private static readonly Dictionary<string, AnalysisJob> Jobs = new Dictionary<string, AnalysisJob>();
        // Some shared metadata APIs have no cancellation overload. Stop waiting for
        // their read-only work when this analysis is cancelled.
        private static T WaitMetadata<T>(Task<T> task, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var cancelled = new TaskCompletionSource<bool>();
            using (ct.Register(() => cancelled.TrySetResult(true)))
            {
                Task.WhenAny(task, cancelled.Task).GetAwaiter().GetResult();
                ct.ThrowIfCancellationRequested();
                return task.GetAwaiter().GetResult();
            }
        }
        internal static Task<object> StartAnalysis(Dictionary<string, object> body)
        {
            string id = S(body, "analysisId");
            if (!Guid.TryParseExact(id, "D", out _)) throw new InvalidOperationException("检查标识无效，请重试");
            var job = new AnalysisJob();
            lock (JobsGate)
            {
                if (Jobs.Count != 0) { job.Stop.Dispose(); throw new InvalidOperationException("已有兼容性检查正在结束，请稍后重试"); }
                Jobs.Add(id, job);
            }
            return Task.Run(() => {
                try { return Analyze(body, job); }
                catch (OperationCanceledException) {
                    throw new InvalidOperationException(job.Stop.IsCancellationRequested
                        ? (job.UserCancelled ? "已取消兼容性检查" : "兼容性检查超时，请指定游戏版本或检查网络后重试")
                        : "兼容性检查未完成，请重试");
                }
                finally { lock (JobsGate) { Jobs.Remove(id); job.Stop.Dispose(); } }
            });
        }
        internal static object AnalysisStatus(Dictionary<string, object> body, bool cancel)
        {
            lock (JobsGate)
            {
                if (!Jobs.TryGetValue(S(body, "analysisId") ?? "", out var job)) return new { active = false };
                if (cancel) { job.UserCancelled = true; job.Phase = "正在取消检查"; job.Stop.Cancel(); }
                return new { active = true, phase = job.Phase, seconds = (int)(DateTime.UtcNow - job.Started).TotalSeconds };
            }
        }
        private sealed class Scheme
        {
            public string Id = Guid.NewGuid().ToString("N"), Mc, Loader, LoaderVersion;
            public string OptifineVersion, OptifineForgeVersion, LiteLoaderVersion;
            public bool RequiresOptifine, OptifinePreview;
            public ConfigurationTarget Target;
            public Action<Dictionary<string, object>, string> VerifyStaged;
            public List<Dictionary<string, object>> Files;
        }
        private sealed class Analysis
        {
            public string Token = Guid.NewGuid().ToString("N");
            public DateTime Created = DateTime.UtcNow;
            public List<Scheme> Schemes = new List<Scheme>();
            public bool Expired => (DateTime.UtcNow - Created).TotalMinutes >
                (Schemes.Any(s => s.Files.Any(IsManualFile)) ? 90 : 20);
        }
        private static readonly Dictionary<string, Analysis> Analyses = new Dictionary<string, Analysis>();
        private static bool Identifier(string value)
        { return !string.IsNullOrEmpty(value) && value.Length <= 100 && value.All(c => char.IsLetterOrDigit(c) || c == '_' || c == '-'); }
        private static string S(Dictionary<string, object> d, string key) { return Json.Str(Json.Pick(d, key)); }
        private static bool Has(Dictionary<string, object> d, string key, string value)
        { return Json.Arr(Json.Pick(d, key)).Any(v => Json.Str(v) == value); }
        private static string Kind(Dictionary<string, object> version)
        { var kind = S(version, "pelProjectType"); return string.IsNullOrEmpty(kind) ? "mod" : kind; }
        private static string TargetFolder(string kind)
        {
            if (kind == "mod") return "mods";
            if (kind == "shader") return "shaderpacks";
            if (kind == "resourcepack") return "resourcepacks";
            throw new IOException("购物车中包含不支持的资源类型");
        }

        internal sealed class Catalog
        {
            private readonly CancellationToken ct;
            private readonly string mc, loader;
            private readonly Dictionary<string, string> displayTitles;
            private readonly Dictionary<string, Dictionary<string, object>> projects = new Dictionary<string, Dictionary<string, object>>();
            private readonly Dictionary<string, List<Dictionary<string, object>>> versions = new Dictionary<string, List<Dictionary<string, object>>>();
            private readonly Dictionary<string, Dictionary<string, object>> byId = new Dictionary<string, Dictionary<string, object>>();
            private readonly Dictionary<string, Exception> prefetchErrors = new Dictionary<string, Exception>();
            private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Tuple<DateTime, string>> HttpCache =
                new System.Collections.Concurrent.ConcurrentDictionary<string, Tuple<DateTime, string>>();
            internal Catalog(CancellationToken ct, Dictionary<string, string> displayTitles, string mc = "", string loader = "")
            {
                this.ct = ct;
                this.mc = mc; this.loader = loader;
                this.displayTitles = displayTitles ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
            // Fetch independent root projects concurrently. Each worker owns its
            // catalog; merge only after workers finish (the solver remains single-threaded).
            internal void Prefetch(IEnumerable<string> ids, Action<int, int> progress)
            {
                var roots = ids.Distinct().ToArray();
                var results = new Catalog[roots.Length];
                var errors = new Exception[roots.Length];
                int finished = 0;
                progress(0, roots.Length);
                Parallel.For(0, roots.Length, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, i =>
                {
                    try
                    {
                        var local = new Catalog(ct, displayTitles, mc, loader);
                        local.Versions(roots[i]);
                        results[i] = local;
                    }
                    catch (Exception ex) { ct.ThrowIfCancellationRequested(); errors[i] = ex; }
                    // Serialize only the counter and notification, never the network reads.
                    lock (results) progress(++finished, roots.Length);
                });
                ct.ThrowIfCancellationRequested();
                for (int i = 0; i < roots.Length; i++)
                {
                    if (errors[i] != null) { prefetchErrors[roots[i]] = errors[i]; continue; }
                    var local = results[i];
                    if (local == null) continue;
                    foreach (var p in local.projects) projects[p.Key] = p.Value;
                    foreach (var p in local.versions) versions[p.Key] = p.Value;
                    foreach (var p in local.byId)
                    {
                        if (byId.TryGetValue(p.Key, out var old) && S(old, "project_id") != S(p.Value, "project_id"))
                            throw new IOException("不同资源返回了重复的版本标识：" + p.Key);
                        byId[p.Key] = p.Value;
                    }
                }
            }
            // Validate the expected endpoint shape and identity before accepting a
            // host, including on cache hits. An HTTP 200 error object isn't "[]".
            private T Get<T>(string relative, Func<object, T> read)
            {
                Exception last = null;
                var failures = new List<string>();
                int mode = Store.SourceMode();
                // Auto tries the official API first. A slow mirror must not add
                // a full metadata timeout to every project and version request.
                var hosts = mode == 1 ? new[] { "https://api.modrinth.com/v2" }
                    : mode == 2 ? new[] { "https://mod.mcimirror.top/modrinth/v2" }
                    : new[] { "https://api.modrinth.com/v2", "https://mod.mcimirror.top/modrinth/v2" };
                foreach (string host in hosts)
                {
                    ct.ThrowIfCancellationRequested();
                    string key = host + relative;
                    if (HttpCache.TryGetValue(key, out var cached) && (DateTime.UtcNow - cached.Item1).TotalMinutes < 2)
                    {
                        try
                        {
                            var hit = read(Json.Parse(cached.Item2));
                            ct.ThrowIfCancellationRequested();
                            return hit;
                        }
                        catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is InvalidOperationException || ex is FormatException)
                        {
                            ct.ThrowIfCancellationRequested();
                            // Re-fetch this host. Don't evict a newer response saved by a parallel worker.
                            ((ICollection<KeyValuePair<string, Tuple<DateTime, string>>>)HttpCache)
                                .Remove(new KeyValuePair<string, Tuple<DateTime, string>>(key, cached));
                        }
                    }
                    try
                    {
                        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
                        using (var request = new HttpRequestMessage(HttpMethod.Get, key))
                        {
                            timeout.CancelAfter(mode == 0 && host.Contains("mcimirror")
                                ? 3000 : string.IsNullOrEmpty(mc) && relative.EndsWith("/version", StringComparison.Ordinal)
                                    ? 20000 : Downloader.MetaTimeoutMs);
                            using (var response = Downloader.MetadataClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).GetAwaiter().GetResult())
                            using (timeout.Token.Register(response.Dispose))
                            {
                                if (!response.IsSuccessStatusCode) throw new IOException("Modrinth HTTP " + (int)response.StatusCode);
                                // Enforce the cap while reading, including chunked/decompressed responses.
                                response.Content.LoadIntoBufferAsync(32 * 1024 * 1024).GetAwaiter().GetResult();
                                timeout.Token.ThrowIfCancellationRequested();
                                var text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                                var parsed = read(Json.Parse(text));
                                timeout.Token.ThrowIfCancellationRequested();
                                if (text.Length <= 1024 * 1024)
                                {
                                    if (HttpCache.Count >= 64)
                                        foreach (var old in HttpCache.OrderBy(entry => entry.Value.Item1).Take(8))
                                            HttpCache.TryRemove(old.Key, out _);
                                    HttpCache[key] = Tuple.Create(DateTime.UtcNow, text);
                                }
                                return parsed;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        ct.ThrowIfCancellationRequested();
                        last = ex;
                        failures.Add(new Uri(host).Host + ": " + ex.GetBaseException().Message);
                    }
                }
                throw new IOException("无法读取模组元数据 " + relative + "：" + string.Join("；", failures), last);
            }
            private Dictionary<string, object> ModrinthProject(string key, bool bySlug = false)
            {
                return Get("/project/" + Uri.EscapeDataString(key), value =>
                {
                    var project = Json.Obj(value);
                    string id = S(project, "id");
                    if (!Identifier(id) || IsCurseForgeKey(id) || (bySlug ? S(project, "slug") : id) != key
                        || !ResourceTypes.Contains(S(project, "project_type")))
                        throw new IOException("无法确认项目是普通模组、光影或资源包：" + key);
                    return project;
                });
            }
            internal string ModIdBySlug(string slug)
            {
                if (!Identifier(slug)) return null;
                var project = ModrinthProject(slug, bySlug: true);
                var id = S(project, "id");
                if (S(project, "project_type") != "mod" || S(project, "client_side") == "unsupported") return null;
                projects[id] = project;
                return id;
            }
            internal Dictionary<string, object> Project(string id)
            {
                ct.ThrowIfCancellationRequested();
                if (prefetchErrors.TryGetValue(id, out var error)) throw new IOException("无法读取资源 " + id + "：" + error.Message, error);
                Dictionary<string, object> project;
                if (projects.TryGetValue(id, out project)) return project;
                if (!Identifier(id)) throw new IOException("资源项目标识无效");
                if (projects.Count >= MaxProjects) throw new IOException("资源和必需前置合计超过 150 个，请分批检查");
                if (IsCurseForgeKey(id))
                {
                    string numericId = id.Substring(3);
                    Dictionary<string, object> raw = CurseForgeSearch.Project(numericId, ct);
                    project = new Dictionary<string, object> {
                        { "id", id }, { "project_type", "mod" }, { "title", S(raw, "name") },
                        { "client_side", "required" }, { "pelSource", "CurseForge" },
                        { "cfProject", raw },
                    };
                }
                else
                {
                    project = ModrinthProject(id);
                    if (S(project, "client_side") == "unsupported") throw new IOException("第一版暂不自动安装纯服务器模组：" + S(project, "title"));
                }
                projects[id] = project;
                return project;
            }
            internal string Title(string id)
            {
                string display;
                if (displayTitles.TryGetValue(id, out display) && !string.IsNullOrWhiteSpace(display)
                    && !string.Equals(display, id, StringComparison.OrdinalIgnoreCase)) return display;
                Dictionary<string, object> project = Project(id);
                string title = S(project, "title");
                string chinese = ModNames.ChineseName(title, S(project, "slug"));
                return string.IsNullOrWhiteSpace(chinese) ? title : chinese;
            }
            internal List<Dictionary<string, object>> Versions(string id)
            {
                var project = Project(id);
                List<Dictionary<string, object>> list;
                if (versions.TryGetValue(id, out list)) return list;
                if (IsCurseForgeKey(id))
                {
                    bool restricted = CurseForgeManual.Restricted(Json.Obj(Json.Pick(project, "cfProject")));
                    list = CurseForgeSearch.Versions(id.Substring(3), mc, loader, ct).Select(v => CurseForgeVersionRow(id, v, restricted)).Where(v => v != null).ToList();
                }
                else
                    list = Get(ModrinthVersionsPath(id, mc), value =>
                    {
                        if (!(value is System.Collections.IList rows))
                            throw new IOException("Modrinth 未返回有效的版本列表：" + id);
                        var result = new List<Dictionary<string, object>>(rows.Count);
                        foreach (var raw in rows)
                        {
                            ct.ThrowIfCancellationRequested();
                            var version = Json.Obj(raw);
                            if (S(version, "project_id") != id || !Identifier(S(version, "id")))
                                throw new IOException("Modrinth 版本列表包含无效或不属于该项目的版本：" + id);
                            result.Add(version);
                        }
                        return result;
                    });
                if (list.Count > 3000) throw new IOException("版本数量超过第一版分析上限：" + Title(id));
                foreach (var version in list)
                {
                    ct.ThrowIfCancellationRequested();
                    string versionId = S(version, "id");
                    if (!Identifier(versionId) || (byId.TryGetValue(versionId, out var old) && S(old, "project_id") != id))
                        throw new IOException("资源版本标识无效或与其他项目重复：" + Title(id));
                    version["pelProjectType"] = S(project, "project_type");
                    byId[versionId] = version;
                }
                versions[id] = list;
                return list;
            }
            internal static string ModrinthVersionsPath(string id, string mc)
            {
                string path = "/project/" + Uri.EscapeDataString(id) + "/version";
                if (string.IsNullOrEmpty(mc)) return path;
                // Keep the loader check local so metadata with incomplete loader tags is not ruled out by the server.
                return path + "?game_versions=" + Uri.EscapeDataString(Json.Stringify(new[] { mc }));
            }

            internal static string CurseForgeFallbackFailureMessage(string title, string mc, Exception error, bool curseForgeChecked)
            {
                bool timedOut = false;
                for (Exception current = error; current != null; current = current.InnerException)
                    if (current is OperationCanceledException || current is TimeoutException) { timedOut = true; break; }
                return (string.IsNullOrWhiteSpace(title) ? "该模组" : title.Trim())
                    + (curseForgeChecked
                        ? " 在 CurseForge 上没有找到适配 Minecraft " + (string.IsNullOrWhiteSpace(mc) ? "所选版本" : mc.Trim()) + " 的文件；"
                        : " 无法读取 CurseForge 版本列表；")
                    + "Modrinth 备用源的版本列表" + (timedOut ? "查询超时或被取消" : "暂时无法读取")
                    + "，因此暂时无法确认是否有其他可用版本。请稍后重试，或移除该资源。";
            }

            internal static Dictionary<string, object> CurseForgeVersionRow(string id, ModrinthVersion v, bool restricted)
            {
                ModrinthFile file = v.PrimaryFile();
                if (file == null) return null;
                // 作者关闭第三方分发时元数据不返回 downloadUrl，但 CDN 直链可由文件 ID
                // 与文件名确定，因此仍然给出可下载地址；下面的 sha1 / size 保证校验。
                string fileUrl = file.Url;
                if (string.IsNullOrWhiteSpace(fileUrl) && restricted) fileUrl = CurseForgeDirect.Url(v.Id, file.Filename);
                var fileData = new Dictionary<string, object> {
                    { "filename", file.Filename }, { "url", fileUrl }, { "size", file.Size }, { "primary", true },
                    { "source", "CurseForge" }, { "hashes", new Dictionary<string, object> { { "sha1", file.Sha1 } } },
                };
                return new Dictionary<string, object> {
                    { "id", "cfv-" + v.Id }, { "project_id", id }, { "version_number", v.VersionNumber },
                    { "version_type", v.VersionType }, { "date_published", v.DatePublished },
                    { "game_versions", v.GameVersions.ToArray() }, { "loaders", v.Loaders.ToArray() },
                    { "files", new object[] { fileData } }, { "dependencies", v.Dependencies.Select(d => new Dictionary<string, object> {
                        { "project_id", string.IsNullOrEmpty(d.ProjectId) ? "" : "cf-" + d.ProjectId },
                        { "dependency_type", d.Type },
                    }).ToArray() }, { "pelProjectType", "mod" },
                };
            }
            internal static Dictionary<string, object> ModrinthModRow(ModrinthVersion v)
            {
                var f = v.PrimaryFile();
                if (f == null) return null;
                return new Dictionary<string, object> {
                    { "id", v.Id }, { "project_id", v.ProjectId }, { "version_number", v.VersionNumber },
                    { "version_type", v.VersionType }, { "date_published", v.DatePublished },
                    { "game_versions", v.GameVersions.ToArray() }, { "loaders", v.Loaders.ToArray() },
                    { "files", new object[] { new Dictionary<string, object> {
                        { "filename", f.Filename }, { "url", f.Url }, { "size", f.Size }, { "primary", true },
                        { "hashes", new Dictionary<string, object> { { "sha1", f.Sha1 } } },
                    } } },
                    { "dependencies", v.Dependencies.Select(d => new Dictionary<string, object> {
                        { "project_id", d.ProjectId }, { "version_id", d.VersionId }, { "dependency_type", d.Type },
                    }).ToArray() }, { "pelProjectType", "mod" },
                };
            }
            internal Dictionary<string, object> Version(string id)
            {
                ct.ThrowIfCancellationRequested();
                if (!Identifier(id)) throw new IOException("前置版本标识无效");
                Dictionary<string, object> version;
                if (!byId.TryGetValue(id, out version))
                {
                    version = Get("/version/" + Uri.EscapeDataString(id), value =>
                    {
                        var row = Json.Obj(value);
                        string projectId = S(row, "project_id");
                        if (S(row, "id") != id || !Identifier(projectId) || IsCurseForgeKey(projectId))
                            throw new IOException("前置版本元数据不完整：" + id);
                        return row;
                    });
                    version["pelProjectType"] = S(Project(S(version, "project_id")), "project_type");
                    byId[id] = version;
                }
                return version;
            }
        }

        private static Dictionary<string, object> MainFile(Dictionary<string, object> version, bool allowDeferredCurseForgeUrl = false)
        {
            var files = Json.Arr(Json.Pick(version, "files")).Select(Json.Obj).Where(f => f != null).ToList();
            var file = files.FirstOrDefault(f => Json.Bool(Json.Pick(f, "primary"))) ?? (files.Count == 1 ? files[0] : null);
            if (file == null) return null;
            string name = S(file, "filename");
            Uri url;
            bool isCurseForge = string.Equals(S(file, "source"), "CurseForge", StringComparison.OrdinalIgnoreCase);
            string urlValue = S(file, "url");
            bool validUrl = allowDeferredCurseForgeUrl && isCurseForge && string.IsNullOrWhiteSpace(urlValue);
            if (Uri.TryCreate(urlValue, UriKind.Absolute, out url))
            {
                if (isCurseForge)
                    validUrl = url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort && string.IsNullOrEmpty(url.UserInfo)
                        && (url.Host.EndsWith(".forgecdn.net", StringComparison.OrdinalIgnoreCase)
                            || (url.Host.Equals("mod.mcimirror.top", StringComparison.OrdinalIgnoreCase)
                                && url.AbsolutePath.StartsWith("/files/", StringComparison.Ordinal)));
                else validUrl = url.Scheme == Uri.UriSchemeHttps && url.Host.Equals("cdn.modrinth.com", StringComparison.OrdinalIgnoreCase)
                    && url.IsDefaultPort && string.IsNullOrEmpty(url.UserInfo);
            }
            if (string.IsNullOrEmpty(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name != Path.GetFileName(name)
                || !ResourceTypes.Contains(Kind(version))
                || !name.EndsWith(Kind(version) == "mod" ? ".jar" : ".zip", StringComparison.OrdinalIgnoreCase)
                || (!HasVerification(file) && !(allowDeferredCurseForgeUrl && isCurseForge)) || !validUrl) return null;
            return file;
        }
        private static bool HasVerification(Dictionary<string, object> file)
        {
            string hash = Json.Str(Json.Pick(file, "hashes", "sha1"));
            return hash != null && hash.Length == 40 && hash.All(Uri.IsHexDigit) && Json.Long(Json.Pick(file, "size")) > 0;
        }
        private static bool IsCurseForgeKey(string id)
        { return !string.IsNullOrEmpty(id) && id.StartsWith("cf-", StringComparison.OrdinalIgnoreCase); }
        private static string SourceOf(string id) { return IsCurseForgeKey(id) ? "CurseForge" : "Modrinth"; }
        private static string DisplayProjectId(string id) { return IsCurseForgeKey(id) ? id.Substring(3) : id; }
        private static bool IsManualFile(Dictionary<string, object> row) => !string.IsNullOrEmpty(S(row, "manualUrl"));
        private static bool NeedsLegacyForgeConfirmation(Dictionary<string, object> version, string mc, string loader)
        {
            Version parsed;
            return loader == "forge" && Kind(version) == "mod" && IsCurseForgeKey(S(version, "project_id"))
                // 与 CurseForgeSearch.IsLegacyForgeCandidate 同一规则：没有加载器标签，
                // 或只标了 LiteLoader（只能跑在 Forge 上）都算旧版 Forge 候选。
                && CurseForgeSearch.IsLegacyForgeLoaderSet(
                    Json.Arr(Json.Pick(version, "loaders")).Select(item => Json.Str(item, "")))
                && Version.TryParse(mc, out parsed) && parsed.Major == 1 && parsed.Minor >= 6 && parsed.Minor <= 12;
        }
        private static bool Supports(Dictionary<string, object> version, string mc, string loader, bool allowAlpha = false)
        {
            return Has(version, "game_versions", mc) && EligibleFile(version, allowAlpha) && SupportsLoader(version, mc, loader);
        }
        private static bool EligibleFile(Dictionary<string, object> version, bool allowAlpha = false)
        {
            string versionType = S(version, "version_type");
            string environment = S(version, "environment");
            return (versionType == "release" || versionType == "beta" || (allowAlpha && versionType == "alpha"))
                && environment != "dedicated_server_only" && environment != "server_only" && MainFile(version, true) != null;
        }
        private static bool SupportsLoader(Dictionary<string, object> version, string mc, string loader)
        {
            string kind = Kind(version);
            if (kind == "resourcepack") return Has(version, "loaders", "minecraft");
            if (kind == "shader") return (loader == "forge" ? Has(version, "loaders", "optifine") : (loader == "fabric" || loader == "neoforge") && Has(version, "loaders", "iris"));
            return loader != "vanilla" && (Has(version, "loaders", loader) || NeedsLegacyForgeConfirmation(version, mc, loader));
        }

        internal static bool CanAutoInstall(Dictionary<string, object> version, string mc, string loader)
        {
            return Kind(version) == "mod" && Supports(version, mc, loader)
                && !NeedsLegacyForgeConfirmation(version, mc, loader) && HasVerification(MainFile(version, true));
        }

        internal static bool HasCompatibleFiles(IEnumerable<Dictionary<string, object>> versions,
            IEnumerable<string> gameVersions, IEnumerable<string> loaders)
        {
            if (versions == null || gameVersions == null || loaders == null) return false;
            var games = new HashSet<string>(gameVersions, StringComparer.Ordinal);
            var candidates = loaders.ToArray();
            return versions.Any(version => Json.Arr(Json.Pick(version, "game_versions")).Select(v => Json.Str(v))
                .Any(game => games.Contains(game) && EligibleFile(version) && candidates.Any(loader => SupportsLoader(version, game, loader))));
        }

        internal static HashSet<string> SupportedIndex(IEnumerable<Dictionary<string, object>> files,
            HashSet<string> releases, string[] loaders, CancellationToken ct)
        {
            var index = new HashSet<string>(StringComparer.Ordinal);
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                bool validated = false;
                foreach (string game in Json.Arr(Json.Pick(file, "game_versions")).Select(v => Json.Str(v)).Where(releases.Contains))
                {
                    if (!validated && !EligibleFile(file)) break;
                    validated = true;
                    foreach (string loader in loaders)
                        if (SupportsLoader(file, game, loader)) index.Add(game + "|" + loader);
                }
            }
            return index;
        }

        internal static ModrinthDependencyResolution ResolveCurseForgeDependencies(string projectId, ModrinthVersion version, string mc, string loader)
        {
            if (version == null || version.ProjectId != projectId
                || !CurseForgeSearch.IsCompatibleVersion(version, mc, loader, isCurseForge: true))
                throw new IOException("选择的 CurseForge 文件与目标 Minecraft 版本或加载器不匹配");
            var result = new ModrinthDependencyResolution { GameVersion = mc, Loader = loader };
            if (!version.Dependencies.Any(d => d.Type == "required")) return result;
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35)))
            {
                var catalog = new Catalog(timeout.Token, null, mc, loader);
                string root = "cf-" + projectId, rootFile = "cfv-" + version.Id;
                bool restricted = string.Equals(loader, "fabric", StringComparison.OrdinalIgnoreCase)
                    && string.IsNullOrEmpty(version.PrimaryFile()?.Url)
                    && CurseForgeManual.Restricted(Json.Obj(Json.Pick(catalog.Project(root), "cfProject")));
                var rootRow = Catalog.CurseForgeVersionRow(root, version, restricted);
                var solver = new Solver(catalog.Versions, id => id == rootFile ? rootRow : catalog.Version(id), catalog.Title, timeout.Token)
                { ExplicitRootFile = rootFile, InspectFabric = FabricInspector(timeout.Token) };
                var selected = solver.Solve(mc, loader, new[] { root }, new Dictionary<string, string> { { root, rootFile } });
                result.SkippedFabricApi = solver.SkippedFabricApi;
                if (selected == null)
                {
                    foreach (string issue in solver.Issues.DefaultIfEmpty("没有找到完整的兼容前置方案"))
                        result.Issues.Add(new ModrinthDependencyIssue { Title = catalog.Title(root), Reason = issue });
                    return result;
                }
                foreach (var pair in selected.Where(pair => pair.Key != root))
                {
                    var row = pair.Value;
                    var file = MainFile(row, true);
                    string source, id, resolvedVersionId;
                    ResolveCurseForgeDependencyIdentity(pair.Key, S(row, "id"), out source, out id, out resolvedVersionId);
                    var title = catalog.Title(pair.Key);
                    if (!HasVerification(file))
                    {
                        result.Issues.Add(new ModrinthDependencyIssue { ProjectId = id, Title = title, Reason = "前置文件缺少可验证的大小或 SHA-1" });
                        continue;
                    }
                    var dep = new ModrinthVersion
                    {
                        Id = resolvedVersionId, ProjectId = id, VersionNumber = S(row, "version_number"),
                        VersionType = S(row, "version_type"),
                        Files = new List<ModrinthFile> { new ModrinthFile { Filename = S(file, "filename"), Url = S(file, "url"),
                            Sha1 = Json.Str(Json.Pick(file, "hashes", "sha1")), Size = Json.Long(Json.Pick(file, "size")), Primary = true } }
                    };
                    result.Items.Add(new ModrinthResolvedDependency { Source = source, ProjectId = id,
                        Slug = S(catalog.Project(pair.Key), "slug"), Title = title, VersionId = dep.Id,
                        VersionNumber = dep.VersionNumber, VersionType = dep.VersionType, FileName = dep.Files[0].Filename,
                        Size = dep.Files[0].Size, Version = dep });
                }
            }
            return result;
        }

        internal static ModrinthDependencyResolution ResolveFabricModrinthDependencies(ModrinthVersion main, string mc)
        {
            const string loader = "fabric";
            var result = new ModrinthDependencyResolution { GameVersion = mc, Loader = loader };
            if (!main.Dependencies.Any(d => d.Type == "required")) return result;
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45)))
            {
                var projects = new Dictionary<string, ModrinthProject>(StringComparer.OrdinalIgnoreCase);
                var versions = new Dictionary<string, ModrinthVersion>(StringComparer.Ordinal) { [main.Id] = main };
                var candidates = new Dictionary<string, List<Dictionary<string, object>>>();
                ModrinthProject Project(string id)
                {
                    if (!projects.TryGetValue(id, out var project))
                        projects[id] = project = CoreModrinth.Project(id);
                    if (project == null || project.ProjectType != "mod") throw new IOException("无法确认前置项目是普通模组：" + id);
                    return project;
                }
                List<Dictionary<string, object>> Candidates(string id)
                {
                    if (candidates.TryGetValue(id, out var rows)) return rows;
                    Project(id);
                    var list = CoreModrinth.Versions(id, mc, loader);
                    foreach (var v in list) versions[v.Id] = v;
                    return candidates[id] = list.Where(v => v.ProjectId == id).Select(Catalog.ModrinthModRow).Where(v => v != null).ToList();
                }
                Dictionary<string, object> Exact(string id)
                {
                    if (!versions.TryGetValue(id, out var v)) versions[id] = v = CoreModrinth.VersionById(id);
                    return Catalog.ModrinthModRow(v);
                }
                var solver = new Solver(Candidates, Exact, id => Project(id).Title, timeout.Token)
                { ExplicitRootFile = main.Id, InspectFabric = FabricInspector(timeout.Token) };
                var selected = solver.Solve(mc, loader, new[] { main.ProjectId },
                    new Dictionary<string, string> { [main.ProjectId] = main.Id });
                result.SkippedFabricApi = solver.SkippedFabricApi;
                if (selected == null)
                {
                    foreach (string issue in solver.Issues.DefaultIfEmpty("没有找到完整的兼容前置方案"))
                        result.Issues.Add(new ModrinthDependencyIssue { ProjectId = main.ProjectId, Title = main.Name, Reason = issue });
                    return result;
                }
                foreach (var entry in selected.Where(p => p.Key != main.ProjectId))
                {
                    var dep = versions[S(entry.Value, "id")];
                    var project = Project(entry.Key);
                    var file = dep.PrimaryFile();
                    result.Items.Add(new ModrinthResolvedDependency {
                        ProjectId = entry.Key, Slug = project.Slug, Title = project.Title,
                        VersionId = dep.Id, VersionNumber = dep.VersionNumber, VersionType = dep.VersionType,
                        FileName = file.Filename, Url = file.Url, Sha1 = file.Sha1, Size = file.Size, Version = dep,
                    });
                }
            }
            return result;
        }

        private static Func<Dictionary<string, object>, FabricModCompatibility.Metadata> FabricInspector(CancellationToken ct, int maxProbeMs = 0)
        {
            var probe = new FabricModCompatibility.Probe();
            System.Diagnostics.Stopwatch budget = null;
            return row =>
            {
                if (Kind(row) != "mod") return null;
                var file = MainFile(row, true);
                FabricModCompatibility.Metadata Inspect(CancellationToken token) =>
                    probe.Get(S(file, "url"), Json.Str(Json.Pick(file, "hashes", "sha1")), Json.Long(Json.Pick(file, "size")), token);
                if (maxProbeMs <= 0) return Inspect(ct);
                if (budget == null) budget = System.Diagnostics.Stopwatch.StartNew();
                int remaining = maxProbeMs - (int)budget.ElapsedMilliseconds;
                if (remaining <= 0) return null; // Full JAR/runtime checks still run before the batch is committed.
                using (var shortProbe = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    shortProbe.CancelAfter(remaining);
                    try { return Inspect(shortProbe.Token); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
                }
            };
        }

        /// <summary>
        /// Dependency graph keys encode the provider. Preserve that identity when translating
        /// solver rows into install items; only CurseForge rows use the synthetic "cfv-" file ID.
        /// </summary>
        internal static void ResolveCurseForgeDependencyIdentity(string projectKey, string rowVersionId,
            out string source, out string projectId, out string versionId)
        {
            if (IsCurseForgeKey(projectKey))
            {
                if (string.IsNullOrWhiteSpace(rowVersionId)
                    || !rowVersionId.StartsWith("cfv-", StringComparison.OrdinalIgnoreCase)
                    || rowVersionId.Length <= 4)
                    throw new IOException("CurseForge 前置版本标识无效");
                source = "CurseForge";
                projectId = DisplayProjectId(projectKey);
                versionId = rowVersionId.Substring(4);
                return;
            }
            if (!Identifier(projectKey) || string.IsNullOrWhiteSpace(rowVersionId))
                throw new IOException("Modrinth 前置项目或版本标识无效");
            source = "Modrinth";
            projectId = projectKey;
            versionId = rowVersionId;
        }

        public static object Options()
        {
            var manifest = McVersion.ManifestAsync().GetAwaiter().GetResult();
            return new Dictionary<string, object> { { "versions", Json.Arr(Json.Pick(manifest, "versions")).Select(Json.Obj)
                .Where(v => S(v, "type") == "release").OrderByDescending(v => S(v, "releaseTime"), StringComparer.Ordinal)
                .Select(v => S(v, "id")).ToArray() } };
        }

        // A bounded backtracking search; required-version constraints are accumulated across the whole graph.
        internal sealed class Solver
        {
            private readonly Func<string, List<Dictionary<string, object>>> getVersions;
            private readonly Func<string, Dictionary<string, object>> getVersion;
            private readonly Func<string, string> title;
            private readonly CancellationToken ct;
            private int visited;
            // One sorted pool per project for this MC/loader only. Pins and cross-provider
            // file constraints belong to a branch and must not narrow another branch's pool.
            private readonly Dictionary<string, List<Dictionary<string, object>>> pools =
                new Dictionary<string, List<Dictionary<string, object>>>();
            public bool LimitReached;
            public bool SkippedFabricApi;
            internal bool IncludeShaderRuntime;
            internal bool RequireFabricApi;
            internal string ExplicitRootFile;
            internal Func<string, Dictionary<string, object>, bool> AcceptFile;
            internal Func<Dictionary<string, object>, FabricModCompatibility.Metadata> InspectFabric;
            internal IEnumerable<FabricModCompatibility.Metadata> FabricRuntime;
            public readonly List<string> Issues = new List<string>();
            internal Solver(Func<string, List<Dictionary<string, object>>> versions, Func<string, Dictionary<string, object>> version,
                Func<string, string> title, CancellationToken ct)
            { getVersions = versions; getVersion = version; this.title = title; this.ct = ct; }
            private void Issue(string text) { if (Issues.Count < 10 && !Issues.Contains(text)) Issues.Add(text); }
            internal Dictionary<string, Dictionary<string, object>> Solve(string mc, string loader, string[] roots, Dictionary<string, string> pins)
            {
                pools.Clear();
                Issues.Clear();
                visited = 0;
                LimitReached = SkippedFabricApi = false;
                if (!RequireFabricApi || loader != "fabric")
                    return Search(mc, loader, roots, pins, new Dictionary<string, Dictionary<string, object>>(), null);

                var apiPins = pins.Keys.Where(IsFabricApiProject).ToArray();
                if (apiPins.Length > 1) { Issue("Fabric API 不能同时固定为多个来源的不同文件"); return null; }
                var sources = apiPins.Length == 1 ? apiPins
                    : roots.Where(IsFabricApiProject).Concat(new[] { FabricApiProjectId, CurseForgeFabricApiKey })
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                foreach (string api in sources)
                {
                    visited = 0;
                    var required = roots.Where(id => !IsFabricApiProject(id)).Concat(new[] { api }).ToArray();
                    var answer = Search(mc, loader, required, pins, new Dictionary<string, Dictionary<string, object>>(), api);
                    if (answer != null) return answer;
                }
                Issue("Fabric 方案必须包含一个兼容的 Fabric API 文件");
                return null;
            }

            private static bool SameFabricApiFile(Dictionary<string, object> left, Dictionary<string, object> right)
            {
                var a = MainFile(left, true);
                var b = MainFile(right, true);
                if (a == null || b == null) return false;
                string hash = Json.Str(Json.Pick(a, "hashes", "sha1"));
                long size = Json.Long(Json.Pick(a, "size"));
                return hash != null && hash.Length == 40 && hash.All(Uri.IsHexDigit) && size > 0 && size == Json.Long(Json.Pick(b, "size"))
                    && string.Equals(hash, Json.Str(Json.Pick(b, "hashes", "sha1")), StringComparison.OrdinalIgnoreCase);
            }

            private Dictionary<string, Dictionary<string, object>> Search(string mc, string loader, string[] roots,
                Dictionary<string, string> pins, Dictionary<string, Dictionary<string, object>> chosen, string fabricApi)
            {
                ct.ThrowIfCancellationRequested();
                if (++visited > 5000 || chosen.Count > MaxProjects) { LimitReached = true; Issue("组合搜索达到上限，无法确认是否存在其他方案"); return null; }
                var needed = new HashSet<string>(roots);
                var fixedIds = new Dictionary<string, string>(pins);
                // Exclusions belong to this branch, never to the shared candidate pools.
                Dictionary<string, string> excludedProjects = null;
                Dictionary<string, HashSet<string>> excludedVersions = null;
                // Provider version IDs are local to that provider. A rule about a
                // specific file follows its verified content when switching sites.
                var apiFileRules = new List<(Dictionary<string, object> File, bool Required)>();
                bool MatchesApiRules(Dictionary<string, object> candidate)
                {
                    ct.ThrowIfCancellationRequested();
                    return apiFileRules.All(rule => SameFabricApiFile(candidate, rule.File) == rule.Required);
                }
                foreach (var current in chosen)
                {
                    if (Kind(current.Value) == "shader" && loader != "forge")
                    {
                        if (!IncludeShaderRuntime && !roots.Contains(IrisProjectId))
                        { Issue("光影需要可确认的运行组件，请勾选一起添加 Iris，或将 Iris 加入购物车；不会自动替换为 OptiFine/Oculus"); return null; }
                        needed.Add(IrisProjectId);
                        needed.Add(SodiumProjectId);
                    }
                    foreach (var raw in Json.Arr(Json.Pick(current.Value, "dependencies")))
                    {
                        ct.ThrowIfCancellationRequested();
                        var dep = Json.Obj(raw);
                        string type = S(dep, "dependency_type"), project = S(dep, "project_id"), version = S(dep, "version_id");
                        if (type != "required" && type != "incompatible") continue;
                        if (string.IsNullOrEmpty(project) && string.IsNullOrEmpty(version))
                            throw new IOException(title(current.Key) + " 的依赖信息不完整，不能自动确认兼容性");
                        bool incompatible = type == "incompatible";
                        // A version-only conflict may omit project_id. Resolve it
                        // only when the selected API is from the other provider.
                        bool crossApi = fabricApi != null && !string.IsNullOrEmpty(version)
                            && (string.IsNullOrEmpty(project)
                                ? IsCurseForgeKey(current.Key) != IsCurseForgeKey(fabricApi)
                                : IsFabricApiProject(project) && project != fabricApi);
                        if (incompatible)
                        {
                            if (string.IsNullOrEmpty(version))
                            {
                                // Do not explore unrelated combinations when a mandatory
                                // project is already known to conflict in every version.
                                string key = fabricApi != null && IsFabricApiProject(project) ? fabricApi : project;
                                if (excludedProjects == null) excludedProjects = new Dictionary<string, string>();
                                excludedProjects[key] = current.Key;
                                continue;
                            }
                            if (!crossApi || string.IsNullOrEmpty(project))
                            {
                                if (excludedVersions == null) excludedVersions = new Dictionary<string, HashSet<string>>();
                                string key = project ?? "";
                                if (!excludedVersions.TryGetValue(key, out var ids)) excludedVersions[key] = ids = new HashSet<string>();
                                ids.Add(version);
                            }
                            if (chosen.Any(other => (string.IsNullOrEmpty(project) || other.Key == project
                                    || (fabricApi != null && IsFabricApiProject(project) && IsFabricApiProject(other.Key)))
                                && S(other.Value, "id") == version))
                            { Issue(title(current.Key) + " 与 " + (string.IsNullOrEmpty(project) ? version : title(project)) + " 声明不兼容"); return null; }
                            if (!crossApi) continue;
                        }
                        // The cart always includes API; single-mod installs retain their existing behavior.
                        if (fabricApi == null && loader == "fabric" && IsFabricApiProject(project))
                        {
                            SkippedFabricApi = true;
                            continue;
                        }
                        Dictionary<string, object> exact = null;
                        if (!string.IsNullOrEmpty(version))
                        {
                            ct.ThrowIfCancellationRequested();
                            if (fabricApi != null && (project == CurseForgeFabricApiKey
                                || (string.IsNullOrEmpty(project) && version.StartsWith("cfv-", StringComparison.OrdinalIgnoreCase))))
                                getVersions(CurseForgeFabricApiKey);
                            exact = getVersion(version);
                            string actualProject = S(exact, "project_id");
                            if (S(exact, "id") != version || (!string.IsNullOrEmpty(project) && actualProject != project))
                                throw new IOException("前置版本不属于声明的项目：" + title(current.Key));
                            project = actualProject;
                        }
                        if (incompatible && !IsFabricApiProject(project)) continue;
                        if (loader == "fabric" && IsFabricApiProject(project))
                        {
                            if (fabricApi == null) { SkippedFabricApi = true; continue; }
                            if (project != fabricApi && exact != null)
                            {
                                apiFileRules.Add((exact, !incompatible));
                                continue;
                            }
                            if (incompatible) continue;
                            project = fabricApi;
                        }
                        if (!string.IsNullOrEmpty(version))
                        {
                            string previous;
                            if (fixedIds.TryGetValue(project, out previous) && previous != version)
                            { Issue(title(project) + " 被不同模组要求为两个不同的具体版本"); return null; }
                            fixedIds[project] = version;
                        }
                        if (!Identifier(project)) throw new IOException("必需前置缺少有效项目标识：" + title(current.Key));
                        needed.Add(project);
                    }
                }
                if (excludedProjects != null)
                    foreach (var rule in excludedProjects)
                        if (needed.Contains(rule.Key))
                        { Issue(title(rule.Value) + " 与 " + title(rule.Key) + " 声明不兼容"); return null; }
                if (needed.Count > MaxProjects)
                { LimitReached = true; Issue("资源和必需前置合计超过 150 个，请分批检查"); return null; }
                foreach (var fixedId in fixedIds)
                    if (chosen.ContainsKey(fixedId.Key) && S(chosen[fixedId.Key], "id") != fixedId.Value)
                    { Issue(title(fixedId.Key) + " 的所选版本不满足必需前置要求"); return null; }
                if (fabricApi != null && chosen.TryGetValue(fabricApi, out var chosenApi) && !MatchesApiRules(chosenApi))
                { Issue("已选 Fabric API 不符合模组指定的前置或冲突要求"); return null; }
                string next = null;
                List<Dictionary<string, object>> options = null;
                foreach (string project in needed.Where(p => !chosen.ContainsKey(p)))
                {
                    ct.ThrowIfCancellationRequested();
                    List<Dictionary<string, object>> candidates;
                    bool Accept(Dictionary<string, object> v)
                    {
                        ct.ThrowIfCancellationRequested();
                        return S(v, "project_id") == project && Supports(v, mc, loader, S(v, "id") == ExplicitRootFile)
                            && (AcceptFile == null || AcceptFile(project, v));
                    }
                    try
                    {
                        if (fixedIds.TryGetValue(project, out var fixedId))
                        {
                            var exact = getVersion(fixedId);
                            candidates = new List<Dictionary<string, object>>(1);
                            if (S(exact, "id") == fixedId && Accept(exact)) candidates.Add(exact);
                        }
                        else if (!pools.TryGetValue(project, out candidates))
                        {
                            candidates = getVersions(project).Where(Accept)
                                .OrderBy(v => NeedsLegacyForgeConfirmation(v, mc, loader))
                                .ThenBy(v => S(v, "version_type") == "release" ? 0 : 1)
                                .ThenByDescending(v => S(v, "date_published"), StringComparer.Ordinal).ToList();
                            pools[project] = candidates;
                        }
                    }
                    catch (Exception ex) when (project == fabricApi && !(ex is OperationCanceledException) && !ct.IsCancellationRequested)
                    { Issue("Fabric API 文件列表暂不可用：" + ex.Message); return null; }
                    if (project == fabricApi && apiFileRules.Count > 0)
                        candidates = candidates.Where(MatchesApiRules).ToList();
                    if (candidates.Count == 0) { Issue(title(project) + " 没有满足 " + mc + " / " + loader + " 及前置要求的正式版或测试版文件"); return null; }
                    if (excludedVersions != null)
                    {
                        excludedVersions.TryGetValue(project, out var specific);
                        excludedVersions.TryGetValue("", out var anyProject);
                        if (specific != null || anyProject != null)
                        {
                            // Filter before the 48-file budget so blocked releases do
                            // not hide a viable older version or consume search nodes.
                            candidates = candidates.Where(v => specific?.Contains(S(v, "id")) != true
                                && anyProject?.Contains(S(v, "id")) != true).ToList();
                            if (candidates.Count == 0)
                            { Issue(title(project) + " 的候选版本均与已选资源冲突"); return null; }
                        }
                    }
                    if (candidates.Count > 48) LimitReached = true;
                    if (options == null || Math.Min(candidates.Count, 48) < Math.Min(options.Count, 48)) { next = project; options = candidates; }
                }
                if (next == null)
                {
                    if (loader == "fabric" && InspectFabric != null
                        && (FabricRuntime != null || chosen.Values.Count(v => Kind(v) == "mod") > 1))
                    {
                        string conflict = FabricModCompatibility.Conflict(chosen.Values.Select(InspectFabric), FabricRuntime);
                        if (conflict != null) { Issue(conflict); return null; }
                    }
                    var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var v in chosen.Values)
                        if (!names.Add(TargetFolder(Kind(v)) + "/" + S(MainFile(v, true), "filename"))) { Issue("同一安装目录中存在重名资源文件，无法安全安装"); return null; }
                    return chosen;
                }
                foreach (var candidate in options.Take(48))
                {
                    var branch = new Dictionary<string, Dictionary<string, object>>(chosen) { [next] = candidate };
                    var answer = Search(mc, loader, roots, pins, branch, fabricApi);
                    if (answer != null) return answer;
                    if (visited > 5000) break;
                }
                return null;
            }
        }

        private static List<Dictionary<string, object>> StableForgeVersions(string mc, string loader)
        {
            return ForgeMeta.VersionsAsync(mc, loader).GetAwaiter().GetResult()
                .Where(v => !string.IsNullOrWhiteSpace(S(v, "version"))
                    && S(v, "version").IndexOf("beta", StringComparison.OrdinalIgnoreCase) < 0
                    && S(v, "version").IndexOf("alpha", StringComparison.OrdinalIgnoreCase) < 0).ToList();
        }

        internal static Tuple<OptifineBuild, string> FindOptifineForgePair(IEnumerable<OptifineBuild> builds,
            IEnumerable<string> forgeVersions, string preferredForge)
        {
            var available = forgeVersions.Where(v => Regex.IsMatch(v ?? "", @"^\d+(\.\d+)+$"))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var pairs = new List<Tuple<OptifineBuild, string>>();
            foreach (var build in builds)
            {
                // Older OptiFine releases advertise only the Forge build number (e.g. #2847).
                // Match the final segment exactly and never guess a minimum-version range.
                var marker = Regex.Match(build.ForgeVersion ?? "", @"^\s*(?:Forge\s*)?#?\s*(\d+(?:\.\d+)*)\s*$", RegexOptions.IgnoreCase);
                if (!marker.Success) continue;
                var tag = marker.Groups[1].Value;
                var matches = tag.Contains(".") ? available.Where(v => v == tag).ToList()
                    : available.Where(v => v.EndsWith("." + tag, StringComparison.Ordinal)).ToList();
                if (matches.Count == 1) pairs.Add(Tuple.Create(build, matches[0]));
            }
            return pairs.OrderBy(p => p.Item1.Preview)
                .ThenByDescending(p => p.Item2 == preferredForge)
                .ThenByDescending(p => Regex.Match(p.Item1.Patch ?? "", @"^[A-Za-z]+").Value, StringComparer.OrdinalIgnoreCase)
                .ThenByDescending(p => int.TryParse(Regex.Match(p.Item1.Patch ?? "", @"\d+$").Value, out int number) ? number : 0)
                .FirstOrDefault();
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Tuple<DateTime, string>> FabricLoaders =
            new System.Collections.Concurrent.ConcurrentDictionary<string, Tuple<DateTime, string>>();
        private static string FabricLoaderVersion(string mc, CancellationToken ct)
        {
            int mode = Store.SourceMode();
            string key = mode + "|" + mc;
            if (FabricLoaders.TryGetValue(key, out var cached) && (DateTime.UtcNow - cached.Item1).TotalMinutes < 10)
                return cached.Item2;
            string path = "/v2/versions/loader/" + Uri.EscapeDataString(mc);
            var hosts = mode == 1 ? new[] { "https://meta.fabricmc.net" }
                : mode == 2 ? new[] { "https://bmclapi2.bangbang93.com/fabric-meta" }
                : new[] { "https://meta.fabricmc.net", "https://bmclapi2.bangbang93.com/fabric-meta" };
            Exception last = null;
            foreach (string host in hosts)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        timeout.CancelAfter(mode == 0 ? TimeSpan.FromSeconds(5) : TimeSpan.FromSeconds(10));
                        using (var response = Downloader.MetadataClient.GetAsync(host + path, timeout.Token).GetAwaiter().GetResult())
                        {
                            response.EnsureSuccessStatusCode();
                            var rows = Json.Arr(Json.Parse(response.Content.ReadAsStringAsync().GetAwaiter().GetResult()));
                            string version = rows.Select(row => Json.Obj(Json.Pick(row, "loader")))
                                .Where(row => row != null && Json.Bool(Json.Pick(row, "stable")))
                                .Select(row => S(row, "version")).FirstOrDefault(v => !string.IsNullOrEmpty(v));
                            FabricLoaders[key] = Tuple.Create(DateTime.UtcNow, version);
                            return version;
                        }
                    }
                }
                catch (Exception ex) { ct.ThrowIfCancellationRequested(); last = ex; }
            }
            throw new IOException("无法读取 Fabric Loader 版本：" + last?.Message, last);
        }

        private static string LoaderVersion(string mc, string loader, List<Dictionary<string, object>> forgeVersions = null,
            CancellationToken ct = default(CancellationToken))
        {
            if (loader == "vanilla") return "";
            if (loader == "fabric")
            {
                return FabricLoaderVersion(mc, ct);
            }
            var versions = forgeVersions ?? StableForgeVersions(mc, loader);
            versions.Sort((a, b) => Geode.Core.U.CompareVersion(S(b, "version"), S(a, "version")));
            var recommended = versions.FirstOrDefault(v => Json.Bool(Json.Pick(v, "recommended"))) ?? versions.FirstOrDefault();
            return recommended == null ? null : S(recommended, "version");
        }

        private static object Analyze(Dictionary<string, object> body, AnalysisJob job)
        {
            job.Stop.Token.ThrowIfCancellationRequested();
            if (!AnalysisGate.Wait(0)) throw new InvalidOperationException("已有购物车分析正在进行，请稍候");
            try
            {
                var roots = new List<string>(); var pins = new Dictionary<string, string>();
                var alternateProjects = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var displayTitles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var raw in Json.Arr(Json.Pick(body, "items")))
                {
                    var item = Json.Obj(raw); string id = S(item, "projectId"), pin = S(item, "versionId");
                    string displayTitle = S(item, "title");
                    string source = Json.Str(Json.Pick(item, "source"), "Modrinth");
                    string key;
                    if (string.Equals(source, "CurseForge", StringComparison.OrdinalIgnoreCase))
                    {
                        long numericId;
                        if (!long.TryParse(id, out numericId) || numericId <= 0 || numericId.ToString(System.Globalization.CultureInfo.InvariantCulture) != id)
                            throw new InvalidOperationException("CurseForge 购物车项目标识无效");
                        if (!string.IsNullOrEmpty(pin)) throw new InvalidOperationException("CurseForge 资源暂不支持固定文件版本，请在分析时选择目标游戏版本");
                        key = "cf-" + id;
                        string alternateId = S(item, "alternateProjectId");
                        if (!string.IsNullOrWhiteSpace(alternateId))
                        {
                            if (!Identifier(alternateId) || IsCurseForgeKey(alternateId)) throw new InvalidOperationException("购物车中的 Modrinth 备用项目标识无效");
                            alternateProjects[key] = alternateId;
                        }
                    }
                    else if (string.Equals(source, "Modrinth", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!Identifier(id) || IsCurseForgeKey(id)) throw new InvalidOperationException("购物车项目标识无效");
                        key = id;
                    }
                    else throw new InvalidOperationException("购物车资源来源无效");
                    if (!roots.Contains(key)) roots.Add(key);
                    if (roots.Count > MaxProjects) throw new InvalidOperationException("购物车资源超过 150 个，请分批检查");
                    if (!string.IsNullOrWhiteSpace(displayTitle)) displayTitles[key] = displayTitle.Trim();
                    if (!string.IsNullOrEmpty(pin)) {
                        if (!Identifier(pin)) throw new InvalidOperationException("指定版本标识无效");
                        if (pins.ContainsKey(key) && pins[key] != pin) throw new InvalidOperationException("同一资源不能同时指定两个不同的文件版本");
                        pins[key] = pin;
                    }
                }
                if (roots.Count == 0) throw new InvalidOperationException("请先往购物车加入模组、光影或资源包");
                string preferredMc = S(body, "mc"), preferredLoader = S(body, "loader");
                string targetKey = S(body, "targetKey");
                var target = string.IsNullOrEmpty(targetKey) ? null : ExistingTarget(targetKey);
                if (target != null) { preferredMc = target.McVersion; preferredLoader = target.Loader; }
                if (!string.IsNullOrEmpty(preferredLoader) && !Loaders.Contains(preferredLoader)) throw new InvalidOperationException("请选择原版、Fabric、Forge、NeoForge 或不限加载器");
                if (!string.IsNullOrEmpty(preferredMc) && !Regex.IsMatch(preferredMc, @"^\d+\.\d+(?:\.\d+)?$"))
                    throw new InvalidOperationException("请选择有效的 Minecraft 正式版");
                // A specifically selected version already comes from the options
                // list. Do not fetch Mojang's full manifest again just to filter it.
                var releases = target != null ? new List<string> { target.McVersion }
                    : !string.IsNullOrEmpty(preferredMc) ? new List<string> { preferredMc }
                    : Json.Arr(Json.Pick(WaitMetadata(McVersion.ManifestAsync(), job.Stop.Token), "versions")).Select(Json.Obj)
                        .Where(v => S(v, "type") == "release").OrderByDescending(v => S(v, "releaseTime"), StringComparer.Ordinal)
                        .Select(v => S(v, "id")).ToList();
                if (!string.IsNullOrEmpty(preferredMc)) releases = releases.Where(v => v == preferredMc).ToList();
                if (releases.Count == 0) throw new InvalidOperationException("选择的 Minecraft 版本不是正式版或无法确认");
                var analysis = new Analysis(); var reports = new List<object>(); var issues = new List<string>();
                var warnings = new List<string>();
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(job.Stop.Token))
                {
                    if (target != null) timeout.CancelAfter(TimeSpan.FromSeconds(45));
                    var catalog = new Catalog(timeout.Token, displayTitles, preferredMc ?? "", target?.Loader ?? "");
                    var deferredUrls = new Dictionary<string, string>(StringComparer.Ordinal);
                    var candidates = new List<Tuple<string, string, List<string>>>();
                    catalog.Prefetch(roots, (done, total) =>
                    {
                        if (!timeout.IsCancellationRequested) job.Phase = "正在读取资源版本（" + done + "/" + total + "）";
                    });
                    foreach (string id in roots)
                    {
                        if (!job.Stop.IsCancellationRequested) job.Phase = "正在读取资源版本（" + (displayTitles.TryGetValue(id, out var title) ? title : id) + "）";
                        timeout.Token.ThrowIfCancellationRequested();
                        try
                        {
                            catalog.Project(id);
                            if (!IsCurseForgeKey(id)) catalog.Versions(id);
                        }
                        catch (Exception) when (IsCurseForgeKey(id) && alternateProjects.ContainsKey(id))
                        {
                            timeout.Token.ThrowIfCancellationRequested();
                            // The provider preflight chose CurseForge, but a transient
                            // catalog failure must not make an otherwise installable
                            // Modrinth project disappear from the cart.
                        }
                        if (pins.ContainsKey(id) && S(catalog.Version(pins[id]), "project_id") != id) throw new IOException("指定资源版本不属于购物车项目：" + catalog.Title(id));
                    }
                    IEnumerable<string> candidateLoaders = string.IsNullOrEmpty(preferredLoader) ? Loaders : new[] { preferredLoader };
                    foreach (var alternate in alternateProjects)
                    {
                        if (!roots.Contains(alternate.Key)) continue;
                        bool curseForgeUsable = false;
                        bool curseForgeChecked = false;
                        try
                        {
                            List<Dictionary<string, object>> cfVersions = catalog.Versions(alternate.Key);
                            curseForgeChecked = true;
                            curseForgeUsable = HasCompatibleFiles(cfVersions, releases, candidateLoaders);
                        }
                        catch (Exception) { timeout.Token.ThrowIfCancellationRequested(); }
                        if (curseForgeUsable) continue;
                        string modrinthId = alternate.Value;
                        Dictionary<string, object> modrinthProject;
                        try
                        {
                            modrinthProject = catalog.Project(modrinthId);
                            if (!string.Equals(S(modrinthProject, "project_type"), "mod", StringComparison.OrdinalIgnoreCase)) continue;
                            catalog.Versions(modrinthId);
                        }
                        catch (Exception ex)
                        {
                            timeout.Token.ThrowIfCancellationRequested();
                            string title;
                            if (!displayTitles.TryGetValue(alternate.Key, out title)) title = "该模组";
                            throw new IOException(Catalog.CurseForgeFallbackFailureMessage(title, preferredMc, ex, curseForgeChecked), ex);
                        }
                        string displayTitle;
                        if (displayTitles.TryGetValue(alternate.Key, out displayTitle) && !displayTitles.ContainsKey(modrinthId))
                            displayTitles[modrinthId] = displayTitle;
                        int rootIndex = roots.IndexOf(alternate.Key);
                        if (!roots.Contains(modrinthId)) roots[rootIndex] = modrinthId;
                        else roots.RemoveAt(rootIndex);
                        warnings.Add(catalog.Title(modrinthId) + " 在 CurseForge 没有可用的兼容文件，已回退到 Modrinth。");
                    }
                    if (roots.Any(IsCurseForgeKey))
                        warnings.Add("已检查 CurseForge 文件声明的必需前置和冲突。平台未声明的依赖或未提供的最低版本要求，请以作者说明和游戏提示为准。");
                    if (target != null && roots.Any(id => S(catalog.Project(id), "project_type") != "mod"))
                        throw new InvalidOperationException("批量安装到已有实例目前只支持模组；光影和资源包请使用原流程");
                    bool shadersOnly = roots.All(id => S(catalog.Project(id), "project_type") == "shader");
                    var loaders = string.IsNullOrEmpty(preferredLoader) ? Loaders : new[] { preferredLoader };
                    var releaseSet = new HashSet<string>(releases);
                    // Index only advertised game versions, rather than rescanning every
                    // file for every Minecraft/loader combination.
                    var supported = new Dictionary<string, HashSet<string>>();
                    foreach (string root in roots)
                    {
                        timeout.Token.ThrowIfCancellationRequested();
                        var files = pins.TryGetValue(root, out var pin)
                            ? new[] { catalog.Version(pin) }.ToList() : catalog.Versions(root);
                        supported[root] = SupportedIndex(files, releaseSet, loaders, timeout.Token);
                    }
                    foreach (string mc in releases)
                        foreach (string loader in loaders)
                        {
                            string combination = mc + "|" + loader;
                            var missing = roots.Where(id => !supported[id].Contains(combination)).ToList();
                            if (target != null || missing.Count < roots.Count) candidates.Add(Tuple.Create(mc, loader, missing));
                        }
                    if (target?.Loader == "fabric" && candidates.Any(c => c.Item3.Count == 0) && !pins.Keys.Any(IsFabricApiProject))
                        PreferInstalledFabricApi(target, catalog, pins);
                    var attemptedLoaders = new HashSet<string>();
                    int schemeLimit = shadersOnly ? 6 : 3;
                    bool incompleteFabricInspection = false;
                    var inspect = FabricInspector(timeout.Token, 3000);
                    Func<Dictionary<string, object>, FabricModCompatibility.Metadata> inspectFabric = row =>
                    {
                        var metadata = inspect(row);
                        if (metadata == null && Kind(row) == "mod") incompleteFabricInspection = true;
                        return metadata;
                    };
                    foreach (var candidate in candidates.Where(c => c.Item3.Count == 0).Take(90))
                    {
                        if (!job.Stop.IsCancellationRequested) job.Phase = "正在计算 " + candidate.Item1 + " · " + candidate.Item2 + " 兼容方案";
                        if (analysis.Schemes.Count >= schemeLimit) break;
                        if (shadersOnly && string.IsNullOrEmpty(preferredLoader) && attemptedLoaders.Contains(candidate.Item2)) continue;
                        if (string.IsNullOrEmpty(preferredLoader) && analysis.Schemes.Any(s => s.Mc == candidate.Item1 && s.Loader == "vanilla")) continue;
                        timeout.Token.ThrowIfCancellationRequested();
                        var solver = new Solver(catalog.Versions, catalog.Version, catalog.Title, timeout.Token);
                        solver.InspectFabric = inspectFabric;
                        if (target?.Loader == "fabric")
                            solver.FabricRuntime = FabricModCompatibility.Runtime(target.McVersion, target.LoaderVersion);
                        solver.RequireFabricApi = true;
                        solver.IncludeShaderRuntime = shadersOnly || Json.Bool(Json.Pick(body, "includeShaderRuntime"));
                        var selected = solver.Solve(candidate.Item1, candidate.Item2, roots.ToArray(), pins);
                        if (selected == null)
                        {
                            reports.Add(new Dictionary<string, object> { { "mc", candidate.Item1 }, { "loader", candidate.Item2 },
                                { "reason", solver.LimitReached ? "达到第一版搜索上限，无法确认" : "必需前置或已声明冲突无法同时满足" }, { "issues", solver.Issues.ToArray() } });
                            continue;
                        }
                        string loaderVersion;
                        List<Dictionary<string, object>> forgeVersions = null;
                        try
                        {
                            if (target == null && candidate.Item2 == "forge")
                                forgeVersions = WaitMetadata(Task.Run(() => StableForgeVersions(candidate.Item1, "forge")), timeout.Token);
                            loaderVersion = target == null
                                ? WaitMetadata(Task.Run(() => LoaderVersion(candidate.Item1, candidate.Item2, forgeVersions, timeout.Token)), timeout.Token)
                                : target.LoaderVersion;
                        }
                        catch (Exception ex) { timeout.Token.ThrowIfCancellationRequested(); issues.Add(candidate.Item1 + " / " + candidate.Item2 + " 无法确认加载器：" + ex.Message); continue; }
                        if (candidate.Item2 != "vanilla" && string.IsNullOrEmpty(loaderVersion)) { issues.Add(candidate.Item1 + " / " + candidate.Item2 + " 没有可确认的稳定加载器"); continue; }
                        string optifineVersion = null, optifineForgeVersion = null, liteloaderVersion = null;
                        bool optifinePreview = false;
                        bool requiresOptifine = candidate.Item2 == "forge" && selected.Values.Any(v => Kind(v) == "shader");
                        if (target == null && candidate.Item2 == "forge")
                        {
                            var fetched = WaitMetadata(Task.Run(() => {
                                string error;
                                var builds = OptifineInstaller.FetchBuilds(candidate.Item1, null, out error);
                                return Tuple.Create(builds, error);
                            }), timeout.Token);
                            var builds = fetched.Item1;
                            string error = fetched.Item2;
                            var pair = FindOptifineForgePair(builds, forgeVersions.Select(v => S(v, "version")), loaderVersion);
                            if (pair != null)
                            {
                                optifineVersion = pair.Item1.CleanDisplay;
                                optifineForgeVersion = pair.Item2;
                                optifinePreview = pair.Item1.Preview;
                            }
                            else if (requiresOptifine)
                            {
                                issues.Add(candidate.Item1 + " / Forge：没有可确认匹配的 OptiFine 版本（" + (string.IsNullOrEmpty(error) ? "需要匹配 Forge 版本" : error) + "）");
                                continue;
                            }

                            var liteLoader = LiteLoaderSupport.Latest(candidate.Item1);
                            if (liteLoader.Found) liteloaderVersion = liteLoader.Version;
                        }
                        if (analysis.Schemes.Count >= schemeLimit && string.IsNullOrEmpty(optifineVersion)) continue;
                        var rows = PrepareRows(catalog, selected, roots, candidate.Item1, candidate.Item2, target, deferredUrls, timeout.Token);
                        analysis.Schemes.Add(new Scheme { Mc = candidate.Item1, Loader = candidate.Item2, Target = target,
                            LoaderVersion = loaderVersion, OptifineVersion = optifineVersion,
                            OptifineForgeVersion = optifineForgeVersion, LiteLoaderVersion = liteloaderVersion,
                            RequiresOptifine = requiresOptifine, OptifinePreview = optifinePreview, Files = rows });
                        attemptedLoaders.Add(candidate.Item2);
                    }
                    timeout.Token.ThrowIfCancellationRequested();
                    if (incompleteFabricInspection)
                        warnings.Add("部分 Fabric JAR 未在快速检查时间内读取，内部依赖冲突尚未完全验证；请在安装前核对模组兼容性。");
                    // Keep the existing alternatives, but default to a confirmed Forge + OptiFine pair.
                    analysis.Schemes = analysis.Schemes.OrderByDescending(s => !string.IsNullOrEmpty(s.OptifineVersion))
                        .ThenBy(s => s.OptifinePreview)
                        .Take(schemeLimit).ToList();
                    if (analysis.Schemes.Count == 0)
                        foreach (var candidate in candidates.Where(c => c.Item3.Count > 0).OrderBy(c => c.Item3.Count).Take(5))
                            reports.Add(new Dictionary<string, object> { { "mc", candidate.Item1 }, { "loader", candidate.Item2 },
                                { "reason", "以下资源没有找到适配 Minecraft " + candidate.Item1 + " / " + candidate.Item2 + " 的兼容文件" }, { "issues", candidate.Item3.Select(catalog.Title).ToArray() } });
                    if (analysis.Schemes.Count == 0 && reports.Count == 0 && issues.Count == 0)
                    {
                        string scope = (string.IsNullOrEmpty(preferredMc) ? "全部正式版" : preferredMc)
                            + " / " + (string.IsNullOrEmpty(preferredLoader) ? "全部加载器" : preferredLoader);
                        issues.Add(scope + " 下未找到匹配文件：" + string.Join("、", roots.Select(catalog.Title)) + "。请调整筛选条件后重试。");
                    }
                    analysis.Created = DateTime.UtcNow;
                    timeout.Token.ThrowIfCancellationRequested();
                    if (analysis.Schemes.Count > 0) lock (Gate)
                    {
                        foreach (string token in Analyses.Where(p => p.Value.Expired).Select(p => p.Key).ToArray()) Analyses.Remove(token);
                        if (Analyses.Count >= 6) Analyses.Remove(Analyses.OrderBy(p => p.Value.Created).First().Key);
                        Analyses[analysis.Token] = analysis;
                    }
                    return new Dictionary<string, object> { { "token", analysis.Token }, { "reports", reports }, { "issues", issues }, { "warnings", warnings.ToArray() },
                        { "restrictedProjects", roots.Where(IsCurseForgeKey).Select(id => new { id, raw = Json.Obj(Json.Pick(catalog.Project(id), "cfProject")) })
                            .Where(p => CurseForgeManual.Restricted(p.raw)).Select(p => new Dictionary<string, object> {
                                { "title", catalog.Title(p.id) }, { "url", CurseForgeManual.Official(p.raw) } }).ToArray() },
                        { "limited", candidates.Count(c => c.Item3.Count == 0) > 90 },
                        { "schemes", analysis.Schemes.Select(s => (object)new Dictionary<string, object> {
                            { "id", s.Id }, { "mc", s.Mc }, { "loader", s.Loader }, { "loaderVersion", s.LoaderVersion },
                            { "targetKey", s.Target?.Key }, { "targetName", s.Target?.Name },
                            { "optifineVersion", s.OptifineVersion }, { "optifineForgeVersion", s.OptifineForgeVersion },
                            { "optifinePreview", s.OptifinePreview },
                            { "liteloaderVersion", s.LiteLoaderVersion }, { "requiresOptifine", s.RequiresOptifine },
                            { "files", s.Files.Select(f => (object)new Dictionary<string, object> {
                                { "projectId", f["projectId"] }, { "source", f["source"] }, { "title", f["title"] }, { "version", f["version"] },
                                { "versionId", f["versionId"] }, { "versionType", f["versionType"] },
                                { "existingStatus", S(f, "existingStatus") },
                                { "dependency", f["dependency"] }, { "schemeRequired", f["schemeRequired"] },
                                { "fileName", S(Json.Obj(f["file"]), "filename") },
                                { "projectType", f["projectType"] }, { "shaderRuntime", f["shaderRuntime"] },
                                { "manualUrl", S(f, "manualUrl") }, { "restricted", Json.Bool(Json.Pick(f, "restricted")) },
                                { "legacyForge", Json.Bool(Json.Pick(f, "legacyForge")) },
                                { "verifiable", HasVerification(Json.Obj(f["file"])) },
                                { "sha1", Json.Str(Json.Pick(f["file"], "hashes", "sha1")) },
                                { "size", Json.Long(Json.Pick(f["file"], "size")) },
                                { "destination", TargetFolder(S(f, "projectType")) + "/" + S(Json.Obj(f["file"]), "filename") }
                            }).ToArray() }
                        }).ToArray() } };
                }
            }
            catch (OperationCanceledException ex)
            {
                if (job.Stop.IsCancellationRequested) throw;
                throw new TimeoutException("兼容性检查超时，未开始安装。请检查网络后重试。", ex);
            }
            finally { AnalysisGate.Release(); }
        }

        internal static List<Dictionary<string, object>> PrepareRows(Catalog catalog,
            Dictionary<string, Dictionary<string, object>> selected, ICollection<string> roots, string mc, string loader,
            ConfigurationTarget target, Dictionary<string, string> deferredUrls, CancellationToken ct)
        {
            var rows = selected.Select(kv => new Dictionary<string, object> {
                { "schemeRequired", loader == "fabric" && IsFabricApiProject(kv.Key) },
                { "projectId", DisplayProjectId(kv.Key) }, { "source", SourceOf(kv.Key) },
                { "title", catalog.Title(kv.Key) }, { "versionId", S(kv.Value, "id") },
                { "catalogTitle", S(catalog.Project(kv.Key), "title") }, { "catalogSlug", S(catalog.Project(kv.Key), "slug") },
                { "version", S(kv.Value, "version_number") }, { "versionType", S(kv.Value, "version_type") },
                { "dependency", !roots.Contains(kv.Key) && !(loader == "fabric" && IsFabricApiProject(kv.Key)) },
                { "file", new Dictionary<string, object>(MainFile(kv.Value, true)) },
                { "legacyForge", NeedsLegacyForgeConfirmation(kv.Value, mc, loader) },
                { "projectType", Kind(kv.Value) }, { "shaderRuntime", (kv.Key == IrisProjectId || kv.Key == SodiumProjectId) && selected.Values.Any(v => Kind(v) == "shader") }
            }).ToList();
            foreach (var row in rows.Where(r => S(r, "source") == "CurseForge"))
            {
                var project = Json.Obj(Json.Pick(catalog.Project("cf-" + S(row, "projectId")), "cfProject"));
                var file = Json.Obj(row["file"]);
                string fileId = S(row, "versionId").Substring(4);
                bool restricted = CurseForgeManual.Restricted(project);
                if (HasVerification(file) && string.IsNullOrWhiteSpace(S(file, "url")))
                {
                    if (restricted)
                        // 与 PCL2 一致：作者 opt-out 的文件改走官方 CDN 直链，
                        // 不再要求用户开内置浏览器手动下载。
                        file["url"] = CurseForgeDirect.Url(fileId, S(file, "filename"));
                    else
                    {
                        if (!deferredUrls.TryGetValue(fileId, out string resolved))
                            deferredUrls[fileId] = resolved = CurseForgeSearch.DownloadUrl(S(row, "projectId"), fileId, ct);
                        file["url"] = resolved;
                    }
                }
                // 只有直链也无法构造时才退回「内置浏览器补下载」通道。
                if (!HasVerification(file) || string.IsNullOrWhiteSpace(S(file, "url")))
                    row["manualUrl"] = CurseForgeManual.Official(project, fileId);
                row["restricted"] = restricted;
            }
            if (target != null)
            {
                var status = ExistingStatusReader(target);
                foreach (var row in rows)
                {
                    ct.ThrowIfCancellationRequested();
                    row["existingStatus"] = status(row);
                }
            }
            return rows;
        }

        private static readonly HashSet<string> Installing = new HashSet<string>();

        private static bool IsExistingTarget(ConfigurationTarget target) =>
            (target.Loader == "fabric" || target.Loader == "forge" || target.Loader == "neoforge")
            && !string.IsNullOrWhiteSpace(target.McVersion) && !string.IsNullOrWhiteSpace(target.LoaderVersion);

        internal static object ExistingTargets() => ConfigurationTargets.ReadAll().Where(IsExistingTarget)
            .Select(t => new { key = t.Key, name = t.Name, mc = t.McVersion, loader = t.Loader,
                loaderVersion = t.LoaderVersion, gameDir = t.StorageRoot }).ToArray();

        private static ConfigurationTarget ExistingTarget(string key, ConfigurationTarget expected = null)
        {
            ConfigurationTarget target = ConfigurationTargets.ReadAll().FirstOrDefault(t => t.Key == key &&
                (IsExistingTarget(t) || (expected?.Loader == "quilt" && t.Loader == "quilt")));
            if (target == null || (expected != null &&
                (target.McVersion != expected.McVersion || target.Loader != expected.Loader ||
                 target.LoaderVersion != expected.LoaderVersion || !ConfigurationTargets.SameDirectory(target.StorageRoot, expected.StorageRoot))))
                throw new InvalidOperationException("目标实例已删除、转移或更换版本，请重新选择并分析");
            using (Store.UseGameDir(target.StorageRoot))
            {
                var current = Store.ListInstalled(Store.LoadSettings()).FirstOrDefault(v => S(v, "id") == target.Id);
                if (current == null || S(current, "mc") != target.McVersion || S(current, "loader") != target.Loader ||
                    S(current, "loaderVersion") != target.LoaderVersion || !ConfigurationTargets.SameDirectory(S(current, "gameRoot"), target.GameDir))
                    throw new InvalidOperationException("目标实例的信息已变化，请刷新游戏列表后重试");
            }
            return target;
        }

        private static ModrinthFile ExistingFile(Dictionary<string, object> file) => new ModrinthFile
        {
            Filename = S(file, "filename"), Url = S(file, "url"), Primary = true,
            Sha1 = Json.Str(Json.Pick(file, "hashes", "sha1")), Size = Json.Long(Json.Pick(file, "size")),
        };

        private static void PreferInstalledFabricApi(ConfigurationTarget target, Catalog catalog, Dictionary<string, string> pins)
        {
            string mods = Path.Combine(target.GameDir, "mods");
            var installed = FabricModCompatibility.InstalledApis(mods)
                .Select(path => new FileInfo(path)).ToList();
            if (installed.Count == 0) return;
            foreach (string project in new[] { FabricApiProjectId, CurseForgeFabricApiKey })
                try
                {
                    foreach (var version in catalog.Versions(project).Where(v => Supports(v, target.McVersion, target.Loader)))
                    {
                        var file = MainFile(version, true);
                        if (file == null || !HasVerification(file)) continue;
                        var artifact = ExistingFile(file);
                        if (installed.Any(local => local.Length == artifact.Size && FileTransfer.IsUsable(local.FullName, artifact.Sha1, artifact.Size)))
                        { pins[project] = S(version, "id"); return; }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { Log.Warn("无法确认已有 Fabric API 的平台版本：" + ex.GetType().Name); }
        }

        // Take one inventory per phase, not one directory enumeration and instance
        // clone per file. Do not carry the inventory across a wait in the queue.
        private static Func<Dictionary<string, object>, string> ExistingStatusReader(ConfigurationTarget target)
        {
            string mods = Path.Combine(target.GameDir, "mods");
            var installed = new CoreModrinth.InstalledModIndex(mods);
            var managed = new HashSet<string>(StringComparer.Ordinal);
            using (Store.UseGameDir(target.StorageRoot))
            {
                var rec = Instances.Find(target.Id);
                if (rec?.Mods != null)
                    foreach (var mod in rec.Mods)
                        if (!string.IsNullOrEmpty(mod.ProjectId) && !string.IsNullOrEmpty(mod.FileName)
                            && mod.FileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)
                            && mod.FileName.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
                            && File.Exists(Path.Combine(mods, mod.FileName)))
                            managed.Add(IsFabricApiProject(mod.ProjectId) ? FabricApiProjectId : mod.ProjectId);
            }
            return row =>
            {
                var data = Json.Obj(Json.Pick(row, "file"));
                if (S(row, "projectType") != "mod" || !HasVerification(data)) return "conflict";
                string project = S(row, "projectId");
                // Keep PEL-managed versions, even when their file hash differs.
                if (managed.Contains(IsFabricApiProject(project) ? FabricApiProjectId : project)
                    || !string.IsNullOrEmpty(installed.Find(ExistingFile(data)))) return "installed";
                // Defer same-name collisions and Fabric dependency checks to staged JAR inspection.
                if (target.Loader == "fabric" && Json.Bool(Json.Pick(row, "dependency"))) return "add";
                if (IsFabricApiProject(project) && FabricModCompatibility.InstalledApis(mods).Any()) return "installed";
                return "add";
            };
        }

        internal static object QueueMissingMods(ConfigurationTarget target, List<Dictionary<string, object>> files,
            Dictionary<string, object> manualFiles, Action<Dictionary<string, object>, string> verify)
        {
            return QueueExistingInstall(new Scheme { Target = target, Files = files, VerifyStaged = verify }, manualFiles);
        }

        private static object QueueExistingInstall(Scheme scheme, Dictionary<string, object> manualFiles)
        {
            var verify = scheme.VerifyStaged;
            var target = ExistingTarget(scheme.Target.Key, scheme.Target);
            List<Dictionary<string, object>> Validate(ConfigurationTarget current)
            {
                if (ConfigurationTargets.IsRunning(current)) throw new IOException("请先退出目标实例，再安装模组。");
                var readStatus = ExistingStatusReader(current);
                return scheme.Files.Where(row =>
                {
                    string status = readStatus(row);
                    if (status == "conflict") throw new IOException("目标已有冲突或无法校验的模组：" + S(row, "title"));
                    if (status != "installed" && S(row, "existingStatus") == "installed")
                        throw new IOException("原先已满足的模组不再存在，请重新分析：" + S(row, "title"));
                    return status != "installed";
                }).ToList();
            }
            foreach (var row in Validate(target))
            {
                var data = Json.Obj(Json.Pick(row, "file"));
                if (MainFile(new Dictionary<string, object> { { "files", new object[] { data } }, { "pelProjectType", "mod" } }, IsManualFile(row)) == null)
                    throw new IOException("安装清单包含无效文件：" + S(row, "title"));
                if (IsManualFile(row))
                {
                    var file = ExistingFile(data);
                    using (CurseForgeManual.OpenVerified(S(manualFiles, S(row, "versionId")), file.Filename, file.Size, file.Sha1)) { }
                }
            }
            string key = null;
            string label = (verify == null ? "批量安装模组 · " : "安装缺失前置 · ") + target.Name;
            key = InstallQueue.AddWithKey("resource", label, () =>
            {
                Tasks.Run("resource", label, tick =>
                {
                    var current = ExistingTarget(target.Key, target);
                    using var scope = Store.UseGameDir(current.StorageRoot);
                    // Reject redirected instance/mods directories and pin them throughout the operation.
                    using var pinnedGame = new ModpackContentPath.PinnedDirectory(current.GameDir);
                    var rows = Validate(current);
                    var skippedNames = scheme.Files.Except(rows)
                        .Select(row => S(row, "title")).Where(name => !string.IsNullOrWhiteSpace(name))
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    if (rows.Count == 0) return Task.FromResult(new Dictionary<string, object> {
                        { "done", true }, { "warning", "已有该模组：" + string.Join("、", skippedNames) }
                    });
                    using var pinnedMods = new ModpackContentPath.PinnedDirectory(Path.Combine(current.GameDir, "mods"), create: true);
                    tick(new InstallProgress { Phase = "匹配下载来源", Total = rows.Count });
                    var preferred = ResolveVerifiedCurseForgeRoutes(rows.Where(r => !IsManualFile(r)).ToList(), current.McVersion, current.Loader, Tasks.Token);
                    var items = rows.Select(row =>
                    {
                        var file = ExistingFile(Json.Obj(Json.Pick(row, "file")));
                        if (preferred.TryGetValue(row, out string url)) file.PreferredUrl = url;
                        if (IsManualFile(row)) file.Url = "";
                        return new ModrinthModInstallItem
                        {
                            ProjectId = S(row, "projectId"), Title = S(row, "title"), Slug = S(row, "catalogSlug"),
                            VerifyStaged = verify == null ? (Action<string>)null : path => verify(row, path),
                            IsDependency = Json.Bool(Json.Pick(row, "dependency")),
                            VerifiedCurseForgeLocalPath = IsManualFile(row) ? S(manualFiles, S(row, "versionId")) : "",
                            Version = new ModrinthVersion { Id = S(row, "versionId"), Files = new List<ModrinthFile> { file } }
                        };
                    }).ToList();
                    List<ModrinthInstalledMod> installed = null;
                    Exception error = null;
                    using var finished = new ManualResetEventSlim(false);
                    var job = new ActionJob(label, j =>
                    {
                        try
                        {
                            j.Pump();
                            installed = CoreModrinth.InstallMods(current.GameDir, items, j, current.Loader, () =>
                            {
                                var remaining = Validate(ExistingTarget(target.Key, current));
                                if (remaining.Except(rows).Any())
                                    throw new IOException("下载期间已安装的模组发生变化，请重新分析购物车。");
                            }, current.McVersion, current.LoaderVersion);
                        }
                        catch (Exception ex) { error = ex; }
                        finally { finished.Set(); }
                    }, true);
                    job.ProgressChanged += (sender, progress) => tick(new InstallProgress
                    {
                        Phase = progress.Phase, Done = progress.DoneFiles, Total = progress.TotalFiles,
                        Failed = progress.FailedFiles, Bytes = progress.DoneBytes, TotalBytes = progress.TotalBytes, ByteTotalExact = progress.ByteTotalExact,
                        OverallPercent = progress.OverallPercent,
                    });
                    Tasks.ThrowIfCancelled();
                    using (Tasks.Token.Register(job.Cancel)) { job.RunAsync(null); finished.Wait(); }
                    if (error != null) throw error;
                    if (installed != null)
                        skippedNames.AddRange(installed.Where(mod => mod.SkippedExistingModId).Select(mod => mod.Name)
                            .Where(name => !string.IsNullOrWhiteSpace(name)));
                    var rec = Instances.Find(current.Id);
                    if (rec != null && installed != null)
                    {
                        foreach (var mod in installed)
                        {
                            if (mod.ReusedInstalledVersion) continue;
                            rec.Mods.RemoveAll(old => string.Equals(old.FileName, mod.FileName, StringComparison.OrdinalIgnoreCase));
                            rec.Mods.Add(new ModRecord { ProjectId = mod.ProjectId, VersionId = mod.VersionId, Name = mod.Name,
                                FileName = mod.FileName, Sha1 = mod.Sha1, Size = mod.Size });
                        }
                        Instances.Add(rec);
                    }
                    skippedNames = skippedNames.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    return Task.FromResult(new Dictionary<string, object> {
                        { "done", true },
                        { "warning", skippedNames.Count == 0 ? "" : "已有该模组：" + string.Join("、", skippedNames) }
                    });
                }, destination: target.GameDir, queueKey: key, taskGameDir: target.StorageRoot, staged: true);
                return null;
            }, null, out int position, target.StorageRoot);
            InstallQueue.Pump();
            return new { queued = true, key, position, name = target.Name };
        }
        private static Scheme FindScheme(string token, string schemeId)
        {
            if (string.IsNullOrEmpty(token) || !Analyses.TryGetValue(token, out var analysis) || analysis.Expired)
                throw new InvalidOperationException("分析结果已过期，请重新分析");
            return analysis.Schemes.FirstOrDefault(s => s.Id == schemeId)
                ?? throw new InvalidOperationException("未选择有效的兼容方案");
        }

        public static object VerifyManualFile(Dictionary<string, object> body)
        {
            Dictionary<string, object> row;
            lock (Gate)
                row = FindScheme(S(body, "token"), S(body, "schemeId")).Files
                    .FirstOrDefault(f => IsManualFile(f) && S(f, "versionId") == S(body, "versionId"));
            if (row == null) throw new IOException("该文件不在当前方案的补下载清单中");
            var file = Json.Obj(row["file"]);
            using (CurseForgeManual.OpenVerified(S(body, "path"), S(file, "filename"),
                Json.Long(Json.Pick(file, "size")), Json.Str(Json.Pick(file, "hashes", "sha1")))) { }
            return new { ok = true };
        }

        public static object Install(Dictionary<string, object> body)
        {
            string token = S(body, "token"), schemeId = S(body, "schemeId"), name = S(body, "name");
            if (!Json.Bool(Json.Pick(body, "confirmed"))) throw new InvalidOperationException("请先确认安装清单");
            Scheme scheme;
            lock (Gate)
            {
                scheme = FindScheme(token, schemeId);
                if (scheme.Loader == "fabric" && scheme.Files.Count(file => IsFabricApiProject(S(file, "projectId"))) != 1)
                    throw new InvalidOperationException("Fabric 方案必须包含一个兼容的 Fabric API，请重新分析购物车");
                if (scheme.Files.Any(f => Json.Bool(Json.Pick(f, "legacyForge"))) && !Json.Bool(Json.Pick(body, "legacyForgeConfirmed")))
                    throw new InvalidOperationException("请先核对旧版模组的 Forge 兼容性");
                if (!Installing.Add(token)) throw new InvalidOperationException("该方案已经提交安装，请到任务页查看");
            }
            string archive = null;
            try
            {
                if (scheme.Target != null)
                {
                    var existingResult = QueueExistingInstall(scheme, Json.Obj(Json.Pick(body, "manualFiles")));
                    lock (Gate) Analyses.Remove(token);
                    return existingResult;
                }
                if (string.IsNullOrWhiteSpace(name)) throw new InvalidOperationException("请填写新实例名称");
                bool addOptifine = Json.Bool(Json.Pick(body, "optifine"), scheme.Loader == "forge"
                    && !string.IsNullOrEmpty(scheme.OptifineVersion) && (scheme.RequiresOptifine || !scheme.OptifinePreview));
                bool addLiteLoader = Json.Bool(Json.Pick(body, "liteloader"));
                if (scheme.Loader != "forge" && (addOptifine || addLiteLoader)) throw new InvalidOperationException("OptiFine / LiteLoader 附加组件需要 Forge");
                if (addOptifine && string.IsNullOrEmpty(scheme.OptifineVersion)) throw new InvalidOperationException("此方案没有可确认匹配的 OptiFine 版本");
                if (scheme.RequiresOptifine && !addOptifine) throw new InvalidOperationException("此方案包含光影，必须安装 OptiFine 运行组件");
                if (addLiteLoader && string.IsNullOrEmpty(scheme.LiteLoaderVersion)) throw new InvalidOperationException("此 Minecraft 版本没有可用的 LiteLoader 构建");
                string cache = Path.Combine(Store.StagingDir, "mod-cart"); Directory.CreateDirectory(cache);
                archive = Path.Combine(cache, Guid.NewGuid().ToString("N") + ".mrpack");
                string loaderVersion = addOptifine && !string.IsNullOrEmpty(scheme.OptifineForgeVersion)
                    ? scheme.OptifineForgeVersion : scheme.LoaderVersion;
                WritePack(archive, name.Trim(), scheme.Mc, scheme.Loader, loaderVersion, scheme.Files, Json.Obj(Json.Pick(body, "manualFiles")));
                // Importer enforces unique names, private staging, queue, cancellation and rollback.
                var result = ModpackImportService.Enqueue(new Dictionary<string, object> {
                    { "path", archive }, { "name", name.Trim() },
                    { "optifineVersion", addOptifine ? scheme.OptifineVersion : "" },
                    { "liteloaderVersion", addLiteLoader ? scheme.LiteLoaderVersion : "" },
                });
                lock (Gate) Analyses.Remove(token);
                return result;
            }
            finally
            {
                lock (Gate) Installing.Remove(token);
                if (archive != null) try { File.Delete(archive); } catch { }
            }
        }

        private static Dictionary<Dictionary<string, object>, string> ResolveVerifiedCurseForgeRoutes(
            List<Dictionary<string, object>> files, string mc, string loader, CancellationToken ct = default(CancellationToken))
        {
            var routes = new System.Collections.Concurrent.ConcurrentDictionary<Dictionary<string, object>, string>();
            var mods = files.Where(row => S(row, "projectType") == "mod" && S(row, "source") == "Modrinth"
                && HasVerification(Json.Obj(Json.Pick(row, "file")))).ToArray();
            if (mods.Length == 0) return new Dictionary<Dictionary<string, object>, string>();
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                Parallel.ForEach(mods, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, row =>
                {
                    if (timeout.IsCancellationRequested) return;
                    string title = S(row, "title");
                    try
                    {
                        var match = Api.ResolveCurseForgeProvider(S(row, "projectId"), S(row, "catalogTitle"),
                            S(row, "catalogSlug"), "", timeout.Token);
                        timeout.Token.ThrowIfCancellationRequested();
                        if (match == null) return;
                        var project = CurseForgeSearch.Project(match.Id, timeout.Token);
                        if (CurseForgeManual.Restricted(project)) return;
                        var file = Json.Obj(Json.Pick(row, "file"));
                        var versions = CurseForgeSearch.Versions(match.Id, mc, loader, timeout.Token);
                        var exact = CurseForgeSearch.MatchingModFile(versions, Json.Str(Json.Pick(file, "hashes", "sha1")),
                            Json.Long(Json.Pick(file, "size")));
                        if (exact == null) return;
                        string url = exact.PrimaryFile().Url;
                        if (string.IsNullOrWhiteSpace(url))
                            url = CurseForgeSearch.DownloadUrl(match.Id, exact.Id, timeout.Token);
                        if (string.IsNullOrWhiteSpace(url)) return;
                        Downloader.ValidateCurseForgeUrl(url);
                        routes[row] = url;
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception) { Log.Warn("资源购物车：无法验证「" + title + "」的 CurseForge 同文件下载源，保留原来源"); }
                });
            }
            ct.ThrowIfCancellationRequested();
            foreach (var row in mods)
                Log.Info("资源购物车下载源：「" + S(row, "title") + "」→ "
                    + (routes.ContainsKey(row) ? "CurseForge 优先（SHA-1 和大小一致），Modrinth 备用" : "Modrinth（无已验证的 CurseForge 同文件直链）"));
            return routes.ToDictionary(pair => pair.Key, pair => pair.Value);
        }

        private static void WritePack(string destination, string name, string mc, string loader, string loaderVersion, List<Dictionary<string, object>> files, Dictionary<string, object> manualFiles)
        {
            if (!Loaders.Contains(loader) || string.IsNullOrEmpty(mc) || (loader != "vanilla" && string.IsNullOrEmpty(loaderVersion)) || files.Count == 0)
                throw new InvalidOperationException("安装方案不完整");
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var entries = new List<object>();
            var localFiles = new List<Tuple<string, string, Dictionary<string, object>>>();
            var preferredRoutes = ResolveVerifiedCurseForgeRoutes(files, mc, loader);
            foreach (var row in files)
            {
                var file = Json.Obj(Json.Pick(row, "file"));
                // Re-validate the immutable plan before exposing it to the existing importer.
                string kind = S(row, "projectType"); if (string.IsNullOrEmpty(kind)) kind = "mod";
                string source = Json.Str(Json.Pick(row, "source"), "Modrinth");
                string projectId = S(row, "projectId");
                if (string.Equals(source, "CurseForge", StringComparison.OrdinalIgnoreCase))
                {
                    long numericId;
                    if (!long.TryParse(projectId, out numericId) || numericId <= 0) throw new IOException("CurseForge 项目标识无效");
                    // PrepareRows already froze the route. Re-fetching each project
                    // serially here did not verify the file and could stall submission.
                    if (!IsManualFile(row) && string.IsNullOrWhiteSpace(S(file, "url")))
                        throw new IOException("CurseForge 下载地址缺失，请重新分析：" + S(row, "title"));
                }
                if (loader == "vanilla" && kind != "resourcepack") throw new IOException("原版方案不能安装模组或缺少运行组件的光影");
                var wrapper = new Dictionary<string, object> { { "files", new object[] { file } }, { "pelProjectType", kind } };
                string path = TargetFolder(kind) + "/" + S(file, "filename");
                bool manual = IsManualFile(row);
                if (MainFile(wrapper, manual) == null || (manual && !HasVerification(file)) || !seen.Add(path))
                    throw new IOException("安装清单包含无效或重名文件");
                if (manual)
                {
                    localFiles.Add(Tuple.Create(path, S(manualFiles, S(row, "versionId")), file));
                    continue;
                }
                var downloadUrls = new List<string>();
                if (preferredRoutes.TryGetValue(row, out string preferredUrl)) downloadUrls.Add(preferredUrl);
                string modrinthUrl = S(file, "url");
                if (!string.IsNullOrWhiteSpace(modrinthUrl) && !downloadUrls.Contains(modrinthUrl, StringComparer.OrdinalIgnoreCase))
                    downloadUrls.Add(modrinthUrl);
                if (downloadUrls.Count == 0) throw new IOException("安装清单缺少可用下载地址：" + path);
                entries.Add(new Dictionary<string, object> { { "path", path },
                    { "hashes", new Dictionary<string, object> { { "sha1", Json.Str(Json.Pick(file, "hashes", "sha1")) } } },
                    { "downloads", downloadUrls.ToArray() }, { "fileSize", Json.Long(Json.Pick(file, "size")) },
                    { "env", new Dictionary<string, object> { { "client", "required" }, { "server", "unsupported" } } } });
            }
            var dependencies = new Dictionary<string, object> { { "minecraft", mc } };
            if (loader != "vanilla") dependencies[loader == "fabric" ? "fabric-loader" : loader] = loaderVersion;
            var manifest = new Dictionary<string, object> { { "formatVersion", 1 }, { "game", "minecraft" }, { "versionId", "1.0.0" },
                { "name", name }, { "summary", "PEL 资源购物车已确认的安装方案" }, { "files", entries }, { "dependencies", dependencies } };
            using (var zip = ZipFile.Open(destination, ZipArchiveMode.Create))
            {
                foreach (var local in localFiles)
                {
                    var file = local.Item3;
                    using (var source = CurseForgeManual.OpenVerified(local.Item2, S(file, "filename"), Json.Long(Json.Pick(file, "size")), Json.Str(Json.Pick(file, "hashes", "sha1"))))
                    using (var target = zip.CreateEntry("overrides/" + local.Item1).Open()) source.CopyTo(target);
                }
                using (var writer = new StreamWriter(zip.CreateEntry("modrinth.index.json").Open(), new UTF8Encoding(false)))
                    writer.Write(Json.Stringify(manifest));
            }
        }
    }
}
