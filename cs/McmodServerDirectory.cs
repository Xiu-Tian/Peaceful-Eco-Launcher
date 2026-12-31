using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Pel
{
    /// <summary>读取 MC 百科公开服务器列表与详情页；所有第三方 HTML 都在此转成纯文本。</summary>
    internal static class McmodServerDirectory
    {
        private const string Origin = "https://play.mcmod.cn";
        private const int PageSize = 24;
        private const int MaxDetailsPerRequest = 24;
        private static readonly HttpClient Client = CreateClient();
        private static readonly SemaphoreSlim DetailLimit = new SemaphoreSlim(4, 4);
        private static readonly object VersionGate = new object();
        private static DateTime _versionFetchedAt = DateTime.MinValue;
        private static Task<List<Dictionary<string, object>>> _versionRequest;
        private static List<Dictionary<string, object>> _versionOptions = new List<Dictionary<string, object>>();
        private static Dictionary<string, string> _versionIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private static HttpClient CreateClient()
        {
            var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                AllowAutoRedirect = true,
            };
            var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "PeacefulEcoLauncher/" + LauncherUpdater.CurrentVersion().Replace(" ", "-") + " (MCMod server directory)");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "text/html,application/json;q=0.9,*/*;q=0.8");
            return client;
        }

        internal static async Task<object> Search(Dictionary<string, string> query)
        {
            string search = Value(query, "q", 100);
            string type = Value(query, "serverType", 8);
            string line = Value(query, "line", 8);
            string version = Value(query, "mc", 24);
            string whitelist = Value(query, "whitelist", 4);
            string genuine = Value(query, "genuine", 4);
            bool onlineOnly = Value(query, "online", 1) == "1";
            bool modOnly = Value(query, "modOnly", 1) == "1";
            int page;
            if (!int.TryParse(Value(query, "page", 8), out page)) page = 1;
            page = Math.Max(1, Math.Min(500, page));

            // Unfiltered lists do not need the filter page at all.
            List<Dictionary<string, object>> versionOptions;
            lock (VersionGate) versionOptions = _versionOptions;
            string versionId = "";
            if (!string.IsNullOrWhiteSpace(version))
            {
                versionOptions = await EnsureVersionOptions().ConfigureAwait(false);
                lock (VersionGate) _versionIds.TryGetValue(version, out versionId);
                if (string.IsNullOrEmpty(versionId))
                    throw new InvalidOperationException("MC 百科暂无该服务器版本筛选项，请刷新版本列表后重试。");
            }

            if (type != "1" && type != "2") type = "";
            if (line != "1" && line != "2" && line != "3" && line != "4") line = "";
            if (whitelist != "0" && whitelist != "1") whitelist = "";
            if (genuine != "0" && genuine != "1") genuine = "";

            string cacheKey = SearchCacheKey(search, type, line, version, whitelist, genuine, onlineOnly, modOnly, page);
            var cached = Json.Obj(Cache.Read(cacheKey, 0.04)); // 约 2.4 分钟
            if (cached != null) return cached;

            var filters = new Dictionary<string, object>();
            int index = 0;
            AddFilter(filters, ref index, "type", type);
            AddFilter(filters, ref index, "line", line);
            AddFilter(filters, ref index, "version", versionId);
            AddFilter(filters, ref index, "whitelist", whitelist);
            AddFilter(filters, ref index, "genuine", genuine);
            AddFilter(filters, ref index, "search", search);
            filters["page"] = page;
            filters["showOffline"] = onlineOnly ? 0 : 1;
            filters["showModonly"] = modOnly ? 1 : 0;

            try
            {
                using (var form = new FormUrlEncodedContent(new[]
                {
                    new KeyValuePair<string, string>("data", Json.Stringify(filters)),
                }))
                using (var request = new HttpRequestMessage(HttpMethod.Post, Origin + "/frame/serverList/") { Content = form })
                {
                    request.Headers.Referrer = new Uri(Origin + "/list/");
                    request.Headers.TryAddWithoutValidation("Origin", Origin);
                    request.Headers.TryAddWithoutValidation("Cookie", "serverlist_listtype=small");
                    using (var response = await Client.SendAsync(request).ConfigureAwait(false))
                    {
                        response.EnsureSuccessStatusCode();
                        string text = (await response.Content.ReadAsStringAsync().ConfigureAwait(false)).TrimStart('\uFEFF');
                        var payload = Json.Obj(Json.Parse(text));
                        if (payload == null || Json.Long(Json.Pick(payload, "state"), -1) != 0)
                            throw new InvalidOperationException("MC 百科服务器列表暂时不可用。");
                        string html = Json.Str(Json.Pick(payload, "html"), "");
                        var hits = ParseList(html);
                        var pageInfo = ParsePageInfo(html, page, hits.Count);
                        var result = new Dictionary<string, object>
                        {
                            { "hits", hits.ToArray() },
                            { "page", pageInfo.Page },
                            { "totalPages", pageInfo.TotalPages },
                            { "totalHits", pageInfo.TotalHits },
                            { "rangeStart", pageInfo.RangeStart },
                            { "rangeEnd", pageInfo.RangeEnd },
                            { "hasMore", pageInfo.Page < pageInfo.TotalPages },
                            { "versionOptions", versionOptions.ToArray() },
                            { "source", "MC百科找服玩" },
                        };
                        Cache.Write(cacheKey, Json.Stringify(result));
                        return result;
                    }
                }
            }
            catch (Exception error)
            {
                var stale = Json.Obj(Cache.Read(cacheKey, 0));
                if (stale != null) return stale;
                throw new InvalidOperationException("读取 MC 百科服务器列表失败：" + error.Message);
            }
        }

        internal static async Task<object> Details(object body)
        {
            var ids = new List<string>();
            foreach (object raw in Json.Arr(Json.Pick(body, "ids")))
            {
                string id = Json.Str(raw, "").Trim();
                if (Regex.IsMatch(id, @"^\d{1,12}$") && !ids.Contains(id)) ids.Add(id);
                if (ids.Count >= MaxDetailsPerRequest) break;
            }
            var tasks = ids.Select(GetDetailSafe).ToArray();
            var details = await Task.WhenAll(tasks).ConfigureAwait(false);
            return new Dictionary<string, object> { { "details", details } };
        }

        private static async Task<Dictionary<string, object>> GetDetailSafe(string id)
        {
            try { return await GetDetail(id).ConfigureAwait(false); }
            catch
            {
                return new Dictionary<string, object>
                {
                    { "id", id }, { "available", false }, { "title", "" },
                    { "description", "" }, { "ip", "" }, { "mcVersion", "" },
                    { "serverType", "" }, { "lines", new object[0] },
                };
            }
        }

        private static async Task<Dictionary<string, object>> GetDetail(string id)
        {
            string cacheKey = "mcmod-servers/details/" + id + ".json";
            var cached = Json.Obj(Cache.Read(cacheKey, 12));
            if (cached != null) return cached;
            if (!await DetailLimit.WaitAsync(20000).ConfigureAwait(false))
                throw new InvalidOperationException("服务器详情请求较多，请稍后重试。");
            using (new SemaphoreReleaser(DetailLimit))
            {
                cached = Json.Obj(Cache.Read(cacheKey, 12));
                if (cached != null) return cached;
                using (var response = await Client.GetAsync(Origin + "/sv" + id + ".html").ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    string html = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (html.Length > 3 * 1024 * 1024) throw new InvalidOperationException("服务器详情页过大。");
                    string introHtml = ExtractDiv(html, "server-page common-text active");
                    string description = HtmlText(introHtml);
                    if (description.Length > 6000) description = description.Substring(0, 6000).TrimEnd() + "…";
                    var titleMatch = Regex.Match(html, @"<h6\b[^>]*class=[""'][^""']*\btitle\b[^""']*[""'][^>]*>(?<v>[\s\S]*?)</h6>", RegexOptions.IgnoreCase);
                    string title = HtmlText(titleMatch.Success ? titleMatch.Groups["v"].Value : "");
                    string ip = FindServerAddress(description);
                    var result = new Dictionary<string, object>
                    {
                        { "id", id }, { "available", true }, { "title", title },
                        { "description", description }, { "ip", ip },
                        { "mcVersion", ReadInfoField(html, "MC版本") },
                        { "serverType", ReadInfoField(html, "类型") },
                        { "lines", ReadLines(html) },
                        { "sourceUrl", Origin + "/sv" + id + ".html" },
                    };
                    Cache.Write(cacheKey, Json.Stringify(result));
                    return result;
                }
            }
        }

        private static List<Dictionary<string, object>> ParseList(string html)
        {
            var result = new List<Dictionary<string, object>>();
            foreach (Match row in Regex.Matches(html ?? "", @"<li\b[^>]*class=[""'][^""']*\blist_item\b[^""']*[""'][^>]*>(?<v>[\s\S]*?)</li>", RegexOptions.IgnoreCase))
            {
                string item = row.Groups["v"].Value;
                var idMatch = Regex.Match(item, @"/sv(?<id>\d+)\.html", RegexOptions.IgnoreCase);
                if (!idMatch.Success) continue;
                string id = idMatch.Groups["id"].Value;
                var titleMatch = Regex.Match(item, @"<h5\b[^>]*class=[""'][^""']*\btitle\b[^""']*[""'][^>]*>(?<v>[\s\S]*?)</h5>", RegexOptions.IgnoreCase);
                var descMatch = Regex.Match(item, @"<div\b[^>]*class=[""'][^""']*\bdescription\b[^""']*[""'][^>]*>(?<v>[\s\S]*?)</div>", RegexOptions.IgnoreCase);
                var iconMatch = Regex.Match(item, @"<img\b[^>]*class=[""'][^""']*\bfavicon\b[^""']*[""'][^>]*src=[""'](?<v>[^""']+)", RegexOptions.IgnoreCase);
                var playerMatch = Regex.Match(item, @"<div\b[^>]*class=[""'][^""']*\bplayer\b[^""']*[""'][^>]*>(?<v>[\s\S]*?)</div>", RegexOptions.IgnoreCase);
                var pingMatch = Regex.Match(item, @"data-original-title=[""'](?<v>-?\d+\s*ms)[""']", RegexOptions.IgnoreCase);
                string playerText = HtmlText(playerMatch.Success ? playerMatch.Groups["v"].Value : "");
                var playerCounts = Regex.Match(playerText, @"(?<online>[\d,]+)\s*/\s*(?<max>[\d,]+)");
                string name = HtmlText(titleMatch.Success ? titleMatch.Groups["v"].Value : "");
                if (string.IsNullOrWhiteSpace(name)) continue;
                var mods = Regex.Match(item, @"<div\b[^>]*class=[""'][^""']*\bmod\b[^""']*[""'][^>]*>(?<v>[\s\S]*?)</div>", RegexOptions.IgnoreCase);
                result.Add(new Dictionary<string, object>
                {
                    { "id", id }, { "title", name },
                    { "description", HtmlText(descMatch.Success ? descMatch.Groups["v"].Value : "") },
                    { "iconUrl", AbsoluteUrl(iconMatch.Success ? iconMatch.Groups["v"].Value : "") },
                    { "projectUrl", Origin + "/sv" + id + ".html" },
                    { "mcVersion", ParseVersion(descMatch.Success ? HtmlText(descMatch.Groups["v"].Value) : "") },
                    { "online", playerCounts.Success ? ToCount(playerCounts.Groups["online"].Value) : 0 },
                    { "maxPlayers", playerCounts.Success ? ToCount(playerCounts.Groups["max"].Value) : 0 },
                    { "ping", pingMatch.Success ? pingMatch.Groups["v"].Value.Replace(" ", "") : "" },
                    { "hasMods", mods.Success && !string.IsNullOrWhiteSpace(HtmlText(mods.Groups["v"].Value)) },
                    { "descriptionLoaded", false },
                });
            }
            return result;
        }

        private sealed class PageInfo
        {
            internal int Page;
            internal int TotalPages;
            internal int TotalHits;
            internal int RangeStart;
            internal int RangeEnd;
        }

        private static PageInfo ParsePageInfo(string html, int requestedPage, int hitCount)
        {
            string text = HtmlText(html);
            var match = Regex.Match(text, @"当前\s*(?<page>\d+)\s*/\s*(?<pages>\d+)\s*页[，,]?\s*范围内共计\s*(?<total>[\d,]+)\s*台服务器", RegexOptions.IgnoreCase);
            int page = requestedPage, pages = Math.Max(1, requestedPage), total = hitCount;
            if (match.Success)
            {
                int.TryParse(match.Groups["page"].Value, out page);
                int.TryParse(match.Groups["pages"].Value, out pages);
                int.TryParse(match.Groups["total"].Value.Replace(",", ""), out total);
            }
            int start = total == 0 || hitCount == 0 ? 0 : (Math.Max(1, page) - 1) * PageSize + 1;
            return new PageInfo
            {
                Page = Math.Max(1, page), TotalPages = Math.Max(1, pages), TotalHits = Math.Max(0, total),
                RangeStart = start, RangeEnd = start == 0 ? 0 : Math.Min(total, start + hitCount - 1),
            };
        }

        internal static async Task<object> VersionOptions()
        {
            var options = await EnsureVersionOptions().ConfigureAwait(false);
            return new Dictionary<string, object> { { "versionOptions", options.ToArray() } };
        }

        private static Task<List<Dictionary<string, object>>> EnsureVersionOptions()
        {
            lock (VersionGate)
            {
                if ((DateTime.UtcNow - _versionFetchedAt) < (_versionOptions.Count > 0
                    ? TimeSpan.FromHours(12) : TimeSpan.FromSeconds(30)))
                    return Task.FromResult(_versionOptions);
                if (_versionRequest == null || _versionRequest.IsCompleted)
                    _versionRequest = FetchVersionOptions();
                return _versionRequest;
            }
        }

        private static async Task<List<Dictionary<string, object>>> FetchVersionOptions()
        {
            try
            {
                string html = await Client.GetStringAsync(Origin + "/list/").ConfigureAwait(false);
                var options = new List<Dictionary<string, object>>();
                var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (Match match in Regex.Matches(html,
                    @"<a\b(?=[^>]*data-type=[""']version[""'])(?=[^>]*data-id=[""'](?<id>\d+)[""'])[^>]*>(?<v>[\s\S]*?)</a>", RegexOptions.IgnoreCase))
                {
                    string version = HtmlText(match.Groups["v"].Value);
                    string id = match.Groups["id"].Value;
                    if (string.IsNullOrWhiteSpace(version) || ids.ContainsKey(version)) continue;
                    ids[version] = id;
                    options.Add(new Dictionary<string, object> { { "id", version }, { "label", version } });
                }
                if (options.Count > 0)
                {
                    lock (VersionGate)
                    {
                        _versionOptions = options;
                        _versionIds = ids;
                        _versionFetchedAt = DateTime.UtcNow;
                        return _versionOptions;
                    }
                }
            }
            catch { }
            lock (VersionGate)
            {
                // Retry failures soon, but not on every category switch.
                if (_versionOptions.Count == 0) _versionFetchedAt = DateTime.UtcNow;
                return _versionOptions;
            }
        }

        private static void AddFilter(Dictionary<string, object> payload, ref int index, string type, string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return;
            payload[index.ToString()] = new Dictionary<string, object>
            {
                { "type", type }, { "id", id }, { "see", 1 },
            };
            index++;
        }

        private static string SearchCacheKey(string search, string type, string line, string version, string whitelist, string genuine, bool online, bool mods, int page)
        {
            string value = string.Join("|", new[] { search, type, line, version, whitelist, genuine, online ? "1" : "0", mods ? "1" : "0", page.ToString() });
            using (var sha = SHA256.Create())
                return "mcmod-servers/search/" + BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-", "").ToLowerInvariant() + ".json";
        }

        private static string ExtractDiv(string html, string className)
        {
            string classPattern = string.Join(@"\s+", className.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(Regex.Escape));
            var opening = Regex.Match(html ?? "", @"<div\b(?=[^>]*\bclass=[""'][^""']*\b" + classPattern + @"\b[^""']*[""'])[^>]*>", RegexOptions.IgnoreCase);
            if (!opening.Success) return "";
            int contentStart = opening.Index + opening.Length;
            int depth = 1;
            foreach (Match tag in Regex.Matches(html, @"</?div\b[^>]*>", RegexOptions.IgnoreCase))
            {
                if (tag.Index < contentStart) continue;
                if (tag.Value.StartsWith("</", StringComparison.Ordinal)) depth--;
                else depth++;
                if (depth == 0) return html.Substring(contentStart, tag.Index - contentStart);
            }
            return "";
        }

        private static string HtmlText(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            value = Regex.Replace(value, @"(?is)<(script|style)\b[^>]*>[\s\S]*?</\1>", " ");
            value = Regex.Replace(value, @"(?i)<br\s*/?>|</(?:p|div|h[1-6]|li|blockquote|ol|ul|tr)>|</td>", "\n");
            value = Regex.Replace(value, @"<[^>]+>", " ");
            value = WebUtility.HtmlDecode(value).Replace('\u00A0', ' ');
            value = Regex.Replace(value, @"[\t\f\v ]+", " ");
            value = Regex.Replace(value, @" *\r?\n *", "\n");
            value = Regex.Replace(value, @"\n{3,}", "\n\n");
            return value.Trim();
        }

        private static string ReadInfoField(string html, string label)
        {
            var match = Regex.Match(html ?? "", @"<li\b[^>]*>\s*<h6\b[^>]*>\s*" + Regex.Escape(label) + @"\s*[:：]?\s*</h6>\s*<span\b[^>]*>(?<v>[\s\S]*?)</span>", RegexOptions.IgnoreCase);
            return match.Success ? HtmlText(match.Groups["v"].Value) : "";
        }

        private static object[] ReadLines(string html)
        {
            var match = Regex.Match(html ?? "", @"<li\b[^>]*>\s*<h6\b[^>]*>\s*线路\s*[:：]?\s*</h6>\s*<span\b[^>]*class=[""'][^""']*line-list[^""']*[""'][^>]*>(?<v>[\s\S]*?)</span>", RegexOptions.IgnoreCase);
            if (!match.Success) return new object[0];
            return Regex.Matches(match.Groups["v"].Value, @"<a\b[^>]*>(?<v>[\s\S]*?)</a>", RegexOptions.IgnoreCase)
                .Cast<Match>().Select(m => (object)HtmlText(m.Groups["v"].Value)).Where(s => !string.IsNullOrWhiteSpace((string)s)).ToArray();
        }

        private static string FindServerAddress(string text)
        {
            var pattern = @"(?:服务器\s*(?:地址(?:\s*IP)?|IP)|IP(?:\s*地址)?)\s*[：:]\s*(?<ip>\[[0-9a-f:]+\](?::\d{1,5})?|(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z0-9-]{2,63}(?::\d{1,5})?|(?:\d{1,3}\.){3}\d{1,3}(?::\d{1,5})?)";
            var match = Regex.Match(text ?? "", pattern, RegexOptions.IgnoreCase);
            return match.Success ? match.Groups["ip"].Value.Trim() : "";
        }

        private static string ParseVersion(string text)
        {
            var match = Regex.Match(text ?? "", @"\[\s*(?<v>(?:\d+\.)+\d+(?:[-+][\w.-]+)?)\s*\]");
            return match.Success ? match.Groups["v"].Value : "";
        }

        private static int ToCount(string text)
        {
            int value;
            return int.TryParse((text ?? "").Replace(",", ""), out value) ? value : 0;
        }

        private static string AbsoluteUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return "";
            if (url.StartsWith("//", StringComparison.Ordinal)) return "https:" + url;
            Uri parsed;
            if (Uri.TryCreate(url, UriKind.Absolute, out parsed) && parsed.Scheme == "https") return parsed.ToString();
            return "";
        }

        private static string Value(Dictionary<string, string> values, string key, int maxLength)
        {
            string value;
            if (values == null || !values.TryGetValue(key, out value)) return "";
            value = (value ?? "").Trim();
            return value.Length > maxLength ? value.Substring(0, maxLength) : value;
        }

        private sealed class SemaphoreReleaser : IDisposable
        {
            private SemaphoreSlim _semaphore;
            internal SemaphoreReleaser(SemaphoreSlim semaphore) { _semaphore = semaphore; }
            public void Dispose()
            {
                var semaphore = Interlocked.Exchange(ref _semaphore, null);
                if (semaphore != null) semaphore.Release();
            }
        }
    }
}
