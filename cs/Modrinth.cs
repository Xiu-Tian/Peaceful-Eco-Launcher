using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Geode.Core
{
    /// <summary>Modrinth 搜索到的一个项目。</summary>
    public class ModrinthHit
    {
        public string Id = "";
        public string Slug = "";
        public string Title = "";
        public string TitleChinese = "";
        public bool ReferenceOnly;
        public string Source = "Modrinth";
        public string ProjectUrl = "";
        public string Description = "";
        public string Author = "";
        public string IconUrl = "";
        public string ProjectType = "mod";
        public long Downloads;
        public long CombinedDownloads;
        public bool HasCombinedDownloads;
        public string AlternateId = "";
        public string AlternateSource = "";
        public string AlternateProjectUrl = "";
        public long Followers;
        public string Published = "", Updated = "";
        public List<string> Categories = new List<string>();
        public List<string> GameVersions = new List<string>();

        // Provider merging modifies hit identities. Keep cached results detached from callers.
        internal ModrinthHit CloneForSearch()
        {
            var copy = (ModrinthHit)MemberwiseClone();
            copy.Categories = new List<string>(Categories);
            copy.GameVersions = new List<string>(GameVersions);
            return copy;
        }

        public override string ToString() { return Title; }
    }

    /// <summary>Modrinth 搜索结果，包含当前页命中和精确总数。</summary>
    public class ModrinthSearchResult
    {
        public List<ModrinthHit> Hits = new List<ModrinthHit>();
        public long TotalHits;
    }

    /// <summary>项目详情（比搜索结果多：图标、可用的游戏版本与加载器）。</summary>
    public class ModrinthProject
    {
        public string Id = "";
        public string Slug = "";
        public string Title = "";
        public string Description = "";
        public string IconUrl = "";
        public string ProjectType = "mod";
        public long Downloads;
        public long Followers;
        public string Published = "", Updated = "";
        public List<string> Categories = new List<string>();
        public List<string> GameVersions = new List<string>();
        public List<string> Loaders = new List<string>();

        public override string ToString() { return Title; }
    }

    public class ModrinthFile
    {
        public string Url = "";
        // Only set when another catalog exposes the exact same SHA-1-verified file.
        public string PreferredUrl = "";
        public string Filename = "";
        public string Sha1 = "";
        public bool Primary;
        public long Size;

        public List<string> DownloadUrls()
        {
            var urls = new List<string>();
            if (!string.IsNullOrWhiteSpace(PreferredUrl)) urls.Add(PreferredUrl);
            if (!string.IsNullOrWhiteSpace(Url) && !urls.Contains(Url, StringComparer.OrdinalIgnoreCase)) urls.Add(Url);
            return urls;
        }
    }

    /// <summary>版本的一条前置依赖。</summary>
    public class ModrinthDependency
    {
        public string ProjectId = "";
        public string VersionId = "";
        public string Type = "";   // required / optional / incompatible / embedded
    }

    public class ModrinthVersion
    {
        public string Id = "";
        public string ProjectId = "";
        public string Name = "";
        public string VersionNumber = "";
        public string VersionType = "release";
        public string DatePublished = "";
        public List<string> GameVersions = new List<string>();
        public List<string> Loaders = new List<string>();
        public List<ModrinthFile> Files = new List<ModrinthFile>();
        public List<ModrinthDependency> Dependencies = new List<ModrinthDependency>();

        /// <summary>首选下载文件（没有标记就取第一个）。</summary>
        public ModrinthFile PrimaryFile()
        {
            foreach (ModrinthFile f in Files) if (f.Primary) return f;
            return Files.Count > 0 ? Files[0] : null;
        }

        /// <summary>必需前置的项目 id。</summary>
        public List<string> RequiredProjects()
        {
            var list = new List<string>();
            foreach (ModrinthDependency d in Dependencies)
                if (d.Type == "required" && !string.IsNullOrEmpty(d.ProjectId) && !list.Contains(d.ProjectId))
                    list.Add(d.ProjectId);
            return list;
        }

        public override string ToString()
        {
            string name = string.IsNullOrEmpty(VersionNumber) ? Name : VersionNumber;
            return string.IsNullOrEmpty(name) ? Id : name;
        }
    }

    public sealed class ModrinthResolvedDependency
    {
        public string Source = "Modrinth";
        public string ProjectId = "";
        public string Slug = "";
        public string Title = "";
        public string VersionId = "";
        public string VersionNumber = "";
        public string VersionType = "";
        public string FileName = "";
        public string Url = "";
        public string Sha1 = "";
        public long Size;
        public ModrinthVersion Version;
    }

    public sealed class ModrinthDependencyIssue
    {
        public string ProjectId = "";
        public string Title = "";
        public string Reason = "";
    }

    public sealed class ModrinthDependencyResolution
    {
        public string GameVersion = "";
        public string Loader = "";
        public bool SkippedFabricApi;
        public List<ModrinthResolvedDependency> Items = new List<ModrinthResolvedDependency>();
        public List<ModrinthDependencyIssue> Issues = new List<ModrinthDependencyIssue>();
        public bool CanAdd { get { return Items.Count > 0 && Issues.Count == 0; } }
    }

    public sealed class ModrinthModInstallItem
    {
        internal string VerifiedCurseForgeLocalPath = "";
        internal Action<string> VerifyStaged;
        internal bool IsDependency;
        public string ProjectId = "";
        public string Slug = "";
        public string Title = "";
        public ModrinthVersion Version;
    }

    public sealed class ModrinthInstalledMod
    {
        internal bool ReusedInstalledVersion;
        internal bool SkippedExistingModId;
        public string ProjectId = "";
        public string VersionId = "";
        public string Name = "";
        public string FileName = "";
        public string Sha1 = "";
        public long Size;
        public string Path = "";
    }

    /// <summary>
    /// Modrinth 开放接口（https://docs.modrinth.com/api）。
    /// </summary>
    public static class Modrinth
    {
        public const string BaseUrl = "https://api.modrinth.com/v2";
        private const string FabricApiProjectId = "P7dR8mSH";
        // Fabric API is intentionally not auto-downloaded solely because a
        // project's metadata declares it; users can still install it explicitly.
        internal static bool IsFabricApiDependency(string projectId, string loader)
        {
            return string.Equals(loader, "fabric", StringComparison.OrdinalIgnoreCase)
                && string.Equals(projectId, FabricApiProjectId, StringComparison.OrdinalIgnoreCase);
        }
        private sealed class SearchCacheEntry
        {
            public DateTime At;
            public ModrinthSearchResult Result;
        }
        private static readonly ConcurrentDictionary<string, SearchCacheEntry> SearchCache =
            new ConcurrentDictionary<string, SearchCacheEntry>(StringComparer.Ordinal);
        private sealed class ProjectCacheEntry
        {
            public DateTime At;
            public ModrinthProject Project;
        }
        private sealed class VersionsCacheEntry
        {
            public DateTime At;
            public List<ModrinthVersion> Versions;
        }
        private static readonly ConcurrentDictionary<string, ProjectCacheEntry> ProjectCache =
            new ConcurrentDictionary<string, ProjectCacheEntry>(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, VersionsCacheEntry> VersionsCache =
            new ConcurrentDictionary<string, VersionsCacheEntry>(StringComparer.OrdinalIgnoreCase);

        /// <summary>分类下标 → 项目类型。顺序要和页面上的标签一致。</summary>
        public static string ProjectTypeOf(int categoryIndex)
        {
            switch (categoryIndex)
            {
                case 1: return "shader";
                case 2: return "resourcepack";
                case 3: return "datapack";
                case 4: return "plugin";
                case 5: return "modpack";
                default: return "mod";
            }
        }

        /// <summary>分类 → 游戏目录下的子文件夹。</summary>
        public static string FolderOf(string projectType)
        {
            switch (projectType)
            {
                case "shader": return "shaderpacks";
                case "resourcepack": return "resourcepacks";
                case "datapack": return "datapacks";
                case "plugin": return "plugins";
                case "modpack": return "modpacks";
                default: return "mods";
            }
        }

        /// <summary>该类型是否需要按加载器过滤。</summary>
        public static bool NeedsLoader(string projectType)
        {
            return projectType == "mod" || projectType == "modpack" || projectType == "plugin";
        }

        public static ModrinthSearchResult Search(string query, string projectType, string gameVersion,
            string loader, int limit, int offset, string index = "relevance", string modCategory = "", int timeoutMs = 0)
        {
            string cacheKey = string.Join("|", query ?? "", projectType ?? "", gameVersion ?? "", loader ?? "",
                limit, offset, index ?? "relevance", modCategory ?? "");
            SearchCacheEntry cached;
            if (SearchCache.TryGetValue(cacheKey, out cached)
                && (DateTime.UtcNow - cached.At).TotalSeconds < 45)
                return new ModrinthSearchResult { Hits = cached.Result.Hits.Select(hit => hit.CloneForSearch()).ToList(), TotalHits = cached.Result.TotalHits };

            var facets = new List<string>();
            if (!string.IsNullOrEmpty(projectType)) facets.Add("[\"project_type:" + projectType + "\"]");
            if (!string.IsNullOrEmpty(gameVersion)) facets.Add("[\"versions:" + gameVersion + "\"]");
            if (!string.IsNullOrEmpty(loader)) facets.Add("[\"categories:" + loader + "\"]");
            string[] categoryTags = Pel.ResourceModCategory.ModrinthTags(modCategory);
            if (categoryTags.Length > 0)
                facets.Add("[\"categories:" + string.Join("\",\"categories:", categoryTags) + "\"]");

            string url = BaseUrl + "/search?query=" + Uri.EscapeDataString(query ?? string.Empty)
                + "&limit=" + limit + "&offset=" + offset + "&index=" + Uri.EscapeDataString(index ?? "relevance");
            if (facets.Count > 0)
                url += "&facets=" + Uri.EscapeDataString("[" + string.Join(",", facets.ToArray()) + "]");

            HttpApi.Response resp = timeoutMs > 0 ? HttpApi.GetWithTimeout(url, timeoutMs) : HttpApi.Get(url, null);
            if (resp == null) throw new TimeoutException("Modrinth 搜索超时");
            if (resp.Json == null) throw new Exception("Modrinth 搜索失败（HTTP " + resp.Status + "）");
            var root = Json.AsObject(resp.Json);
            if (root == null) throw new Exception("Modrinth 返回数据异常");
            if (Json.Has(root, "error"))
                throw new Exception("Modrinth 返回错误：" + Json.Str(root, "error"));
            var hits = ParseHits(Json.Arr(root, "hits"));
            long total = Json.Long(root, "total_hits", hits.Count);
            var result = new ModrinthSearchResult { Hits = hits, TotalHits = total };
            if (SearchCache.Count > 256) SearchCache.Clear();
            SearchCache[cacheKey] = new SearchCacheEntry { At = DateTime.UtcNow, Result = result };
            return new ModrinthSearchResult { Hits = hits.Select(hit => hit.CloneForSearch()).ToList(), TotalHits = total };
        }

        private static List<ModrinthHit> ParseHits(List<object> arr)
        {
            var list = new List<ModrinthHit>();
            if (arr == null) return list;
            foreach (object item in arr)
            {
                var d = Json.AsObject(item);
                if (d == null) continue;
                var hit = new ModrinthHit
                {
                    Id = Json.Str(d, "project_id"),
                    Slug = Json.Str(d, "slug"),
                    Title = Json.Str(d, "title"),
                    Description = Json.Str(d, "description"),
                    Author = Json.Str(d, "author"),
                    IconUrl = Json.Str(d, "icon_url"),
                    ProjectType = Json.Str(d, "project_type", "mod"),
                    Downloads = Json.Long(d, "downloads", 0), Followers = Json.Long(d, "followers", 0),
                    Published = Json.Str(d, "published"), Updated = Json.Str(d, "updated")
                };
                AddStrings(hit.Categories, Json.Arr(d, "categories"));
                AddStrings(hit.GameVersions, Json.Arr(d, "versions"));
                if (string.IsNullOrEmpty(hit.Id)) hit.Id = hit.Slug;
                if (!string.IsNullOrEmpty(hit.Title)) list.Add(hit);
            }
            return list;
        }

        /// <summary>按本地文件 SHA1 查 Modrinth 版本，用于模组管理里的资源中心匹配。</summary>
        public static Dictionary<string, object> VersionFile(string sha1)
        {
            if (string.IsNullOrEmpty(sha1)) return null;
            try
            {
                HttpApi.Response resp = HttpApi.Get(BaseUrl + "/version_file/" + Uri.EscapeDataString(sha1) + "?algorithm=sha1", null);
                return resp.Json != null ? Json.AsObject(resp.Json) : null;
            }
            catch { return null; }
        }

        /// <summary>取单个项目详情。</summary>
        public static ModrinthProject Project(string projectId)
        {
            if (string.IsNullOrEmpty(projectId)) return null;
            ProjectCacheEntry cached;
            if (ProjectCache.TryGetValue(projectId, out cached)
                && (DateTime.UtcNow - cached.At).TotalMinutes < 3)
                return CloneProject(cached.Project);
            HttpApi.Response resp = HttpApi.Get(BaseUrl + "/project/" + Uri.EscapeDataString(projectId), null);
            var d = resp.Json != null ? Json.AsObject(resp.Json) : null;
            if (d == null) return null;
            var p = new ModrinthProject
            {
                Id = Json.Str(d, "id"),
                Slug = Json.Str(d, "slug"),
                Title = Json.Str(d, "title"),
                Description = Json.Str(d, "description"),
                IconUrl = Json.Str(d, "icon_url"),
                ProjectType = Json.Str(d, "project_type", "mod"),
                Downloads = Json.Long(d, "downloads", 0), Followers = Json.Long(d, "followers", 0),
                    Published = Json.Str(d, "published"), Updated = Json.Str(d, "updated")
            };
            AddStrings(p.Categories, Json.Arr(d, "categories"));
            AddStrings(p.GameVersions, Json.Arr(d, "game_versions"));
            AddStrings(p.Loaders, Json.Arr(d, "loaders"));
            if (ProjectCache.Count > 512) ProjectCache.Clear();
            ProjectCache[projectId] = new ProjectCacheEntry { At = DateTime.UtcNow, Project = p };
            return CloneProject(p);
        }

        private static ModrinthProject CloneProject(ModrinthProject source)
        {
            if (source == null) return null;
            var copy = new ModrinthProject
            {
                Id = source.Id, Slug = source.Slug, Title = source.Title, Description = source.Description,
                IconUrl = source.IconUrl, ProjectType = source.ProjectType, Downloads = source.Downloads,
                Followers = source.Followers, Published = source.Published, Updated = source.Updated,
            };
            copy.Categories.AddRange(source.Categories);
            copy.GameVersions.AddRange(source.GameVersions);
            copy.Loaders.AddRange(source.Loaders);
            return copy;
        }

        /// <summary>批量取项目（把前置 id 变成名字用）。</summary>
        public static Dictionary<string, ModrinthProject> Projects(IList<string> ids)
        {
            var map = new Dictionary<string, ModrinthProject>(StringComparer.OrdinalIgnoreCase);
            if (ids == null || ids.Count == 0) return map;

            var sb = new StringBuilder("[");
            for (int i = 0; i < ids.Count; i++)
            {
                if (i > 0) sb.Append(",");
                sb.Append("\"").Append(ids[i]).Append("\"");
            }
            sb.Append("]");

            HttpApi.Response resp = HttpApi.Get(BaseUrl + "/projects?ids=" + Uri.EscapeDataString(sb.ToString()), null);
            List<object> arr = string.IsNullOrEmpty(resp.Body) ? null : Json.AsArray(Json.Parse(resp.Body));
            if (arr == null) return map;
            foreach (object item in arr)
            {
                var d = Json.AsObject(item);
                if (d == null) continue;
                var p = new ModrinthProject
                {
                    Id = Json.Str(d, "id"),
                    Slug = Json.Str(d, "slug"),
                    Title = Json.Str(d, "title"),
                    Description = Json.Str(d, "description"),
                    IconUrl = Json.Str(d, "icon_url"),
                    ProjectType = Json.Str(d, "project_type", "mod"),
                    Downloads = Json.Long(d, "downloads", 0), Followers = Json.Long(d, "followers", 0),
                    Published = Json.Str(d, "published"), Updated = Json.Str(d, "updated")
                };
                AddStrings(p.Categories, Json.Arr(d, "categories"));
                AddStrings(p.GameVersions, Json.Arr(d, "game_versions"));
                AddStrings(p.Loaders, Json.Arr(d, "loaders"));
                if (!string.IsNullOrEmpty(p.Id)) map[p.Id] = p;
                if (!string.IsNullOrEmpty(p.Slug)) map[p.Slug] = p;
            }
            return map;
        }

        /// <summary>Filters a small batch of known projects in one search request.</summary>
        public static HashSet<string> CompatibleProjectIds(IList<string> projectIds, string gameVersion, string loader)
        {
            var compatible = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (projectIds == null || projectIds.Count == 0) return compatible;
            List<string> ids = projectIds.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (string.IsNullOrWhiteSpace(gameVersion) && string.IsNullOrWhiteSpace(loader))
            {
                foreach (string id in ids) compatible.Add(id);
                return compatible;
            }

            var facets = new List<string>();
            facets.Add("[\"project_id:" + string.Join("\",\"project_id:", ids.Select(EscapeFacetValue)) + "\"]");
            if (!string.IsNullOrWhiteSpace(gameVersion)) facets.Add("[\"versions:" + EscapeFacetValue(gameVersion) + "\"]");
            if (!string.IsNullOrWhiteSpace(loader)) facets.Add("[\"categories:" + EscapeFacetValue(loader) + "\"]");
            string url = BaseUrl + "/search?query=&limit=" + Math.Max(1, Math.Min(100, ids.Count))
                + "&index=relevance&facets=" + Uri.EscapeDataString("[" + string.Join(",", facets) + "]");
            HttpApi.Response resp = HttpApi.Get(url, null);
            if (!resp.Ok || string.IsNullOrEmpty(resp.Body)) return compatible;
            Dictionary<string, object> root = resp.Json ?? Json.AsObject(Json.Parse(resp.Body));
            foreach (object hit in Json.Arr(root, "hits"))
            {
                Dictionary<string, object> hitData = Json.AsObject(hit);
                string id = Json.Str(hitData, "project_id", "");
                if (!string.IsNullOrWhiteSpace(id)) compatible.Add(id);
            }
            return compatible;
        }

        private static string EscapeFacetValue(string value)
        {
            return (value ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"");
        }

        /// <summary>列出项目的版本，可按游戏版本 / 加载器过滤。</summary>
        public static List<ModrinthVersion> Versions(string projectId, string gameVersion, string loader)
        {
            if (string.IsNullOrEmpty(projectId)) return new List<ModrinthVersion>();
            string cacheKey = projectId + "|" + (gameVersion ?? "") + "|" + (loader ?? "");
            VersionsCacheEntry cached;
            if (VersionsCache.TryGetValue(cacheKey, out cached)
                && (DateTime.UtcNow - cached.At).TotalMinutes < 3)
                return CloneVersions(cached.Versions);
            string url = BaseUrl + "/project/" + Uri.EscapeDataString(projectId) + "/version";
            var q = new List<string> { "include_changelog=false" };
            if (!string.IsNullOrEmpty(gameVersion))
                q.Add("game_versions=" + Uri.EscapeDataString("[\"" + gameVersion + "\"]"));
            if (!string.IsNullOrEmpty(loader))
                q.Add("loaders=" + Uri.EscapeDataString("[\"" + loader + "\"]"));
            if (q.Count > 0) url += "?" + string.Join("&", q.ToArray());

            HttpApi.Response resp = HttpApi.Get(url, null);
            // 这个接口返回 JSON 数组，Response.Json 只装对象，所以用 Body 解析
            if (!resp.Ok || string.IsNullOrEmpty(resp.Body))
                throw new Exception("获取版本失败（HTTP " + resp.Status + "）");

            var list = new List<ModrinthVersion>();
            List<object> arr = Json.AsArray(Json.Parse(resp.Body));
            if (arr == null) return list;
            foreach (object item in arr)
            {
                var v = ParseVersion(Json.AsObject(item));
                if (v != null && v.Files.Count > 0) list.Add(v);
            }
            if (VersionsCache.Count > 512) VersionsCache.Clear();
            VersionsCache[cacheKey] = new VersionsCacheEntry { At = DateTime.UtcNow, Versions = list };
            return CloneVersions(list);
        }

        private static List<ModrinthVersion> CloneVersions(IList<ModrinthVersion> source)
        {
            var copies = new List<ModrinthVersion>();
            if (source == null) return copies;
            foreach (ModrinthVersion v in source)
            {
                var copy = new ModrinthVersion
                {
                    Id = v.Id, ProjectId = v.ProjectId, Name = v.Name, VersionNumber = v.VersionNumber,
                    VersionType = v.VersionType, DatePublished = v.DatePublished,
                };
                copy.GameVersions.AddRange(v.GameVersions);
                copy.Loaders.AddRange(v.Loaders);
                foreach (ModrinthFile f in v.Files)
                    copy.Files.Add(new ModrinthFile { Url = f.Url, Filename = f.Filename, Sha1 = f.Sha1, Primary = f.Primary, Size = f.Size });
                foreach (ModrinthDependency d in v.Dependencies)
                    copy.Dependencies.Add(new ModrinthDependency { ProjectId = d.ProjectId, VersionId = d.VersionId, Type = d.Type });
                copies.Add(copy);
            }
            return copies;
        }

        /// <summary>按 Modrinth 的精确版本 ID 获取版本元数据。</summary>
        public static ModrinthVersion VersionById(string versionId)
        {
            if (string.IsNullOrWhiteSpace(versionId)) throw new Exception("缺少 Modrinth 版本 ID");
            HttpApi.Response resp = HttpApi.Get(BaseUrl + "/version/" + Uri.EscapeDataString(versionId), null);
            if (!resp.Ok || string.IsNullOrEmpty(resp.Body))
                throw new Exception("读取 Modrinth 版本失败（HTTP " + resp.Status + "）");
            var data = resp.Json ?? Json.AsObject(Json.Parse(resp.Body));
            ModrinthVersion version = ParseVersion(data);
            if (version == null || string.IsNullOrEmpty(version.Id)) throw new Exception("Modrinth 版本数据格式无效");
            return version;
        }

        private static ModrinthVersion ParseVersion(Dictionary<string, object> data)
        {
            if (data == null) return null;
            var version = new ModrinthVersion
            {
                Id = Json.Str(data, "id"),
                ProjectId = Json.Str(data, "project_id"),
                Name = Json.Str(data, "name"),
                VersionNumber = Json.Str(data, "version_number"),
                VersionType = Json.Str(data, "version_type", "release"),
                DatePublished = Json.Str(data, "date_published"),
            };
            AddStrings(version.GameVersions, Json.Arr(data, "game_versions"));
            AddStrings(version.Loaders, Json.Arr(data, "loaders"));
            List<object> files = Json.Arr(data, "files");
            if (files != null)
                foreach (object rawFile in files)
                {
                    var fileData = Json.AsObject(rawFile);
                    if (fileData == null) continue;
                    var hashes = Json.AsObject(fileData.ContainsKey("hashes") ? fileData["hashes"] : null);
                    version.Files.Add(new ModrinthFile
                    {
                        Url = Json.Str(fileData, "url"), Filename = Json.Str(fileData, "filename"),
                        Sha1 = hashes == null ? "" : Json.Str(hashes, "sha1"),
                        Primary = Json.Bool(fileData, "primary", false), Size = Json.Long(fileData, "size", 0),
                    });
                }
            List<object> dependencies = Json.Arr(data, "dependencies");
            if (dependencies != null)
                foreach (object rawDependency in dependencies)
                {
                    var dependencyData = Json.AsObject(rawDependency);
                    if (dependencyData == null) continue;
                    version.Dependencies.Add(new ModrinthDependency
                    {
                        ProjectId = Json.Str(dependencyData, "project_id"),
                        VersionId = Json.Str(dependencyData, "version_id"),
                        Type = Json.Str(dependencyData, "dependency_type", ""),
                    });
                }
            return version;
        }

        /// <summary>
        /// 按某个确切模组文件的必需依赖递归解析；任何版本都必须同时声明目标 MC 与加载器。
        /// </summary>
        public static ModrinthDependencyResolution ResolveRequiredDependencies(string projectId,
            string versionId, string gameVersion, string loader)
        {
            if (string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(versionId)
                || string.IsNullOrWhiteSpace(gameVersion) || string.IsNullOrWhiteSpace(loader))
                throw new Exception("缺少依赖检测所需的模组版本、Minecraft 版本或加载器");
            ModrinthVersion main = VersionById(versionId);
            if (!string.Equals(main.ProjectId, projectId, StringComparison.OrdinalIgnoreCase))
                throw new Exception("所选模组文件与资源项目不匹配，无法安全检测前置");
            if (!Supports(main, gameVersion, loader))
                throw new Exception("所选模组文件不支持目标 Minecraft 版本和加载器");
            if (string.Equals(loader, "fabric", StringComparison.OrdinalIgnoreCase))
                return Pel.ModCart.ResolveFabricModrinthDependencies(main, gameVersion);

            var result = new ModrinthDependencyResolution { GameVersion = gameVersion, Loader = loader };
            var selected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            selected[projectId] = versionId;
            var titles = new Dictionary<string, ModrinthProject>(StringComparer.OrdinalIgnoreCase);
            foreach (ModrinthDependency dependency in main.Dependencies)
                if (string.Equals(dependency.Type, "required", StringComparison.OrdinalIgnoreCase))
                    ResolveDependencyNode(dependency, gameVersion, loader, result, selected, titles);
            return result;
        }

        private static void ResolveDependencyNode(ModrinthDependency dependency, string gameVersion, string loader,
            ModrinthDependencyResolution result, Dictionary<string, string> selected,
            Dictionary<string, ModrinthProject> titles)
        {
            ModrinthVersion version = null;
            string projectId = dependency.ProjectId ?? "";
            string title = projectId;
            try
            {
                // Avoid even querying a latest Fabric API version when it is only
                // present as a declared dependency. An explicit cart/root choice
                // still downloads normally.
                if (string.IsNullOrEmpty(dependency.VersionId) && IsFabricApiDependency(projectId, loader))
                {
                    result.SkippedFabricApi = true;
                    return;
                }
                if (!string.IsNullOrEmpty(dependency.VersionId))
                {
                    version = VersionById(dependency.VersionId);
                    if (!string.IsNullOrEmpty(projectId)
                        && !string.Equals(projectId, version.ProjectId, StringComparison.OrdinalIgnoreCase))
                        throw new Exception("指定的依赖版本不属于所需项目");
                    if (string.IsNullOrEmpty(projectId)) projectId = version.ProjectId;
                }
                else
                {
                    if (string.IsNullOrEmpty(projectId)) throw new Exception("Modrinth 未提供依赖项目 ID 或具体版本 ID");
                    List<ModrinthVersion> candidates = Versions(projectId, gameVersion, loader)
                        .Where(v => Supports(v, gameVersion, loader) && v.PrimaryFile() != null
                            && !string.IsNullOrEmpty(v.PrimaryFile().Url))
                        .OrderBy(v => string.Equals(v.VersionType, "release", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                        .ThenByDescending(v => v.DatePublished, StringComparer.Ordinal)
                        .ToList();
                    version = candidates.FirstOrDefault();
                    if (version == null) throw new Exception("没有找到同时兼容 " + gameVersion + " / " + loader + " 的依赖文件");
                }
                if (string.IsNullOrEmpty(projectId)) throw new Exception("依赖版本没有关联项目 ID");
                if (IsFabricApiDependency(projectId, loader))
                {
                    result.SkippedFabricApi = true;
                    return;
                }
                if (!Supports(version, gameVersion, loader))
                    throw new Exception("指定的依赖文件不兼容 " + gameVersion + " / " + loader);
                ModrinthFile file = version.PrimaryFile();
                if (file == null || string.IsNullOrWhiteSpace(file.Url) || string.IsNullOrWhiteSpace(file.Filename))
                    throw new Exception("兼容版本没有可下载的主文件");

                string previous;
                if (selected.TryGetValue(projectId, out previous))
                {
                    if (!string.Equals(previous, version.Id, StringComparison.OrdinalIgnoreCase))
                        result.Issues.Add(new ModrinthDependencyIssue { ProjectId = projectId, Title = title,
                            Reason = "不同前置链要求了该模组的不同版本，无法安全合并" });
                    return;
                }
                selected[projectId] = version.Id;

                ModrinthProject project = null;
                if (!titles.TryGetValue(projectId, out project))
                {
                    try { project = Project(projectId); } catch { project = null; }
                    titles[projectId] = project;
                }
                if (project == null)
                    throw new Exception("无法读取依赖项目信息，无法确认它是可安装的模组");
                if (project != null)
                {
                    title = string.IsNullOrEmpty(project.Title) ? projectId : project.Title;
                    if (!string.Equals(project.ProjectType, "mod", StringComparison.OrdinalIgnoreCase))
                    {
                        result.Issues.Add(new ModrinthDependencyIssue { ProjectId = projectId, Title = title,
                            Reason = "依赖项目不是可安装的模组" });
                        return;
                    }
                }

                foreach (ModrinthDependency child in version.Dependencies)
                    if (string.Equals(child.Type, "required", StringComparison.OrdinalIgnoreCase))
                        ResolveDependencyNode(child, gameVersion, loader, result, selected, titles);

                result.Items.Add(new ModrinthResolvedDependency
                {
                    ProjectId = projectId, Slug = project == null ? "" : project.Slug, Title = title,
                    VersionId = version.Id, VersionNumber = string.IsNullOrEmpty(version.VersionNumber) ? version.Name : version.VersionNumber,
                    VersionType = version.VersionType, FileName = file.Filename, Url = file.Url, Sha1 = file.Sha1, Size = file.Size,
                    Version = version,
                });
            }
            catch (Exception ex)
            {
                if (string.IsNullOrEmpty(title)) title = string.IsNullOrEmpty(projectId) ? "未知前置" : projectId;
                result.Issues.Add(new ModrinthDependencyIssue { ProjectId = projectId, Title = title, Reason = ex.Message });
            }
        }

        private static bool Supports(ModrinthVersion version, string gameVersion, string loader)
        {
            return version != null
                && version.GameVersions.Contains(gameVersion, StringComparer.OrdinalIgnoreCase)
                && version.Loaders.Contains(loader, StringComparer.OrdinalIgnoreCase);
        }

        private static void AddStrings(List<string> target, List<object> src)
        {
            if (src == null) return;
            foreach (object o in src)
            {
                string s = Convert.ToString(o);
                if (!string.IsNullOrEmpty(s)) target.Add(s);
            }
        }

        /// <summary>下载某个版本；整合包走专门安装。</summary>
        public static string Install(string gameDir, string projectType, ModrinthVersion version, Job job, string installName = null)
        {
            ModrinthFile file = version.PrimaryFile();
            if (file == null || string.IsNullOrEmpty(file.Url))
                throw new Exception("这个版本没有可下载的文件");

            if (projectType == "modpack")
                return ModpackInstaller.Install(file, version, job, installName);

            return InstallIntoFolder(Path.Combine(gameDir, FolderOf(projectType)), version, job);
        }

        /// <summary>把版本文件下载到指定文件夹（界面上让用户自己选目录时用）。</summary>
        public static string InstallIntoFolder(string folder, ModrinthVersion version, Job job)
        {
            ModrinthFile file = version.PrimaryFile();
            if (file == null || string.IsNullOrEmpty(file.Url))
                throw new Exception("这个版本没有可下载的文件");
            if (string.IsNullOrEmpty(folder)) throw new Exception("没有指定保存位置");

            U.EnsureDir(folder);
            string dest = Path.Combine(folder, SanitizeFileName(file.Filename));
            Log.Info("正在下载资源：" + file.Filename + " → " + folder);

            if (job != null) job.BeginPhase("下载资源 " + file.Filename, 1, file.Size > 0 ? file.Size : 0);
            Downloader.DownloadFile(file.DownloadUrls(), dest, file.Sha1,
                file.Size > 0 ? file.Size : -1, job, true, null);
            if (!File.Exists(dest)) throw new Exception("下载失败：文件没有保存下来");
            return dest;
        }

        private sealed class ModrinthBatchPlan
        {
            public ModrinthModInstallItem Item;
            public ModrinthFile File;
            public string Identity;
            public string FinalPath;
            public string StagePath;
            public bool AlreadyInstalled;
            public bool DependencyOnly;
            public bool ReusedInstalledVersion;
            public bool SkippedExistingModId;
        }

        /// <summary>
        /// 原子式安装一组普通模组文件：先下载到 mods 内的临时目录，全部完成后再提交；不覆盖已有文件。
        /// </summary>
        public static List<ModrinthInstalledMod> InstallMods(string gameDir,
            IList<ModrinthModInstallItem> items, Job job, string loader = "", Action beforeCommit = null,
            string minecraftVersion = "", string loaderVersion = "")
        {
            if (string.IsNullOrWhiteSpace(gameDir)) throw new Exception("没有指定目标游戏目录");
            if (items == null || items.Count == 0) throw new Exception("没有待安装的模组文件");
            string modsDir = Path.Combine(gameDir, "mods");
            bool fabric = string.Equals(loader, "fabric", StringComparison.OrdinalIgnoreCase);
            var plansByIdentity = new Dictionary<string, ModrinthBatchPlan>(StringComparer.OrdinalIgnoreCase);
            var plansByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var itemPlans = new List<ModrinthBatchPlan>();
            var installedIndex = new InstalledModIndex(modsDir);

            foreach (ModrinthModInstallItem item in items)
            {
                if (item == null || item.Version == null) throw new Exception("模组安装列表包含无效版本");
                ModrinthFile file = item.Version.PrimaryFile();
                if (file == null || (string.IsNullOrWhiteSpace(file.Url) && string.IsNullOrWhiteSpace(item.VerifiedCurseForgeLocalPath)) || string.IsNullOrWhiteSpace(file.Filename))
                    throw new Exception("模组「" + (item.Title ?? item.ProjectId) + "」没有可下载的主文件");
                string identity = !string.IsNullOrWhiteSpace(file.Sha1)
                    ? "sha1:" + file.Sha1.ToLowerInvariant()
                    : "url:" + file.Url;
                ModrinthBatchPlan plan;
                if (!plansByIdentity.TryGetValue(identity, out plan))
                {
                    string finalName = FinalModFileName(file.Filename, item.Title, item.Slug);
                    string otherIdentity;
                    if (plansByName.TryGetValue(finalName, out otherIdentity)
                        && !string.Equals(otherIdentity, identity, StringComparison.OrdinalIgnoreCase))
                        throw new Exception("模组文件名冲突「" + finalName + "」，为避免覆盖请先处理已有文件");
                    plansByName[finalName] = identity;
                    plan = new ModrinthBatchPlan
                    {
                        Item = item, File = file, Identity = identity,
                        FinalPath = Path.Combine(modsDir, finalName),
                        DependencyOnly = item.IsDependency,
                    };
                    plansByIdentity[identity] = plan;
                    string existingEquivalent = installedIndex.Find(file);
                    if (!string.IsNullOrEmpty(existingEquivalent))
                    {
                        plan.FinalPath = existingEquivalent;
                        plan.AlreadyInstalled = true;
                    }
                    else if (File.Exists(plan.FinalPath))
                    {
                        // 无 SHA1 的同名文件无法证明是相同版本，绝不覆盖或误当成已安装。
                        plan.AlreadyInstalled = !string.IsNullOrWhiteSpace(file.Sha1)
                            && FileTransfer.IsUsable(plan.FinalPath, file.Sha1, file.Size);
                    }
                }
                else plan.DependencyOnly &= item.IsDependency;
                itemPlans.Add(plan);
            }

            List<ModrinthBatchPlan> uniquePlans = plansByIdentity.Values.ToList();
            // Existing filename collisions are resolved after staging, when the JAR's
            // embedded mod ID can distinguish a duplicate mod from an unrelated file.
            long totalBytes = uniquePlans.Any(p => p.File.Size <= 0)
                ? 0 : uniquePlans.Sum(p => p.File.Size);
            if (job != null) job.BeginPhase("下载主模组及必需前置（" + uniquePlans.Count + " 个文件）",
                uniquePlans.Count, totalBytes, totalBytes > 0);
            U.EnsureDir(modsDir);
            string stageDir = Path.Combine(modsDir, ".pel-mod-stage-" + Guid.NewGuid().ToString("N"));
            var moved = new List<string>();
            bool locked = false;
            try
            {
                U.EnsureDir(stageDir);
                int index = 0;
                foreach (ModrinthBatchPlan plan in uniquePlans)
                {
                    if (job != null) job.Pump();
                    if (plan.AlreadyInstalled)
                    {
                        Log.Info("模组文件已存在且 SHA-1 一致，跳过重复安装：「" + Path.GetFileName(plan.FinalPath) + "」");
                        if (job != null) job.AddFile(Math.Max(0, plan.File.Size));
                        continue;
                    }
                    string stagedName = (++index).ToString("D3") + "-" + SanitizeFileName(plan.File.Filename);
                    plan.StagePath = Path.Combine(stageDir, stagedName);
                    Log.Info("下载模组文件：" + plan.File.Filename + " → " + plan.FinalPath);
                    if (!string.IsNullOrWhiteSpace(plan.Item.VerifiedCurseForgeLocalPath))
                    {
                        using (var source = Pel.CurseForgeManual.OpenVerified(plan.Item.VerifiedCurseForgeLocalPath, plan.File.Filename, plan.File.Size, plan.File.Sha1))
                        using (var destination = File.Open(plan.StagePath, FileMode.CreateNew, FileAccess.Write)) source.CopyTo(destination);
                        if (job != null) job.AddFile(plan.File.Size);
                    }
                    else Downloader.DownloadFile(plan.File.DownloadUrls(), plan.StagePath,
                        plan.File.Sha1, plan.File.Size > 0 ? plan.File.Size : -1, job, true, null);
                    if (!File.Exists(plan.StagePath)) throw new Exception("下载失败：文件没有保存下来「" + plan.File.Filename + "」");
                }

                if (job != null) job.Pump();
                for (int i = 0; i < items.Count; i++)
                    items[i].VerifyStaged?.Invoke(itemPlans[i].StagePath ?? itemPlans[i].FinalPath);
                Pel.ModUpdates.EnterInstall(gameDir, job);
                locked = true;
                var existingById = Directory.EnumerateFiles(modsDir, "*.jar", SearchOption.TopDirectoryOnly)
                    .Select(path => new { Path = path, Id = Pel.GameContent.ModIdentity(path) })
                    .Where(file => !string.IsNullOrEmpty(file.Id))
                    .GroupBy(file => file.Id, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(group => group.Key, group => group.First().Path, StringComparer.OrdinalIgnoreCase);
                foreach (var plan in uniquePlans.Where(p => !p.AlreadyInstalled))
                {
                    string id = Pel.GameContent.ModIdentity(plan.StagePath);
                    if (string.IsNullOrEmpty(id)) continue;
                    string existingPath;
                    if (!existingById.TryGetValue(id, out existingPath)) continue;
                    // The staged JAR proves this is the same loader-level mod even if
                    // its filename, marketplace project ID, or version differs.
                    // Keep the user's installed copy and let the rest of the batch proceed.
                    plan.FinalPath = existingPath;
                    plan.AlreadyInstalled = plan.ReusedInstalledVersion = plan.SkippedExistingModId = true;
                }
                if (fabric) ReuseFabricDependencies(modsDir, uniquePlans, minecraftVersion, loaderVersion);
                if (beforeCommit != null)
                {
                    var ids = new HashSet<string>(existingById.Keys, StringComparer.OrdinalIgnoreCase);
                    foreach (var plan in uniquePlans.Where(p => !p.AlreadyInstalled))
                    {
                        string id = Pel.GameContent.ModIdentity(plan.StagePath);
                        if (!string.IsNullOrEmpty(id) && !ids.Add(id))
                            throw new IOException("模组 ID 已存在，未覆盖或并装不同版本：" + id);
                    }
                    beforeCommit();
                    if (job != null) job.Pump();
                }
                foreach (ModrinthBatchPlan plan in uniquePlans)
                {
                    if (plan.AlreadyInstalled) continue;
                    if (File.Exists(plan.FinalPath))
                        throw new IOException("安装时目标文件已出现，未覆盖：「" + Path.GetFileName(plan.FinalPath) + "」");
                    File.Move(plan.StagePath, plan.FinalPath);
                    moved.Add(plan.FinalPath);
                }

                var installed = new List<ModrinthInstalledMod>();
                for (int i = 0; i < items.Count; i++)
                {
                    ModrinthModInstallItem item = items[i];
                    ModrinthBatchPlan plan = itemPlans[i];
                    installed.Add(new ModrinthInstalledMod
                    {
                        ProjectId = item.ProjectId, VersionId = plan.ReusedInstalledVersion ? "" : item.Version.Id,
                        Name = string.IsNullOrWhiteSpace(item.Title) ? item.ProjectId : item.Title,
                        FileName = Path.GetFileName(plan.FinalPath), Sha1 = plan.ReusedInstalledVersion ? "" : plan.File.Sha1,
                        Size = !plan.ReusedInstalledVersion && plan.File.Size > 0 ? plan.File.Size : U.FileSize(plan.FinalPath),
                        Path = plan.FinalPath, ReusedInstalledVersion = plan.ReusedInstalledVersion,
                        SkippedExistingModId = plan.SkippedExistingModId,
                    });
                }
                return installed;
            }
            catch
            {
                foreach (string path in moved)
                    try { if (File.Exists(path)) File.Delete(path); } catch { }
                throw;
            }
            finally
            {
                if (locked) System.Threading.Monitor.Exit(Pel.Launcher.OptionsGate);
                try { if (Directory.Exists(stageDir)) Directory.Delete(stageDir, true); } catch { }
            }
        }

        private static void ReuseFabricDependencies(string modsDir, List<ModrinthBatchPlan> plans,
            string minecraftVersion, string loaderVersion)
        {
            var live = Directory.EnumerateFiles(modsDir, "*.jar", SearchOption.TopDirectoryOnly)
                .Select(path => new { Path = path, Mod = FabricModCompatibility.Read(path) })
                .Where(file => file.Mod != null)
                .ToDictionary(file => file.Path, file => file.Mod, StringComparer.OrdinalIgnoreCase);
            var byId = live.GroupBy(file => file.Value.Id, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);
            var added = new Dictionary<string, FabricModCompatibility.Metadata>(StringComparer.OrdinalIgnoreCase);
            var reused = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var droppedAliases = new HashSet<string>(StringComparer.Ordinal);
            foreach (var plan in plans)
            {
                // A duplicate ID is not a byte-for-byte match. Keep the staged metadata
                // for alias and version validation even when the earlier pass elected
                // to keep the installed JAR (explicit selections as well as dependencies).
                if (plan.SkippedExistingModId || (!plan.AlreadyInstalled && plan.DependencyOnly))
                {
                    var candidate = FabricModCompatibility.Read(plan.StagePath);
                    if (candidate != null && byId.TryGetValue(candidate.Id, out var matches) && matches.Count == 1)
                    {
                        plan.FinalPath = matches[0].Key;
                        plan.AlreadyInstalled = plan.ReusedInstalledVersion = true;
                        reused.Add(plan.FinalPath);
                        foreach (string alias in candidate.Provides.Except(matches[0].Value.Provides, StringComparer.Ordinal))
                            droppedAliases.Add(alias);
                    }
                    else if (candidate != null) added[plan.StagePath] = candidate;
                    else if (plan.SkippedExistingModId && live.TryGetValue(plan.FinalPath, out var existing))
                        added[plan.FinalPath] = existing;
                }
                else
                {
                    string path = plan.AlreadyInstalled ? plan.FinalPath : plan.StagePath;
                    var mod = plan.AlreadyInstalled && live.TryGetValue(path, out var installed)
                        ? installed : FabricModCompatibility.Read(path);
                    if (mod != null) added[path] = mod;
                }
            }
            foreach (string path in reused) added[path] = live[path];
            var unchanged = live.Where(file => !added.ContainsKey(file.Key)).Select(file => file.Value)
                .Concat(FabricModCompatibility.Runtime(minecraftVersion, loaderVersion)).ToList();
            // Conflict ignores absent dependencies in general. Don't let this
            // specific substitution remove a required alias the chosen JAR supplied.
            if (droppedAliases.Count > 0)
            {
                var effective = added.Values.Concat(unchanged).ToList();
                droppedAliases.ExceptWith(effective.SelectMany(mod => mod.Provides.Append(mod.Id)));
                foreach (var mod in effective)
                foreach (string alias in mod.Depends.Keys)
                    if (droppedAliases.Contains(alias))
                        throw new IOException("Fabric 模组版本不兼容：「" + mod.Id + "」需要「" + alias
                            + "」，但已启用的前置未提供它。未替换已有前置。");
            }
            string conflict = FabricModCompatibility.Conflict(added.Values, unchanged);
            if (conflict != null)
                throw new IOException("Fabric 模组版本不兼容：" + conflict +
                    (reused.Count == 0 ? "" : " 未替换已有前置，请先处理冲突版本。"));
            foreach (string path in reused)
                Log.Info("已启用的 Fabric 前置满足要求，跳过重复安装：「" + Path.GetFileName(path) + "」");
        }

        /// <summary>
        /// Detect the same verified artifact regardless of its current filename. Only JARs
        /// with the expected size are hashed, so alternate marketplace names and PEL Chinese
        /// prefixes cannot cause the same dependency to be installed a second time.
        /// </summary>
        internal static string FindVerifiedEquivalentInstalledMod(string modsDir, ModrinthFile file)
            => new InstalledModIndex(modsDir).Find(file);

        // One directory pass per batch/validation phase. Never reuse this across
        // analysis, queueing or commit; candidates still require an exact byte check.
        internal sealed class InstalledModIndex
        {
            private readonly Dictionary<long, List<string>> bySize = new Dictionary<long, List<string>>();
            internal InstalledModIndex(string modsDir)
            {
                if (string.IsNullOrWhiteSpace(modsDir) || !Directory.Exists(modsDir)) return;
                try
                {
                    foreach (var info in new DirectoryInfo(modsDir).EnumerateFiles("*.jar", SearchOption.TopDirectoryOnly))
                    {
                        if (!info.Extension.Equals(".jar", StringComparison.OrdinalIgnoreCase)) continue;
                        try
                        {
                            long size = info.Length;
                            if (!bySize.TryGetValue(size, out var paths)) bySize[size] = paths = new List<string>();
                            paths.Add(info.FullName);
                        }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }

            internal string Find(ModrinthFile file)
            {
                if (file == null || string.IsNullOrWhiteSpace(file.Filename) || string.IsNullOrWhiteSpace(file.Sha1)
                    || file.Sha1.Length != 40 || file.Size <= 0 || !file.Sha1.All(Uri.IsHexDigit)
                    || !bySize.TryGetValue(file.Size, out var candidates)) return "";
                foreach (string path in candidates)
                {
                    try { if (FileTransfer.IsUsable(path, file.Sha1, file.Size)) return path; }
                    catch (IOException) { /* A locked, unrelated JAR must not block the batch. */ }
                    catch (UnauthorizedAccessException) { }
                }
                return "";
            }
        }

        internal static string FinalModFileName(string fileName, string title, string slug)
        {
            string safeFile = SanitizeFileName(fileName);
            string chineseName = Pel.ModNames.ChineseName(title, slug);
            if (string.IsNullOrWhiteSpace(chineseName)) return safeFile;
            string safeTitle = chineseName.Trim();
            foreach (char invalid in Path.GetInvalidFileNameChars()) safeTitle = safeTitle.Replace(invalid, ' ');
            safeTitle = safeTitle.Trim();
            return safeTitle.Length == 0 ? safeFile : "[" + safeTitle + "] " + safeFile;
        }

        /// <summary>去掉文件名里不能用的字符。</summary>
        public static string SanitizeFileName(string name)
        {
            if (string.IsNullOrEmpty(name)) return "resource.bin";
            char[] bad = Path.GetInvalidFileNameChars();
            string s = name;
            foreach (char c in bad) s = s.Replace(c, '_');
            return s;
        }
    }
}
