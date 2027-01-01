using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Geode.Core;

namespace Pel
{
    internal sealed class CurseForgeSearchResult
    {
        internal List<ModrinthHit> Hits = new List<ModrinthHit>();
        internal long TotalHits;
        internal bool Available = true;
    }

    /// <summary>Searches CurseForge's Minecraft mod catalog via the public cache mirror.</summary>
    internal static class CurseForgeSearch
    {
        // A fixed lifetime per cache keeps expiry in insertion order. Drop stale entries
        // on access, without a background timer or flushing all hits at the size limit.
        private sealed class RecentCache<TKey, TValue> where TValue : class
        {
            private sealed class Entry
            {
                internal TKey Key;
                internal TValue Data;
                internal TimeSpan Expires;
            }

            private readonly Dictionary<TKey, LinkedListNode<Entry>> entries = new Dictionary<TKey, LinkedListNode<Entry>>();
            private readonly LinkedList<Entry> order = new LinkedList<Entry>();
            private readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
            private readonly int capacity;
            private readonly TimeSpan lifetime;

            internal RecentCache(int capacity, int minutes = 3)
            {
                this.capacity = capacity;
                lifetime = TimeSpan.FromMinutes(minutes);
            }

            private void Trim(TimeSpan now)
            {
                while (order.First != null && (order.Count > capacity || order.First.Value.Expires <= now))
                {
                    entries.Remove(order.First.Value.Key);
                    order.RemoveFirst();
                }
            }

            internal TValue Read(TKey key)
            {
                lock (entries)
                {
                    Trim(clock.Elapsed);
                    return entries.TryGetValue(key, out var node) ? node.Value.Data : null;
                }
            }

            internal void Save(TKey key, TValue value)
            {
                lock (entries)
                {
                    var now = clock.Elapsed;
                    if (entries.TryGetValue(key, out var previous)) order.Remove(previous);
                    entries[key] = order.AddLast(new Entry { Key = key, Data = value, Expires = now + lifetime });
                    Trim(now);
                }
            }
        }

        private static readonly RecentCache<string, CurseForgeSearchResult> Cache = new RecentCache<string, CurseForgeSearchResult>(256);
        private static readonly RecentCache<string, List<ModrinthVersion>> VersionCache = new RecentCache<string, List<ModrinthVersion>>(256);
        private static readonly RecentCache<long, Dictionary<string, object>> ProjectCache = new RecentCache<long, Dictionary<string, object>>(128);
        private static readonly RecentCache<string, string> DownloadUrlCache = new RecentCache<string, string>(512, 2);
        private const int MinecraftGameId = 432;
        private const int MinecraftModsClassId = 6;
        private const int MinecraftModpacksClassId = 4471;
        private const int MinecraftResourcePacksClassId = 12;
        private const int MinecraftShadersClassId = 6552;
        private const int MinecraftDataPacksClassId = 6945;
        internal const string FabricApiProjectId = "306612";
        private const int FilesPageSize = 50;
        private const int MaxFilesToRead = 200;

        // Fetch later pages concurrently after discovering the total. Keep
        // page order so newest files remain first, and retain the legacy
        // loader checks in the local parsers.
        private static async Task<Tuple<object[], long>> ReadFilesPage(long id, string mc, int offset,
            string apiKey, CancellationToken token)
        {
            var parameters = new List<string> { "pageSize=" + FilesPageSize, "index=" + offset };
            if (!string.IsNullOrWhiteSpace(mc)) parameters.Add("gameVersion=" + Uri.EscapeDataString(mc.Trim()));
            string endpoint = "https://api.curseforge.com/v1/mods/" + id.ToString(CultureInfo.InvariantCulture)
                + "/files?" + string.Join("&", parameters);
            string text = await Downloader.CurseForgeSearchGetString(endpoint, apiKey, token).ConfigureAwait(false);
            var root = Json.Obj(Json.Parse(text));
            object[] data = Json.Arr(Json.Pick(root, "data"));
            return Tuple.Create(data, Json.Long(Json.Pick(root, "pagination", "totalCount"), data.Length));
        }

        private static List<ModrinthVersion> ReadFiles(long id, string mc, string loader, bool pack,
            string apiKey, CancellationToken token)
        {
            var first = ReadFilesPage(id, mc, 0, apiKey, token).GetAwaiter().GetResult();
            Func<object, ModrinthVersion> parse = raw => pack
                ? ParsePackVersionFile(raw, id, mc, loader) : ParseVersionFile(raw, id, mc, loader);
            var output = first.Item1.Select(parse).Where(v => v != null).Take(100).ToList();
            if (first.Item1.Length < FilesPageSize || output.Count >= 100) return output;
            if (first.Item2 <= FilesPageSize) return output;
            var second = ReadFilesPage(id, mc, FilesPageSize, apiKey, token).GetAwaiter().GetResult();
            output.AddRange(second.Item1.Select(parse).Where(v => v != null).Take(100 - output.Count));
            if (output.Count >= 100) return output;
            var pages = new List<Task<Tuple<object[], long>>>();
            for (int offset = FilesPageSize * 2; offset < MaxFilesToRead && offset < first.Item2; offset += FilesPageSize)
                pages.Add(ReadFilesPage(id, mc, offset, apiKey, token));
            foreach (var page in Task.WhenAll(pages).GetAwaiter().GetResult())
            {
                output.AddRange(page.Item1.Select(parse).Where(v => v != null).Take(100 - output.Count));
                if (output.Count >= 100) break;
            }
            return output;
        }

        internal static string SearchVersionParameter(string mc)
        {
            var versions = ResourceModCategory.Values(mc);
            if (versions.Length > 4) throw new ArgumentException("游戏版本最多可选 4 项");
            if (versions.Length == 0) return "";
            return versions.Length == 1 ? "gameVersion=" + Uri.EscapeDataString(versions[0])
                : "gameVersions=" + Uri.EscapeDataString(Json.Stringify(versions));
        }

        internal static IEnumerable<string> SearchFilters(string catalogType, string mc, string loader, string modCategory)
        {
            var version = SearchVersionParameter(mc);
            if (version.Length > 0) yield return version;
            if (UsesLoaderFilter(catalogType))
            {
                var loaders = ResourceModCategory.Values(loader).Select(LoaderId).Where(id => id > 0).Distinct().ToArray();
                if (loaders.Length == 1 && version.Length > 0) yield return "modLoaderType=" + loaders[0];
                else if (loaders.Length > 0) yield return "modLoaderTypes=" + Uri.EscapeDataString(Json.Stringify(loaders));
            }
            if (catalogType != "mod") yield break;
            var ids = ResourceModCategory.Values(modCategory).SelectMany(ResourceModCategory.CurseForgeIds).Distinct().ToArray();
            if (ids.Length > 10) throw new ArgumentException("CF_CATEGORY_LIMIT");
            if (ids.Length > 0) yield return "categoryIds=" + Uri.EscapeDataString(Json.Stringify(ids));
        }

        internal static CurseForgeSearchResult Search(string query, string projectType, string mc, string loader,
            int limit, int offset, string sort, string modCategory = "", string exactSlugOverride = "", CancellationToken cancellationToken = default(CancellationToken))
        {
            var empty = new CurseForgeSearchResult();
            // 模组 / 整合包 / 资源包 / 光影 / 数据包 在 CurseForge 上是各自独立的内容类别，
            // 用 classId 区分；不要再把非模组类别统一折成 mod。
            string catalogType = NormalizeCatalogType(projectType);
            if (catalogType.Length == 0) return empty;
            int classId = ClassIdFor(catalogType);

            string apiKey = ModpackImportService.ReadCurseForgeApiKeyForSearch();
            limit = Math.Max(1, Math.Min(50, limit));
            offset = Math.Max(0, Math.Min(9999, offset));
            query = query ?? "";
            string key = string.Join("|", catalogType, query.Trim(), mc ?? "", loader ?? "", sort ?? "",
                catalogType == "mod" ? modCategory ?? "" : "", exactSlugOverride ?? "", offset, limit);
            var cached = Cache.Read(key);
            if (cached != null) return Clone(cached);

            var parameters = new List<string>
            {
                "gameId=" + MinecraftGameId,
                "classId=" + classId,
                "sortField=" + SortField(sort),
                "sortOrder=desc",
                "pageSize=" + limit,
                "index=" + offset
            };
            string exactSlug = string.IsNullOrEmpty(exactSlugOverride) && catalogType == "mod" ? CanonicalProjectSlug(query) : exactSlugOverride;
            if (!string.IsNullOrEmpty(exactSlug)) parameters.Add("slug=" + Uri.EscapeDataString(exactSlug));
            else if (!string.IsNullOrWhiteSpace(query))
            {
                string search = query.Trim();
                parameters.Add("searchFilter=" + Uri.EscapeDataString(search.Substring(0, Math.Min(search.Length, 100))));
            }
            parameters.AddRange(SearchFilters(catalogType, mc, loader, modCategory));
            string endpoint = "https://api.curseforge.com/v1/mods/search?" + string.Join("&", parameters);
            string text = Downloader.CurseForgeSearchGetString(endpoint, apiKey, cancellationToken).GetAwaiter().GetResult();
            Dictionary<string, object> root = Json.Obj(Json.Parse(text));
            if (root == null) throw new InvalidOperationException("CurseForge 搜索返回了无效数据");
            Dictionary<string, object> pagination = Json.Obj(Json.Pick(root, "pagination"));
            var result = new CurseForgeSearchResult { TotalHits = Json.Long(Json.Pick(pagination, "totalCount"), 0) };
            object[] data = Json.Arr(Json.Pick(root, "data"));
            if (data != null)
            {
                foreach (object raw in data)
                {
                    Dictionary<string, object> item = Json.Obj(raw);
                    if (item == null) continue;
                    var hit = ParseProjectHit(item, catalogType);
                    if (hit != null && (string.IsNullOrEmpty(exactSlug) || string.Equals(hit.Slug, exactSlug, StringComparison.OrdinalIgnoreCase)))
                        result.Hits.Add(hit);
                }
            }
            if (!string.IsNullOrEmpty(exactSlug)) result.TotalHits = result.Hits.Count > 0 || offset > 0 && result.TotalHits == 1 ? 1 : 0;
            else if (result.TotalHits == 0) result.TotalHits = result.Hits.Count;
            Cache.Save(key, Clone(result));
            return result;
        }

        private static ModrinthHit ParseProjectHit(Dictionary<string, object> item, string catalogType)
        {
            long id = Json.Long(Json.Pick(item, "id"), 0);
            string slug = Json.Str(Json.Pick(item, "slug"), "");
            string title = Json.Str(Json.Pick(item, "name"), "");
            if (id <= 0 || string.IsNullOrWhiteSpace(title)) return null;
            Dictionary<string, object> logo = Json.Obj(Json.Pick(item, "logo"));
            object[] authors = Json.Arr(Json.Pick(item, "authors"));
            string author = authors.Length > 0 ? Json.Str(Json.Pick(authors[0], "name"), "") : "";
            var categories = new List<string>();
            object[] categoryItems = Json.Arr(Json.Pick(item, "categories"));
            foreach (object categoryRaw in categoryItems)
            {
                string name = Json.Str(Json.Pick(categoryRaw, "name"), "");
                if (!string.IsNullOrWhiteSpace(name)) categories.Add(name);
            }
            string projectUrl = ProjectUrl(slug, catalogType);
            var gameVersions = Json.Arr(Json.Pick(item, "latestFilesIndexes"))
                .Select(row => Json.Str(Json.Pick(row, "gameVersion"), ""))
                .Where(game => !string.IsNullOrWhiteSpace(game)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            return new ModrinthHit
            {
                Id = id.ToString(CultureInfo.InvariantCulture),
                Slug = slug,
                Title = title,
                Source = "CurseForge",
                ProjectUrl = projectUrl,
                Description = Json.Str(Json.Pick(item, "summary"), ""),
                Author = author,
                IconUrl = Json.Str(Json.Pick(logo, "url"), ""),
                ProjectType = catalogType,
                Downloads = Json.Long(Json.Pick(item, "downloadCount"), 0),
                Published = Json.Str(Json.Pick(item, "dateCreated"), ""),
                Updated = Json.Str(Json.Pick(item, "dateModified"), ""),
                Categories = categories,
                GameVersions = gameVersions
            };
        }

        internal static CurseForgeSearchResult SearchExactProject(string id, string slug, string type, CancellationToken token)
        {
            var hit = ParseProjectHit(Project(id, type, token), type);
            if (hit == null || !string.Equals(hit.Slug, slug, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("CurseForge 项目标识不匹配");
            return new CurseForgeSearchResult { Hits = new List<ModrinthHit> { hit }, TotalHits = 1 };
        }

        internal static Dictionary<string, object> Project(string id, CancellationToken cancellationToken = default(CancellationToken))
            => Project(id, "mod", cancellationToken);

        internal static Dictionary<string, object> Project(string id, string projectType,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            long projectId = ParseId(id, "项目");
            int classId = ClassIdFor(projectType);
            var cached = ProjectCache.Read(projectId);
            // The detail cache is keyed by ID, not category. A previously viewed
            // pack/shader must not be accepted by a subsequent mod-only cart lookup.
            if (cached != null)
            {
                if (Json.Long(Json.Pick(cached, "classId")) != classId)
                    throw new InvalidOperationException("CurseForge 项目类型与所选资源不一致");
                return cached;
            }
            string apiKey = ModpackImportService.ReadCurseForgeApiKeyForSearch();
            string endpoint = "https://api.curseforge.com/v1/mods/" + projectId.ToString(CultureInfo.InvariantCulture);
            string text = Downloader.CurseForgeSearchGetString(endpoint, apiKey, cancellationToken).GetAwaiter().GetResult();
            Dictionary<string, object> root = Json.Obj(Json.Parse(text));
            Dictionary<string, object> data = Json.Obj(Json.Pick(root, "data"));
            if (data == null || Json.Long(Json.Pick(data, "id"), 0) != projectId
                || Json.Long(Json.Pick(data, "gameId"), 0) != MinecraftGameId
                || Json.Long(Json.Pick(data, "classId"), 0) != classId)
                throw new InvalidOperationException("CurseForge 没有返回对应的项目详情");
            ProjectCache.Save(projectId, data);
            return data;
        }

        /// <summary>Reads the actual CurseForge files and maps only available, compatible downloads.</summary>
        internal static List<ModrinthVersion> Versions(string projectId, string mc, string loader,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            long numericId = ParseId(projectId, "项目");
            string key = numericId + "|" + (mc ?? "").Trim() + "|" + (loader ?? "").Trim().ToLowerInvariant();
            var cached = VersionCache.Read(key);
            if (cached != null) return new List<ModrinthVersion>(cached);

            string apiKey = ModpackImportService.ReadCurseForgeApiKeyForSearch();
            // Keep loader filtering local: legacy files may omit loader tags.
            var output = ReadFiles(numericId, mc, loader, false, apiKey, cancellationToken);
            VersionCache.Save(key, output);
            return new List<ModrinthVersion>(output);
        }

        /// <summary>Reads CurseForge modpack ZIP releases for the resource browser and installer.</summary>
        internal static List<ModrinthVersion> ModpackVersions(string projectId, string mc, string loader,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            long numericId = ParseId(projectId, "整合包");
            string key = "modpack|" + numericId.ToString(CultureInfo.InvariantCulture) + "|" + (mc ?? "").Trim()
                + "|" + (loader ?? "").Trim().ToLowerInvariant();
            var cached = VersionCache.Read(key);
            if (cached != null) return new List<ModrinthVersion>(cached);

            string apiKey = ModpackImportService.ReadCurseForgeApiKeyForSearch();
            var output = ReadFiles(numericId, mc, loader, true, apiKey, cancellationToken);
            VersionCache.Save(key, output);
            return new List<ModrinthVersion>(output);
        }

        internal static ModrinthVersion ParsePackVersionFile(object raw, long numericId, string mc, string loader)
        {
            Dictionary<string, object> file = Json.Obj(raw);
            if (file == null || !Json.Bool(Json.Pick(file, "isAvailable"), false)) return null;
            long fileId = Json.Long(Json.Pick(file, "id"), 0);
            if (fileId <= 0 || Json.Long(Json.Pick(file, "modId"), numericId) != numericId) return null;
            string fileName = Json.Str(Json.Pick(file, "fileName"), "");
            if (!IsSafeLeafName(fileName) || !fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return null;
            ParseGameVersions(Json.Arr(Json.Pick(file, "gameVersions")), out var gameVersions, out var loaders);
            if (!string.IsNullOrWhiteSpace(mc) && !gameVersions.Contains(mc.Trim(), StringComparer.OrdinalIgnoreCase)) return null;
            if (!string.IsNullOrWhiteSpace(loader) && !loaders.Contains(CanonicalLoader(loader), StringComparer.OrdinalIgnoreCase)) return null;
            string url = Json.Str(Json.Pick(file, "downloadUrl"), "");
            if (!string.IsNullOrWhiteSpace(url)) Downloader.ValidateCurseForgeUrl(url);
            string sha1 = FindSha1(Json.Arr(Json.Pick(file, "hashes")));
            long size = Json.Long(Json.Pick(file, "fileLength"), -1);
            string display = Json.Str(Json.Pick(file, "displayName"), fileName);
            int releaseType = (int)Json.Long(Json.Pick(file, "releaseType"), 1);
            return new ModrinthVersion
            {
                Id = fileId.ToString(CultureInfo.InvariantCulture), ProjectId = numericId.ToString(CultureInfo.InvariantCulture),
                Name = display, VersionNumber = Path.GetFileNameWithoutExtension(fileName),
                VersionType = releaseType == 2 ? "beta" : (releaseType == 3 ? "alpha" : "release"),
                DatePublished = Json.Str(Json.Pick(file, "fileDate"), ""), GameVersions = gameVersions, Loaders = loaders,
                Files = new List<ModrinthFile> { new ModrinthFile { Url = url, Filename = fileName, Sha1 = sha1, Primary = true, Size = size } },
            };
        }

        internal static ModrinthVersion ExactVersion(string projectId, string fileId, string mc, string loader,
            CancellationToken cancellationToken = default(CancellationToken))
            => ReadExactVersion(projectId, fileId, mc, loader, false, cancellationToken);

        internal static ModrinthVersion ExactArchiveVersion(string projectId, string fileId, string mc, string loader)
            => ReadExactVersion(projectId, fileId, mc, loader, true, CancellationToken.None);

        private static ModrinthVersion ReadExactVersion(string projectId, string fileId, string mc, string loader,
            bool archive, CancellationToken cancellationToken)
        {
            long project = ParseId(projectId, "项目"), file = ParseId(fileId, "文件");
            string endpoint = "https://api.curseforge.com/v1/mods/" + project + "/files/" + file;
            string text = Downloader.CurseForgeGetString(endpoint, ModpackImportService.ReadCurseForgeApiKeyForSearch(),
                cancellationToken).GetAwaiter().GetResult();
            var data = Json.Pick(Json.Parse(text), "data");
            if (Json.Long(Json.Pick(data, "id"), 0) != file || Json.Long(Json.Pick(data, "modId"), 0) != project) return null;
            return archive ? ParsePackVersionFile(data, project, mc, loader) : ParseVersionFile(data, project, mc, loader);
        }

        internal static ModrinthVersion ParseVersionFile(object raw, long numericId, string mc, string loader)
        {
            Dictionary<string, object> file = Json.Obj(raw);
            if (file == null || !Json.Bool(Json.Pick(file, "isAvailable"), false)) return null;
            long fileId = Json.Long(Json.Pick(file, "id"), 0);
            if (fileId <= 0 || Json.Long(Json.Pick(file, "modId"), numericId) != numericId) return null;
            string fileName = Json.Str(Json.Pick(file, "fileName"), "");
            if (!IsSafeLeafName(fileName) || !fileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) return null;
            List<string> gameVersions;
            List<string> loaders;
            ParseGameVersions(Json.Arr(Json.Pick(file, "gameVersions")), out gameVersions, out loaders);
            if (!string.IsNullOrWhiteSpace(mc) && !gameVersions.Contains(mc.Trim(), StringComparer.OrdinalIgnoreCase)) return null;
            if (!string.IsNullOrWhiteSpace(loader) && !IsCompatibleLoader(mc, loader, loaders, allowLegacyForge: true)
                && !(string.IsNullOrWhiteSpace(mc) && gameVersions.Any(v => IsLegacyForgeCandidate(v, loader, loaders)))) return null;

            // The file list is only used to populate the version picker. Resolve
            // CurseForge's separate download-url endpoint for the one file the
            // user chooses, rather than serially issuing up to 100 requests here.
            string url = Json.Str(Json.Pick(file, "downloadUrl"), "");
            if (!string.IsNullOrWhiteSpace(url)) Downloader.ValidateCurseForgeUrl(url);
            string sha1 = FindSha1(Json.Arr(Json.Pick(file, "hashes")));
            long size = Json.Long(Json.Pick(file, "fileLength"), -1);
            string display = Json.Str(Json.Pick(file, "displayName"), fileName);
            // A title is free text, not a path. Only strip a literal JAR suffix,
            // never the final dotted component of a release or Minecraft version.
            if (string.IsNullOrWhiteSpace(display)) display = fileName;
            string version = display.Trim();
            if (version.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
                version = version.Substring(0, version.Length - 4).TrimEnd();
            if (version.Length == 0) version = Path.GetFileNameWithoutExtension(fileName);
            int releaseType = (int)Json.Long(Json.Pick(file, "releaseType"), 1);
            return new ModrinthVersion
            {
                Id = fileId.ToString(CultureInfo.InvariantCulture),
                ProjectId = numericId.ToString(CultureInfo.InvariantCulture),
                Name = display,
                VersionNumber = version,
                VersionType = releaseType == 2 ? "beta" : (releaseType == 3 ? "alpha" : "release"),
                DatePublished = Json.Str(Json.Pick(file, "fileDate"), ""),
                GameVersions = gameVersions,
                Loaders = loaders,
                Dependencies = ReadFileDependencies(file),
                Files = new List<ModrinthFile> { new ModrinthFile
                {
                    Url = url, Filename = fileName, Sha1 = sha1, Primary = true, Size = size,
                } },
            };
        }

        /// <summary>Returns a CurseForge Fabric API URL only when it is the exact same artifact as the verified Modrinth file.</summary>
        internal static string MatchingFabricApiFileUrl(List<ModrinthVersion> versions, string sha1, long size)
        {
            var match = MatchingModFile(versions, sha1, size, requireUrl: true);
            string url = match?.PrimaryFile()?.Url ?? "";
            if (url.Length > 0) Downloader.ValidateCurseForgeUrl(url);
            return url;
        }

        internal static ModrinthVersion MatchingModFile(IEnumerable<ModrinthVersion> versions, string sha1, long size, bool requireUrl = false)
        {
            if (versions == null || string.IsNullOrWhiteSpace(sha1) || sha1.Length != 40 || size <= 0
                || !sha1.All(Uri.IsHexDigit)) return null;
            foreach (ModrinthVersion version in versions)
            {
                ModrinthFile file = version == null ? null : version.PrimaryFile();
                if (file == null || (requireUrl && string.IsNullOrWhiteSpace(file.Url)) || file.Size != size
                    || !string.Equals(file.Sha1, sha1, StringComparison.OrdinalIgnoreCase)) continue;
                return version;
            }
            return null;
        }

        internal static string DownloadUrl(string projectId, string fileId,
            CancellationToken cancellationToken = default(CancellationToken), bool propagateRateLimit = false)
        {
            long numericId = ParseId(projectId, "项目");
            long numericFileId = ParseId(fileId, "文件");
            string key = numericId.ToString(CultureInfo.InvariantCulture) + "/" + numericFileId.ToString(CultureInfo.InvariantCulture);
            var cached = DownloadUrlCache.Read(key);
            if (cached != null) return cached;
            string url = ReadDownloadUrl(numericId, numericFileId, ModpackImportService.ReadCurseForgeApiKeyForSearch(), cancellationToken, propagateRateLimit);
            if (!string.IsNullOrWhiteSpace(url))
            {
                Downloader.ValidateCurseForgeUrl(url);
                DownloadUrlCache.Save(key, url);
            }
            return url;
        }

        private static string ReadDownloadUrl(long projectId, long fileId, string apiKey, CancellationToken cancellationToken, bool propagateRateLimit)
        {
            string endpoint = "https://api.curseforge.com/v1/mods/" + projectId.ToString(CultureInfo.InvariantCulture)
                + "/files/" + fileId.ToString(CultureInfo.InvariantCulture) + "/download-url";
            try
            {
                string text = Downloader.CurseForgeGetString(endpoint, apiKey, cancellationToken).GetAwaiter().GetResult();
                object data = Json.Pick(Json.Parse(text), "data");
                string url = data as string;
                if (!string.IsNullOrWhiteSpace(url)) return url;
                return Json.Str(Json.Pick(data, "url"), "");
            }
            catch (OperationCanceledException) { cancellationToken.ThrowIfCancellationRequested(); throw; }
            catch (Exception ex)
            {
                HttpStatusException status = Downloader.FindHttpStatusException(ex);
                if (propagateRateLimit && status != null && status.Status == 429) throw;
                Geode.Core.Log.Warn("CurseForge 文件暂未提供可用下载地址（" + projectId + "/" + fileId + "）：「" + ex.Message + "」");
                return "";
            }
        }

        private static string FindSha1(object[] hashes)
        {
            foreach (object raw in hashes ?? new object[0])
            {
                long algorithm = Json.Long(Json.Pick(raw, "algo"), -1);
                string value = Json.Str(Json.Pick(raw, "value"), "");
                if (algorithm == 1 && value.Length == 40 && value.All(Uri.IsHexDigit)) return value;
            }
            return "";
        }

        internal static List<ModrinthDependency> ReadFileDependencies(Dictionary<string, object> file)
        {
            var dependencies = new List<ModrinthDependency>();
            foreach (var relation in Json.Arr(Json.Pick(file, "dependencies")))
            {
                var kind = Json.Long(Json.Pick(relation, "relationType"));
                if (kind != 3 && kind != 5) continue; // RequiredDependency / Incompatible, not optional or embedded.
                long projectId = Json.Long(Json.Pick(relation, "modId"));
                dependencies.Add(new ModrinthDependency {
                    ProjectId = projectId > 0 ? projectId.ToString(CultureInfo.InvariantCulture) : "",
                    Type = kind == 3 ? "required" : "incompatible",
                });
            }
            return dependencies;
        }

        internal static void ParseGameVersions(object[] raw, out List<string> games, out List<string> loaders)
        {
            games = new List<string>();
            loaders = new List<string>();
            foreach (object item in raw ?? new object[0])
            {
                string value = Json.Str(item, "").Trim();
                // 正式版 + 快照（例如 24w14a）：快照以前会被当成未知标签丢掉，
                // 目标快照的模组因此在版本列表里永远「未知版本」。
                if (Regex.IsMatch(value, @"^(?:\d+\.\d+(?:\.\d+)?|\d{2}w\d{2}[a-z])$"))
                {
                    if (!games.Contains(value, StringComparer.OrdinalIgnoreCase)) games.Add(value);
                    continue;
                }
                string canonical = CanonicalLoader(value);
                if (!string.IsNullOrEmpty(canonical) && !loaders.Contains(canonical, StringComparer.OrdinalIgnoreCase)) loaders.Add(canonical);
            }
        }

        /// <summary>
        /// CurseForge legacy files may list a Minecraft version but no loader tag.
        /// LiteLoader builds can only run on top of Forge (1.6–1.12), so files tagged
        /// with nothing but LiteLoader follow the same narrow Forge rule. Any other
        /// declared loader (Fabric/Quilt/NeoForge/Rift…) is never reinterpreted.
        /// </summary>
        internal static bool IsLegacyForgeLoaderSet(IEnumerable<string> declaredLoaders)
        {
            List<string> declared = (declaredLoaders ?? Enumerable.Empty<string>())
                .Where(value => !string.IsNullOrWhiteSpace(value)).ToList();
            return declared.Count == 0
                || declared.All(value => string.Equals(CanonicalLoader(value), "liteloader", StringComparison.OrdinalIgnoreCase));
        }

        internal static bool IsLegacyForgeCandidate(string mc, string loader, IEnumerable<string> declaredLoaders)
        {
            if (!string.Equals(CanonicalLoader(loader), "forge", StringComparison.OrdinalIgnoreCase)
                || !IsLegacyForgeLoaderSet(declaredLoaders)) return false;
            Version parsed;
            return Version.TryParse((mc ?? "").Trim(), out parsed)
                && parsed.Major == 1 && parsed.Minor >= 6 && parsed.Minor <= 12;
        }

        private static bool IsCompatibleLoader(string mc, string loader, IEnumerable<string> declaredLoaders,
            bool allowLegacyForge)
        {
            string canonical = CanonicalLoader(loader);
            List<string> declared = (declaredLoaders ?? Enumerable.Empty<string>()).Where(value => !string.IsNullOrWhiteSpace(value)).ToList();
            if (!string.IsNullOrEmpty(canonical) && declared.Contains(canonical, StringComparer.OrdinalIgnoreCase)) return true;
            return allowLegacyForge && IsLegacyForgeCandidate(mc, loader, declared);
        }

        internal static bool IsCompatibleVersion(ModrinthVersion version, string mc, string loader, bool isCurseForge)
        {
            if (version == null || string.IsNullOrWhiteSpace(mc)
                || !version.GameVersions.Contains(mc.Trim(), StringComparer.OrdinalIgnoreCase)) return false;
            // 资源包 / 光影 / 数据包没有加载器维度：只按游戏版本匹配，传空 loader 视为不限制。
            if (string.IsNullOrWhiteSpace(loader)) return true;
            return IsCompatibleLoader(mc, loader, version.Loaders, isCurseForge);
        }

        private static bool IsSafeLeafName(string name)
        {
            return !string.IsNullOrWhiteSpace(name) && name != "." && name != ".."
                && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && Path.GetFileName(name) == name
                && name.IndexOf('/') < 0 && name.IndexOf('\\') < 0;
        }

        private static string CanonicalLoader(string loader)
        {
            switch ((loader ?? "").Trim().ToLowerInvariant())
            {
                case "forge": return "forge";
                case "fabric": return "fabric";
                case "quilt": return "quilt";
                case "neoforge":
                case "neo forge": return "neoforge";
                // 这些标签以前会被直接丢掉，导致文件看起来「没有加载器标签」：
                // LiteLoader 文件会被误判成旧版 Forge、OptiFine / Iris 光影永远匹配不上环境。
                case "liteloader":
                case "lite loader": return "liteloader";
                case "optifine":
                case "opti fine": return "optifine";
                case "iris": return "iris";
                case "rift": return "rift";
                default: return "";
            }
        }

        /// <summary>
        /// 资源分类 → CurseForge 内容类别（classId）。modpack 之外的资源包 / 光影 / 数据包
        /// 在 CurseForge 上是独立的 classId，早期一律退回 6（模组）会让这几个分类搜出模组，
        /// 所以这里显式映射；未知类型仍按模组处理。
        /// </summary>
        internal static int ClassIdFor(string projectType)
        {
            switch (NormalizeCatalogType(projectType))
            {
                case "modpack": return MinecraftModpacksClassId;
                case "resourcepack": return MinecraftResourcePacksClassId;
                case "shader": return MinecraftShadersClassId;
                case "datapack": return MinecraftDataPacksClassId;
                default: return MinecraftModsClassId;
            }
        }

        /// <summary>把前端的资源分类收敛成受支持的类别名；不支持时返回空串。</summary>
        internal static string NormalizeCatalogType(string projectType)
        {
            switch ((projectType ?? "").Trim().ToLowerInvariant())
            {
                case "": case "mod": return "mod";
                case "modpack": return "modpack";
                case "resourcepack": return "resourcepack";
                case "shader": return "shader";
                case "datapack": return "datapack";
                default: return "";
            }
        }

        /// <summary>只有模组与整合包才有加载器维度；资源包 / 光影 / 数据包不参与加载器筛选。</summary>
        internal static bool UsesLoaderFilter(string projectType)
        {
            string type = NormalizeCatalogType(projectType);
            return type == "mod" || type == "modpack";
        }

        internal static string ProjectUrl(string slug, string projectType = "mod")
        {
            string section;
            switch (NormalizeCatalogType(projectType))
            {
                case "modpack": section = "modpacks"; break;
                case "resourcepack": section = "texture-packs"; break;
                case "shader": section = "shaders"; break;
                case "datapack": section = "data-packs"; break;
                default: section = "mc-mods"; break;
            }
            return string.IsNullOrWhiteSpace(slug)
                ? "https://www.curseforge.com/minecraft/" + section
                : "https://www.curseforge.com/minecraft/" + section + "/" + Uri.EscapeDataString(slug);
        }

        private static long ParseId(string value, string kind)
        {
            long id;
            if (!long.TryParse((value ?? "").Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out id) || id <= 0)
                throw new InvalidOperationException("CurseForge " + kind + " ID 无效");
            return id;
        }

        private static CurseForgeSearchResult Clone(CurseForgeSearchResult source)
        {
            return new CurseForgeSearchResult { Available = source.Available, TotalHits = source.TotalHits, Hits = source.Hits.Select(hit => hit.CloneForSearch()).ToList() };
        }

        private static int SortField(string sort)
        {
            switch (sort)
            {
                case "updated": return 3;       // LastUpdated
                case "newest": return 11;       // ReleasedDate
                case "follows":
                case "downloads": return 6;     // TotalDownloads
                default: return 2;               // Popularity / provider relevance
            }
        }

        private static int LoaderId(string loader)
        {
            switch ((loader ?? "").Trim().ToLowerInvariant())
            {
                case "forge": return 1;
                case "fabric": return 4;
                case "quilt": return 5;
                case "neoforge": return 6;
                default: return 0;
            }
        }

        internal static string CanonicalProjectSlug(string query)
        {
            string normalized = new string((query ?? "").Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
            if (normalized == "projecte" || normalized == "equivalentexchange" || normalized == "等价交换" || normalized == "等價交換") return "projecte";
            if (normalized == "twilightforest" || normalized == "thetwilightforest" || normalized == "暮色" || normalized == "暮色森林"
                || normalized == "暮色森林官方" || normalized == "官方暮色森林" || normalized == "暮色森林原版") return "the-twilight-forest";
            if (normalized == "avaritia" || normalized == "无尽贪婪" || normalized == "無盡貪婪") return "avaritia";
            return "";
        }
    }
}
