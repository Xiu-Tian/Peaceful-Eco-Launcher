using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Geode.Core;

namespace Pel
{
    // Provider boundary: only official CurseForge metadata and its advertised files.
    internal static class MapResources
    {
        private static readonly ConcurrentDictionary<string, CancellationTokenSource> Requests = new ConcurrentDictionary<string, CancellationTokenSource>();
        private static readonly ConcurrentDictionary<string, Tuple<DateTime, object>> Cache = new ConcurrentDictionary<string, Tuple<DateTime, object>>();
        private static string S(Dictionary<string, object> b, string k) => Json.Str(Json.Pick(b, k), "");
        private static long Id(string s)
        {
            if (!long.TryParse(s, out long n) || n <= 0) throw new InvalidOperationException("无效地图 ID");
            return n;
        }
        private static async Task<Dictionary<string, object>> Get(string endpoint, CancellationToken ct)
        {
            string key = ModpackImportService.ReadCurseForgeApiKeyForSearch();
            if (string.IsNullOrWhiteSpace(key)) throw new InvalidOperationException("需要配置 CurseForge API 密钥");
            string json = await Downloader.CurseForgeImportMetadataAsync(endpoint, key, true, 0, ct).ConfigureAwait(false);
            return Json.Obj(Json.Parse(json)) ?? throw new IOException("CurseForge 返回无效数据");
        }
        private static object ProjectRow(object raw)
        {
            var p = Json.Obj(raw);
            return new {
                id = S(p, "id"), name = S(p, "name"), summary = S(p, "summary"), source = "CurseForge",
                page = "https://www.curseforge.com/minecraft/worlds/" + Uri.EscapeDataString(S(p, "slug")),
                cover = Json.Str(Json.Pick(p, "logo", "thumbnailUrl"), ""),
                downloads = Json.Long(Json.Pick(p, "downloadCount"), 0), updated = S(p, "dateModified"),
                author = Json.Arr(Json.Pick(p, "authors")).Select(a => Json.Str(Json.Pick(a, "name"), "")).FirstOrDefault() ?? "",
                categories = Json.Arr(Json.Pick(p, "categories")).Select(a => Json.Str(Json.Pick(a, "name"), "")).ToArray(),
                versions = Json.Arr(Json.Pick(p, "latestFilesIndexes")).Select(a => Json.Str(Json.Pick(a, "gameVersion"), "")).Distinct().ToArray()
            };
        }
        private static async Task<Dictionary<string, object>> Project(long id, CancellationToken ct)
        {
            var r = await Get("/v1/mods/" + id, ct).ConfigureAwait(false);
            var p = Json.Obj(Json.Pick(r, "data"));
            if (Json.Long(Json.Pick(p, "id"), 0) != id || Json.Long(Json.Pick(p, "gameId"), 0) != 432 ||
                Json.Long(Json.Pick(p, "classId"), 0) != 17) throw new IOException("不是 Minecraft 世界项目");
            return p;
        }
        internal static async Task<object> Search(Dictionary<string, object> body)
        {
            string request = S(body, "request");
            using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(35)))
            {
                if (request.Length > 0) Requests[request] = cts;
                try
                {
                    int.TryParse(S(body, "page"), out int page); page = Math.Max(1, Math.Min(400, page));
                    string q = S(body, "q"), mc = S(body, "mc"), category = S(body, "category"), sort = S(body, "sort");
                    bool originalQuery = S(body, "originalQuery") == "1";
                    string key = string.Join("|", page, q, mc, category, sort, originalQuery);
                    if (Cache.TryGetValue(key, out var hit) && (DateTime.UtcNow - hit.Item1).TotalMinutes < 3) return hit.Item2;
                    int field = sort == "newest" ? 11 : sort == "updated" ? 3 : 6;
                    string url = "/v1/mods/search?gameId=432&classId=17&pageSize=24&index=" + ((page - 1) * 24) +
                        "&sortField=" + field + "&sortOrder=desc";
                    if (q.Length > 0)
                    {
                        string translated = originalQuery ? q : await Task.Run(() => ModNames.SearchEnglish(q, "map"), cts.Token).ConfigureAwait(false);
                        url += "&searchFilter=" + Uri.EscapeDataString(translated.Substring(0, Math.Min(100, translated.Length)));
                    }
                    if (mc.Length > 0) url += "&" + CurseForgeSearch.SearchVersionParameter(mc);
                    if (long.TryParse(category, out long cat) && cat > 0) url += "&categoryId=" + cat;
                    var r = await Get(url, cts.Token).ConfigureAwait(false);
                    var rows = Json.Arr(Json.Pick(r, "data")).Where(p => Json.Long(Json.Pick(p, "classId"), 0) == 17).Select(ProjectRow).ToArray();
                    long total = Json.Long(Json.Pick(r, "pagination", "totalCount"), rows.Length);
                    object result = new { items = rows, total, next = page * 24 < total && page < 400 };
                    if (Cache.Count > 128) Cache.Clear();
                    Cache[key] = Tuple.Create(DateTime.UtcNow, result);
                    return result;
                }
                finally { if (request.Length > 0) Requests.TryRemove(request, out _); }
            }
        }
        internal static object Cancel(Dictionary<string, object> body)
        {
            if (Requests.TryGetValue(S(body, "request"), out var cts)) { try { cts.Cancel(); } catch (ObjectDisposedException) { } }
            return new { ok = true };
        }
        private static async Task<object> Files(long id, int offset, CancellationToken ct, string mc = "")
        {
            string endpoint = "/v1/mods/" + id + "/files?pageSize=50&index=" + offset;
            if (mc.Length > 0) endpoint += "&gameVersion=" + Uri.EscapeDataString(mc);
            var response = await Get(endpoint, ct).ConfigureAwait(false);
            var list = Json.Arr(Json.Pick(response, "data")).Select(raw => new {
                file = CurseForgeSearch.ParsePackVersionFile(raw, id, mc, ""),
                dependencies = Json.Arr(Json.Pick(raw, "dependencies")).Select(d => new {
                    id = Json.Str(Json.Pick(d, "modId"), ""), relation = Json.Long(Json.Pick(d, "relationType"), 0)
                }).ToArray()
            }).Where(x => x.file != null).Select(x => new { id = x.file.Id, name = x.file.Name,
                date = x.file.DatePublished, versions = x.file.GameVersions, dependencies = x.dependencies }).ToArray();
            long total = Json.Long(Json.Pick(response, "pagination", "totalCount"), 0);
            return new { files = list, next = offset + 50 < total && offset + 50 < 10000 };
        }
        internal static async Task<object> MoreFiles(Dictionary<string, object> body)
        {
            long id = Id(S(body, "id"));
            if (!int.TryParse(S(body, "offset"), out int offset) || offset < 0 || offset >= 10000 || offset % 50 != 0)
                throw new IOException("无效文件分页");
            using (var ct = new CancellationTokenSource(TimeSpan.FromSeconds(35)))
            {
                await Project(id, ct.Token).ConfigureAwait(false);
                return await Files(id, offset, ct.Token, S(body, "mc").Trim()).ConfigureAwait(false);
            }
        }
        internal static async Task<object> Detail(Dictionary<string, object> body)
        {
            long id = Id(S(body, "id"));
            string cacheKey = "detail|" + id;
            if (Cache.TryGetValue(cacheKey, out var cached) && (DateTime.UtcNow - cached.Item1).TotalMinutes < 3) return cached.Item2;
            using (var ct = new CancellationTokenSource(TimeSpan.FromSeconds(40)))
            {
                var p = await Project(id, ct.Token).ConfigureAwait(false);
                var desc = await Get("/v1/mods/" + id + "/description", ct.Token).ConfigureAwait(false);
                object files = await Files(id, 0, ct.Token).ConfigureAwait(false);
                object result = new { project = ProjectRow(p), description = Json.Str(Json.Pick(desc, "data"), ""),
                    screenshots = Json.Arr(Json.Pick(p, "screenshots")).Select(x => Json.Str(Json.Pick(x, "url"), "")).Where(x => x.StartsWith("https://")).ToArray(),
                    files, license = "请查看 CurseForge 原始页面的授权说明" };
                if (Cache.Count > 128) Cache.Clear();
                Cache[cacheKey] = Tuple.Create(DateTime.UtcNow, result);
                return result;
            }
        }
        internal static object Targets()
        {
            var settings = Store.LoadSettings();
            return new { items = Store.ListInstalled(settings).Select(v => {
                string id = Json.Str(v["id"]);
                return new { id, name = Json.Str(Json.Pick(v, "name"), id), mc = Json.Str(Json.Pick(v, "mc"), ""), loader = Json.Str(Json.Pick(v, "loader"), ""),
                    path = Path.Combine(Json.Str(Json.Pick(v, "gameRoot"), Store.McDir), "saves"), gameDir = Store.McDir };
            }).ToArray() };
        }
        private static string SaveRoot(string id)
        {
            if (!Store.ListInstalled(Store.LoadSettings()).Any(v => Json.Str(v["id"]) == id)) throw new IOException("目标实例不存在");
            return Path.Combine(GameContent.GetGameRoot(id), "saves");
        }
        internal static int TargetDataVersion(string id)
        {
            try
            {
                var settings = Store.LoadSettings();
                var v = Store.ListInstalled(settings).FirstOrDefault(x => Json.Str(x["id"]) == id);
                string mc = Json.Str(Json.Pick(v, "mc"), "");
                foreach (string name in new[] { id, mc }.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct())
                {
                    if (name != Path.GetFileName(name)) continue;
                    string jar = Path.Combine(Store.VersionsDir(settings), name, name + ".jar");
                    if (!File.Exists(jar)) continue;
                    using (var zip = ZipFile.OpenRead(jar))
                    {
                        var entry = zip.GetEntry("version.json");
                        if (entry == null || entry.Length > 1024 * 1024) continue;
                        using (var reader = new StreamReader(entry.Open()))
                        {
                            long n = Json.Long(Json.Pick(Json.Parse(reader.ReadToEnd()), "world_version"), -1);
                            if (n >= 0 && n <= int.MaxValue) return (int)n;
                        }
                    }
                }
            }
            catch { }
            return -1;
        }
        internal static object Start(Dictionary<string, object> body, bool local)
        {
            string target = S(body, "target"), output = S(body, "output"), title = local ? Path.GetFileName(S(body, "path")) : "CurseForge 地图";
            string folder = !local && !string.IsNullOrWhiteSpace(S(body, "savePath"))
                ? Api.NormalizeResourceSaveFolder(S(body, "savePath")) : null;
            if (folder != null && (target.Length > 0 || output.Length > 0)) throw new IOException("请只选择一种地图下载方式");
            string saves = target.Length > 0 ? SaveRoot(target) : null;
            if (local && (saves == null || !File.Exists(S(body, "path")))) throw new IOException("请选择本地地图和目标实例");
            if (!local && saves == null && folder == null && string.IsNullOrWhiteSpace(output)) throw new IOException("请选择安装或保存位置");
            bool rename = Json.Bool(Json.Pick(body, "rename"), false);
            string project = local ? "" : S(body, "id"), file = local ? "" : S(body, "file"), path = S(body, "path");
            if (!local) { Id(project); Id(file); }
            _ = Tasks.Run("install", title, async tick => {
                string temp = Path.Combine(Path.GetTempPath(), "PEL-map-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(temp);
                var job = new JavaProgressJob(title, tick);
                try
                {
                    using (Tasks.Token.Register(job.Cancel))
                    {
                        string archive = path;
                        if (!local)
                        {
                            long pid = Id(project), fid = Id(file);
                            var projectData = await Project(pid, Tasks.Token).ConfigureAwait(false);
                            if (!Json.Bool(Json.Pick(projectData, "allowModDistribution"), false))
                                throw new IOException("作者未允许第三方下载，请访问原始页面");
                            var r = await Get("/v1/mods/" + pid + "/files/" + fid, Tasks.Token).ConfigureAwait(false);
                            var raw = Json.Pick(r, "data");
                            var version = CurseForgeSearch.ParsePackVersionFile(raw, pid, "", "");
                            if (version == null || version.Id != file) throw new IOException("地图文件不可用或不是 ZIP");
                            var f = version.PrimaryFile();
                            // 文件名来自已核验的 CurseForge ZIP 元数据，不使用界面上的展示名称。
                            if (folder != null) output = Path.Combine(folder, f.Filename);
                            string url = f.Url;
                            if (string.IsNullOrWhiteSpace(url)) throw new IOException("作者未允许直接下载，请访问原始页面");
                            Downloader.ValidateCurseForgeUrl(url);
                            archive = Path.Combine(temp, f.Filename);
                            await Downloader.DownloadFileAsync(new[] { url }, archive, f.Sha1, f.Size, job, true, null, cancellationToken: Tasks.Token).ConfigureAwait(false);
                        }
                        Tasks.ThrowIfCancelled();
                        if (saves != null) MapInstaller.Install(archive, saves, rename, Tasks.Token,
                            phase => tick(new InstallProgress { Phase = phase }), TargetDataVersion(target), Json.Bool(Json.Pick(body, "allowNewer"), false),
                            (done, total) => tick(new InstallProgress { Phase = "解压并校验地图", Bytes = done, TotalBytes = total,
                                ByteTotalExact = true, OverallPercent = total > 0 ? 90 + 9.0 * done / total : 90 }));
                        else
                        {
                            if (!Path.IsPathRooted(output) || File.Exists(output)) throw new IOException("保存路径无效或文件已存在");
                            // Validate before exporting, without touching any existing save.
                            string validation = Path.Combine(temp, "validation");
                            MapInstaller.Install(archive, validation, false, Tasks.Token);
                            string partial = output + ".pel-" + Guid.NewGuid().ToString("N") + ".tmp";
                            try
                            {
                                using (var input = File.OpenRead(archive))
                                using (var dest = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                                {
                                    byte[] buffer = new byte[81920]; int n;
                                    while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
                                    { Tasks.ThrowIfCancelled(); dest.Write(buffer, 0, n); }
                                }
                                Tasks.ThrowIfCancelled();
                                File.Move(partial, output);
                            }
                            finally { try { if (File.Exists(partial)) File.Delete(partial); } catch { } }
                        }
                        return new Dictionary<string, object> { { "target", target } };
                    }
                }
                finally { try { Directory.Delete(temp, true); } catch { } }
            });
            return new { started = true };
        }
    }
}
