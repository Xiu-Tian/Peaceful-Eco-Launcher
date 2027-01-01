using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Geode.Core;

namespace Pel
{
    // Bedrock is a separate game on CurseForge. Never reuse the Java project/file cache.
    internal static class BedrockResourceCatalog
    {
        private const int GameId = 78022;
        private const int FilesPerPage = 50;
        private static readonly Dictionary<string, (int Id, string Path)> Classes =
            new Dictionary<string, (int, string)>
            {
                { "addon", (4984, "addons") }, { "resourcepack", (6929, "texture-packs") },
                { "map", (6913, "maps") }, { "skin", (6925, "skins") }, { "script", (6940, "scripts") }
            };

        private sealed class Project
        {
            public string id, title, description, iconUrl, author, projectUrl, type, updated;
            public string source = "CurseForge";
            public long downloads;
            public string[] gameVersions;
            internal bool CanDistribute;
        }

        private sealed class Release
        {
            public string id, name, fileName, date;
            public string[] gameVersions;
            public long size;
            public bool downloadable => Url.Length > 0;
            // Keep the trusted URL and digest on the launcher side, not in the WebView.
            internal string Url, Sha1;
        }

        private static class Cache<T> where T : class
        {
            private static readonly ConcurrentDictionary<string, Tuple<DateTime, T>> Entries =
                new ConcurrentDictionary<string, Tuple<DateTime, T>>();
            internal static T Read(string key) =>
                Entries.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.Item1 < TimeSpan.FromMinutes(3)
                    ? hit.Item2 : null;
            internal static T Save(string key, T value)
            {
                if (Entries.Count >= 128) Entries.Clear();
                Entries[key] = Tuple.Create(DateTime.UtcNow, value);
                return value;
            }
        }

        private static string Param(Dictionary<string, string> query, string key, string fallback = "") =>
            query.TryGetValue(key, out string value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : fallback;

        private static bool IsId(string id) => Regex.IsMatch(id ?? "", @"\A[1-9][0-9]{0,9}\z");

        private static string ReadId(string id)
        {
            if (!IsId(id)) throw new InvalidOperationException("无效的基岩版资源 ID");
            return id;
        }

        private static int Offset(Dictionary<string, string> query)
        {
            if (!int.TryParse(Param(query, "offset", "0"), out int offset) || offset < 0 || offset >= 10000)
                throw new InvalidOperationException("无效的基岩版资源分页");
            return offset;
        }

        private static string VersionFilter(Dictionary<string, string> query)
        {
            string mc = Param(query, "mc");
            if (mc.Length > 40) throw new InvalidOperationException("游戏版本过长");
            return mc.Length == 0 ? "" : "&gameVersion=" + Uri.EscapeDataString(mc);
        }

        private static Dictionary<string, object> Get(string path)
        {
            string json = Downloader.CurseForgeSearchGetString("https://api.curseforge.com/v1/mods/" + path,
                ModpackImportService.ReadCurseForgeApiKeyForSearch(), CancellationToken.None).GetAwaiter().GetResult();
            var root = Json.Obj(Json.Parse(json));
            if (Json.Pick(root, "data") == null) throw new IOException("CurseForge 未返回基岩版资源数据");
            return root;
        }

        private static bool IsCdn(string url, string prefix) =>
            Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
            uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Host.EndsWith(".forgecdn.net", StringComparison.OrdinalIgnoreCase)
            && uri.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal);

        private static string[] Versions(IEnumerable<string> values) =>
            values.Where(v => !string.IsNullOrWhiteSpace(v)).Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(v => Version.TryParse(v, out var version) ? version : null).ToArray();

        private static Project ParseProject(object row)
        {
            if (Json.Long(Json.Pick(row, "gameId")) != GameId || !Json.Bool(Json.Pick(row, "isAvailable"))) return null;
            long classId = Json.Long(Json.Pick(row, "classId"));
            string type = Classes.FirstOrDefault(pair => pair.Value.Id == classId).Key;
            string id = Json.Str(Json.Pick(row, "id"), ""), slug = Json.Str(Json.Pick(row, "slug"), "");
            string title = Json.Str(Json.Pick(row, "name"), "");
            if (type == null || !IsId(id)
                || !Regex.IsMatch(slug, @"\A[a-zA-Z0-9_-]+\z") || string.IsNullOrWhiteSpace(title)) return null;
            string icon = Json.Str(Json.Pick(row, "logo", "thumbnailUrl"), Json.Str(Json.Pick(row, "logo", "url"), ""));
            return new Project
            {
                id = id, title = title, type = type, description = Json.Str(Json.Pick(row, "summary"), ""),
                iconUrl = IsCdn(icon, "/avatars/") ? icon : "",
                author = Json.Str(Json.Pick(Json.Arr(Json.Pick(row, "authors")).FirstOrDefault(), "name"), ""),
                downloads = Json.Long(Json.Pick(row, "downloadCount")), updated = Json.Str(Json.Pick(row, "dateModified"), ""),
                projectUrl = "https://www.curseforge.com/minecraft-bedrock/" + Classes[type].Path + "/" + slug,
                gameVersions = Versions(Json.Arr(Json.Pick(row, "latestFilesIndexes")).Select(x => Json.Str(Json.Pick(x, "gameVersion")))),
                CanDistribute = Json.Bool(Json.Pick(row, "allowModDistribution"), true)
            };
        }

        // Slugs are unique within a class, not across all Bedrock classes.
        private static object MatchMcpedl(string slug)
        {
            if (!Regex.IsMatch(slug, @"\A[a-z0-9_-]{1,200}\z"))
                throw new InvalidOperationException("无效的 MCPEDL 项目标识");
            string path = "search?gameId=" + GameId + "&slug=" + slug + "&pageSize=50";
            var cached = Cache<object>.Read(path);
            if (cached != null) return cached;
            var hits = Json.Arr(Json.Pick(Get(path), "data"))
                .Where(row => string.Equals(Json.Str(Json.Pick(row, "slug"), ""), slug, StringComparison.OrdinalIgnoreCase))
                .Select(ParseProject).Where(p => p != null).ToArray();
            foreach (var p in hits) Cache<Project>.Save(p.id, p);
            return Cache<object>.Save(path, new { hits, totalHits = hits.Length });
        }

        internal static object Search(Dictionary<string, string> query)
        {
            if (query.ContainsKey("mcpedl")) return MatchMcpedl(Param(query, "mcpedl"));
            string type = Param(query, "type", "all"), q = Param(query, "q");
            if (type != "all" && !Classes.ContainsKey(type)) throw new InvalidOperationException("未知的基岩版资源分类");
            if (q.Length > 100) throw new InvalidOperationException("关键词不能超过 100 个字符");
            string term = BedrockResourceQuery.Keyword(q, query);
            int offset = Offset(query);
            int limit = int.TryParse(Param(query, "limit"), out int count) ? Math.Max(1, Math.Min(50, count)) : 24;
            int sort = Param(query, "index") switch { "downloads" => 6, "updated" => 3, "newest" => 11, _ => 2 };
            string path = "search?gameId=" + GameId + (type == "all" ? "" : "&classId=" + Classes[type].Id)
                + "&sortField=" + sort + "&sortOrder=desc&pageSize=" + Math.Min(limit, 10000 - offset) + "&index=" + offset
                + (term.Length == 0 ? "" : "&searchFilter=" + Uri.EscapeDataString(term)) + VersionFilter(query);
            string key = path + "|" + q;
            var cached = Cache<object>.Read(key);
            if (cached != null) return cached;
            var response = Get(path);
            var hits = Json.Arr(Json.Pick(response, "data")).Select(ParseProject)
                .Where(p => p != null && (type == "all" || p.type == type)).ToArray();
            foreach (var p in hits) Cache<Project>.Save(p.id, p);
            return Cache<object>.Save(key, new
            {
                hits, totalHits = Math.Min(10000, Json.Long(Json.Pick(response, "pagination", "totalCount"), hits.Length)),
                searchHint = term == q ? "" : "搜索关键词：" + term
            });
        }

        private static Project ReadProject(string id)
        {
            var cached = Cache<Project>.Read(id);
            if (cached != null) return cached;
            var project = ParseProject(Json.Pick(Get(id), "data"));
            if (project == null || project.id != id) throw new IOException("没有找到对应的基岩版项目");
            return Cache<Project>.Save(id, project);
        }

        private static Release ParseFile(object row, Project project)
        {
            if (Json.Long(Json.Pick(row, "gameId")) != GameId || Json.Str(Json.Pick(row, "modId")) != project.id
                || !Json.Bool(Json.Pick(row, "isAvailable"))) return null;
            string id = Json.Str(Json.Pick(row, "id"), ""), fileName = Json.Str(Json.Pick(row, "fileName"), "");
            if (!IsId(id) || !BedrockResourceInstall.IsSupportedFileName(fileName)) return null;
            long number = long.Parse(id, System.Globalization.CultureInfo.InvariantCulture);
            long size = Json.Long(Json.Pick(row, "fileLength"));
            string url = Json.Str(Json.Pick(row, "downloadUrl"), "");
            string sha1 = Json.Arr(Json.Pick(row, "hashes")).Where(h => Json.Long(Json.Pick(h, "algo")) == 1)
                .Select(h => Json.Str(Json.Pick(h, "value"), "")).FirstOrDefault(h => h.Length == 40 && h.All(Uri.IsHexDigit)) ?? "";
            return new Release
            {
                id = id, fileName = fileName, name = Json.Str(Json.Pick(row, "displayName"), fileName),
                date = Json.Str(Json.Pick(row, "fileDate"), ""), size = size, Sha1 = sha1,
                gameVersions = Versions(Json.Arr(Json.Pick(row, "gameVersions")).OfType<string>()),
                Url = project.CanDistribute && size > 0 && sha1.Length > 0
                    && IsCdn(url, "/files/" + number / 1000 + "/" + number % 1000 + "/") ? url : ""
            };
        }

        internal static object Files(Dictionary<string, string> query)
        {
            string id = ReadId(Param(query, "id")), mc = Param(query, "mc");
            int offset = Offset(query);
            string path = id + "/files?pageSize=" + Math.Min(FilesPerPage, 10000 - offset) + "&index=" + offset + VersionFilter(query);
            var cached = Cache<object>.Read(path);
            if (cached != null) return cached;
            var project = ReadProject(id);
            var response = Get(path);
            var rows = Json.Arr(Json.Pick(response, "data"));
            // Some maps list a dependency pack ahead of the actual world. Prefer the world without hiding the pack.
            var files = rows.Select(r => ParseFile(r, project))
                .Where(f => f != null && (mc.Length == 0 || f.gameVersions.Contains(mc, StringComparer.OrdinalIgnoreCase)))
                .OrderByDescending(f => project.type == "map" && (f.fileName.EndsWith(".mcworld", StringComparison.OrdinalIgnoreCase)
                    || f.fileName.EndsWith(".mctemplate", StringComparison.OrdinalIgnoreCase))).ToArray();
            foreach (var file in files) Cache<Release>.Save(id + "/" + file.id, file);
            long totalHits = Math.Min(10000, Json.Long(Json.Pick(response, "pagination", "totalCount"), rows.Length));
            int nextOffset = offset + rows.Length;
            return Cache<object>.Save(path, new { project, files, totalHits, nextOffset, next = rows.Length > 0 && nextOffset < totalHits });
        }

        internal static Dictionary<string, object> ResolveFile(string projectId, string fileId)
        {
            ReadId(projectId);
            ReadId(fileId);
            var project = ReadProject(projectId);
            var file = Cache<Release>.Read(projectId + "/" + fileId)
                ?? ParseFile(Json.Pick(Get(projectId + "/files/" + fileId), "data"), project);
            if (file == null || file.id != fileId) throw new IOException("没有找到对应的基岩版资源文件");
            return new Dictionary<string, object>
            {
                { "fileName", file.fileName }, { "url", project.CanDistribute ? file.Url : "" },
                { "sha1", file.Sha1 }, { "size", file.size }, { "title", project.title }, { "projectUrl", project.projectUrl }
            };
        }
    }
}
