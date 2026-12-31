using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Pel
{
    /// <summary>Public server-directory sources with persistent stale cache and an offline curated fallback.</summary>
    internal static class MinecraftServersDirectory
    {
        private const string MslApi = "https://minecraftserverslist.org/api/v1/servers";
        private const string JavaApi = "https://minecraft-java-servers.com/api/v1/servers";
        private const int UiPageSize = 24;
        private static readonly HttpClient Client = CreateClient();
        private static readonly SemaphoreSlim RefreshGate = new SemaphoreSlim(1, 1);

        private static HttpClient CreateClient()
        {
            var handler = new HttpClientHandler { AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate, AllowAutoRedirect = true };
            var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) };
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "PeacefulEcoLauncher/" + LauncherUpdater.CurrentVersion().Replace(" ", "-") + " (public Minecraft server browser)");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
            return client;
        }

        internal static async Task<object> Search(Dictionary<string, string> query)
        {
            string edition = Value(query, "edition") == "bedrock" ? "bedrock" : "java";
            string search = Value(query, "q").Trim();
            int page;
            if (!int.TryParse(Value(query, "page"), out page)) page = 1;
            page = Math.Max(1, Math.Min(1000, page));
            string cacheKey = "pel-servers/catalog-v2/" + edition + ".json";
            object[] catalog = Json.Arr(Cache.Read(cacheKey, 0.25)); // Fresh catalogue cache: 15 minutes.
            string source = catalog != null && catalog.Length > 0 ? "本地缓存" : "";
            string notice = "";

            if (catalog == null || catalog.Length == 0)
            {
                await RefreshGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    catalog = Json.Arr(Cache.Read(cacheKey, 0.25));
                    if (catalog == null || catalog.Length == 0)
                    {
                        try
                        {
                            catalog = await LoadMinecraftServersList(edition).ConfigureAwait(false);
                            source = "minecraftserverslist.org";
                            Cache.Write(cacheKey, Json.Stringify(catalog));
                        }
                        catch (Exception primaryError)
                        {
                            if (edition == "java")
                            {
                                try
                                {
                                    const string backupKey = "pel-servers/catalog-v2/java-secondary.json";
                                    catalog = Json.Arr(Cache.Read(backupKey, 2)); // Stay well below the source's anonymous hourly quota.
                                    if (catalog == null || catalog.Length == 0)
                                    {
                                        catalog = await LoadJavaServers(edition).ConfigureAwait(false);
                                        Cache.Write(backupKey, Json.Stringify(catalog));
                                    }
                                    source = "minecraft-java-servers.com";
                                    Cache.Write(cacheKey, Json.Stringify(catalog));
                                }
                                catch (Exception secondaryError)
                                {
                                    catalog = Json.Arr(Cache.Read("pel-servers/catalog-v2/java-secondary.json", 0));
                                    if (catalog == null || catalog.Length == 0) catalog = Json.Arr(Cache.Read(cacheKey, 0));
                                    if (catalog != null && catalog.Length > 0)
                                    {
                                        source = "上次成功缓存";
                                        notice = "在线目录暂不可用，正在显示上次成功获取的数据。";
                                    }
                                    else
                                    {
                                        catalog = Curated(edition);
                                        source = "PEL 内置精选";
                                        notice = "在线目录暂不可用，当前显示内置精选服务器。";
                                    }
                                    _ = primaryError;
                                    _ = secondaryError;
                                }
                            }
                            else
                            {
                                catalog = Json.Arr(Cache.Read(cacheKey, 0));
                                if (catalog != null && catalog.Length > 0)
                                {
                                    source = "上次成功缓存";
                                    notice = "在线目录暂不可用，正在显示上次成功获取的数据。";
                                }
                                else
                                {
                                    catalog = Curated(edition);
                                    source = "PEL 内置精选";
                                    notice = "在线目录暂不可用，当前显示内置精选服务器。";
                                }
                            }
                        }
                    }
                    else source = "本地缓存";
                }
                finally { RefreshGate.Release(); }
            }

            var hits = (catalog ?? new object[0]).Select(Json.Obj).Where(row => row != null).ToList();
            if (!string.IsNullOrWhiteSpace(search))
                hits = hits.Where(row => (Text(row, "title") + " " + Text(row, "ip") + " " + Text(row, "description")).IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            if (edition == "java" && string.IsNullOrWhiteSpace(search))
            {
                // Hypixel is a permanent curated first entry, independent of upstream rank/order.
                var hypixel = hits.FirstOrDefault(IsHypixel);
                if (hypixel != null) hits.Remove(hypixel);
                hits.Insert(0, hypixel ?? Curated("java").Select(Json.Obj).First(IsHypixel));
            }
            else if (edition == "java")
            {
                var hypixel = hits.FirstOrDefault(IsHypixel);
                if (hypixel != null) { hits.Remove(hypixel); hits.Insert(0, hypixel); }
            }
            int total = hits.Count;
            int pages = Math.Max(1, (int)Math.Ceiling(total / (double)UiPageSize));
            page = Math.Min(page, pages);
            int start = (page - 1) * UiPageSize;
            object[] slice = hits.Skip(start).Take(UiPageSize).Cast<object>().ToArray();
            return new Dictionary<string, object>
            {
                { "hits", slice }, { "page", page }, { "totalPages", pages }, { "totalHits", total },
                { "rangeStart", total == 0 ? 0 : start + 1 }, { "rangeEnd", total == 0 ? 0 : Math.Min(total, start + slice.Length) },
                { "hasMore", page < pages }, { "versionOptions", new object[0] },
                { "source", source }, { "searchHint", notice },
            };
        }

        internal static object VersionOptions() => new Dictionary<string, object> { { "versionOptions", new object[0] } };

        internal static async Task<object> Details(object body)
        {
            // One visible card per call. Keep edition and non-standard ports intact.
            string id = Json.Str(Json.Arr(Json.Pick(body, "ids")).FirstOrDefault(), "");
            string address = First(Json.Obj(body), "address").ToLowerInvariant();
            bool bedrock = Json.Str(Json.Pick(body, "edition")) == "bedrock";
            if (id.Length == 0 || address.Length > 260 ||
                !System.Text.RegularExpressions.Regex.IsMatch(address, @"^[a-z0-9_][a-z0-9._-]*(?::[0-9]{1,5})?$"))
                throw new InvalidOperationException("服务器地址无效。");

            string endpoint = (bedrock ? "bedrock/3/" : "3/") + address;
            string key = "pel-servers/status/" + endpoint.Replace(':', '+') + ".json";
            var detail = Json.Obj(Cache.Read(key, 5.0 / 60));
            if (detail == null)
            {
                try
                {
                    using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8)))
                    {
                        var json = await GetText("https://api.mcsrvstat.us/" + endpoint, timeout.Token).ConfigureAwait(false);
                        var row = Json.Obj(Json.Parse(json));
                        string message = string.Join(" · ", Json.Arr(Json.Pick(row, "motd", "clean"))
                            .Select(line => Json.Str(line, "").Trim()).Where(line => line.Length > 0));
                        string icon = First(row, "icon");
                        if (!icon.StartsWith("data:image/png;base64,iVBORw0KGgo", StringComparison.Ordinal) || icon.Length > 131072)
                            icon = "";
                        if (message.Length == 0 && icon.Length == 0)
                            throw new InvalidOperationException("服务器未返回欢迎语或图标。");
                        detail = new Dictionary<string, object> { { "available", true }, { "motd", message }, { "iconUrl", icon } };
                        Cache.Write(key, Json.Stringify(detail));
                    }
                }
                catch (Exception)
                {
                    detail = Json.Obj(Cache.Read(key, 24)) ?? new Dictionary<string, object> { { "available", false } };
                }
            }
            detail["id"] = id;
            return new Dictionary<string, object> { { "details", new object[] { detail } } };
        }

        private static async Task<object[]> LoadMinecraftServersList(string edition)
        {
            string firstText = await GetText(MslApi + "?page=1").ConfigureAwait(false);
            var first = Json.Obj(Json.Parse(firstText));
            if (first == null) throw new InvalidOperationException("minecraftserverslist.org 返回的 JSON 根节点无效。");
            object[] firstRows = Json.Arr(Json.Pick(first, "servers"));
            int pages = (int)Math.Max(1, Math.Min(100, Json.Long(Json.Pick(first, "pages"), 1)));
            var rows = new List<object>(firstRows ?? new object[0]);
            if (pages > 1)
            {
                var semaphore = new SemaphoreSlim(5, 5);
                var tasks = Enumerable.Range(2, pages - 1).Select(async p =>
                {
                    await semaphore.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        string text = await GetText(MslApi + "?page=" + p).ConfigureAwait(false);
                        var root = Json.Obj(Json.Parse(text));
                        if (root == null) throw new InvalidOperationException("服务器目录分页 JSON 无效。");
                        return Json.Arr(Json.Pick(root, "servers")) ?? new object[0];
                    }
                    finally { semaphore.Release(); }
                }).ToArray();
                foreach (object[] batch in await Task.WhenAll(tasks).ConfigureAwait(false)) rows.AddRange(batch);
            }
            var mapped = rows.Select(row => MapMsl(row, edition)).Where(row => row != null).ToList();
            if (mapped.Count == 0) throw new InvalidOperationException("服务器目录没有返回适用于所选版本的地址。");
            string otherEdition = edition == "java" ? "bedrock" : "java";
            var otherMapped = rows.Select(row => MapMsl(row, otherEdition)).Where(row => row != null).ToArray();
            if (otherMapped.Length > 0)
                Cache.Write("pel-servers/catalog-v2/" + otherEdition + ".json", Json.Stringify(otherMapped));
            return mapped.ToArray();
        }

        private static async Task<object[]> LoadJavaServers(string edition)
        {
            const int perPage = 500;
            string firstText = await GetText(JavaApi + "?page=1&per_page=" + perPage).ConfigureAwait(false);
            var first = Json.Obj(Json.Parse(firstText));
            var meta = Json.Obj(Json.Pick(first, "meta"));
            if (first == null || meta == null) throw new InvalidOperationException("minecraft-java-servers.com 返回的 JSON 分页信息无效。");
            int pages = (int)Math.Max(1, Math.Min(20, Json.Long(Json.Pick(meta, "total_pages"), 1)));
            var rows = new List<object>(Json.Arr(Json.Pick(first, "data")) ?? new object[0]);
            for (int p = 2; p <= pages; p++)
            {
                string text = await GetText(JavaApi + "?page=" + p + "&per_page=" + perPage).ConfigureAwait(false);
                var root = Json.Obj(Json.Parse(text));
                if (root == null) throw new InvalidOperationException("Java 服务器目录分页 JSON 无效。");
                rows.AddRange(Json.Arr(Json.Pick(root, "data")) ?? new object[0]);
            }
            var mapped = rows.Select(row => MapJavaApi(row, edition)).Where(row => row != null).ToList();
            if (mapped.Count == 0) throw new InvalidOperationException("Java 服务器备用目录没有返回适用地址。");
            return mapped.ToArray();
        }

        private static async Task<string> GetText(string url, CancellationToken token = default(CancellationToken))
        {
            using (var response = await Client.GetAsync(url, token).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode) throw new InvalidOperationException("HTTP " + (int)response.StatusCode);
                string contentType = response.Content.Headers.ContentType == null ? "" : response.Content.Headers.ContentType.MediaType;
                if (!string.Equals(contentType, "application/json", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("响应 Content-Type 不是 application/json。");
                return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            }
        }

        private static Dictionary<string, object> MapMsl(object raw, string edition)
        {
            var row = Json.Obj(raw);
            if (row == null) return null;
            string address = edition == "bedrock" ? First(row, "bedrockAddress") : First(row, "javaAddress");
            if (string.IsNullOrWhiteSpace(address)) return null;
            string slug = First(row, "slug");
            string name = First(row, "name");
            string icon = First(row, "iconUrl", "icon_url", "icon");

            return MakeHit("msl:" + (slug.Length > 0 ? slug : address), name.Length > 0 ? name : address,
                address, First(row, "version", "minecraftVersion", "minecraft_version"), First(row, "description", "short_description"), icon, First(row, "bannerUrl", "banner_url"),
                Json.Pick(row, "players"), Json.Pick(row, "maxPlayers"), Json.Bool(Json.Pick(row, "online"), false),
                First(row, "url", "website"), edition, "minecraftserverslist.org");
        }

        private static Dictionary<string, object> MapJavaApi(object raw, string edition)
        {
            var row = Json.Obj(raw);
            if (row == null) return null;
            string address;
            if (edition == "bedrock") address = First(row, "bedrock_address");
            else
            {
                address = First(row, "host");
                long port = Json.Long(Json.Pick(row, "port"), 25565);
                if (address.Length > 0 && port > 0 && port != 25565 && address.IndexOf(':') < 0) address += ":" + port;
            }
            if (string.IsNullOrWhiteSpace(address)) return null;
            string id = Json.Str(Json.Pick(row, "id"), address);
            return MakeHit("mjs:" + id, First(row, "name"), address, First(row, "version"),
                First(row, "short_description"), First(row, "icon_url"), First(row, "banner_url"),
                Json.Pick(row, "players_online"), Json.Pick(row, "players_total"),
                string.Equals(First(row, "status"), "online", StringComparison.OrdinalIgnoreCase),
                First(row, "url", "website", "website_url"), edition, "minecraft-java-servers.com");
        }

        private static Dictionary<string, object> MakeHit(string id, string title, string address, string version,
            string description, string icon, string banner, object online, object max, bool isOnline,
            string url, string edition, string source)
        {
            string editionLabel = edition == "bedrock" ? "基岩版" : "Java 版";
            var lines = new List<object> { editionLabel };
            if (!string.IsNullOrWhiteSpace(version)) lines.Add("版本 " + version);
            if (isOnline) lines.Add("在线");
            return new Dictionary<string, object>
            {
                { "id", id }, { "title", string.IsNullOrWhiteSpace(title) ? address : title },
                { "description", description ?? "" }, { "iconUrl", icon ?? "" }, { "bannerUrl", banner ?? "" },
                { "projectUrl", url ?? "" }, { "sourceUrl", string.IsNullOrWhiteSpace(url) ? "https://" + source : url },
                { "ip", address }, { "mcVersion", version ?? "" }, { "online", Number(online) },
                { "maxPlayers", Number(max) }, { "ping", "" }, { "hasMods", false },
                { "lines", lines.ToArray() }, { "serverTypeLabel", editionLabel }, { "detailsLoaded", false },
                { "edition", edition }, { "sourceLabel", source }, { "isOnline", isOnline },
            };
        }

        private static object[] Curated(string edition)
        {
            if (edition == "bedrock")
            {
                return new object[]
                {
                    MakeHit("curated:applemc", "AppleMC", "play.applemc.fun", "", "", "", "", 0, 0, false, "https://minecraftserverslist.org/servers/applemc", edition, "PEL 内置精选"),
                    MakeHit("curated:foxboxz", "Foxboxz", "foxboxz.minefort.com", "", "", "", "", 0, 0, false, "https://minecraftserverslist.org/servers/foxboxz", edition, "PEL 内置精选"),
                    MakeHit("curated:wafflesmp", "WafflesMP", "play.wafflesmp.gg", "", "", "", "", 0, 0, false, "https://minecraftserverslist.org/servers/wafflesmp", edition, "PEL 内置精选"),
                };
            }
            return new object[]
            {
                MakeHit("curated:hypixel", "Hypixel", "mc.hypixel.net", "", "", "", "", 0, 0, false, "https://minecraftserverslist.org/servers/hypixel", edition, "PEL 内置精选"),
                MakeHit("curated:donutsmp", "DonutSMP", "donutsmp.net", "", "", "", "", 0, 0, false, "https://minecraftserverslist.org/servers/donutsmp", edition, "PEL 内置精选"),
                MakeHit("curated:onelifesmp", "Onelifesmp", "onelifesmp.net", "", "", "", "", 0, 0, false, "https://minecraftserverslist.org/servers/onelifesmp", edition, "PEL 内置精选"),
            };
        }

        private static bool IsHypixel(Dictionary<string, object> row)
        {
            return Text(row, "ip").IndexOf("hypixel", StringComparison.OrdinalIgnoreCase) >= 0
                || Text(row, "title").IndexOf("hypixel", StringComparison.OrdinalIgnoreCase) >= 0;
        }
        private static long Number(object value) { return Json.Long(value, 0); }
        private static string First(Dictionary<string, object> row, params string[] keys)
        {
            foreach (string key in keys) { string value = Json.Str(Json.Pick(row, key), "").Trim(); if (value.Length > 0) return value; }
            return "";
        }
        private static string Text(Dictionary<string, object> row, string key) => Json.Str(Json.Pick(row, key), "");
        private static string Value(Dictionary<string, string> query, string key) => query != null && query.ContainsKey(key) ? query[key] ?? "" : "";
    }
}
