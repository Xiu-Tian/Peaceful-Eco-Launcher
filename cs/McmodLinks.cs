using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Pel
{
    internal static class McmodLinks
    {
        private static readonly HttpClient Client = CreateClient();
        private static HttpClient CreateClient()
        {
            var client = new HttpClient();
            client.Timeout = TimeSpan.FromSeconds(10);
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "PeacefulEcoLauncher/" + LauncherUpdater.CurrentVersion().Replace(" ", "-") + " (MCMod page lookup)");
            return client;
        }

        internal sealed class ModEntry
        {
            public string Chinese, English, Url, Summary;
        }

        internal static ModEntry[] ParseSearch(string html, string query)
        {
            var entries = new List<ModEntry>();
            var seen = new HashSet<string>();
            foreach (Match link in Regex.Matches(html, @"<a\b[^>]*\bhref=[""'](?:https:)?//www\.mcmod\.cn/class/([0-9]+)\.html[""'][^>]*>(.{1,600}?)</a>",
                RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromMilliseconds(150)))
            {
                string title = WebUtility.HtmlDecode(Regex.Replace(link.Groups[2].Value, "<[^>]+>", "")).Trim();
                var parts = Regex.Match(title, @"^(?:\[[^\]]+\]\s*)?(.+?)\s*[（(]([^（）()]+)[)）]$");
                if (!parts.Success) continue;
                string chinese = parts.Groups[1].Value.Trim(), english = parts.Groups[2].Value.Trim();
                if (!chinese.Contains(query) || !Regex.IsMatch(english, "[a-zA-Z]") || english.Length > 100) continue;
                string id = link.Groups[1].Value;
                if (!seen.Add(id)) continue;
                int start = link.Index + link.Length;
                string tail = html.Substring(start, Math.Min(1500, html.Length - start));
                var body = Regex.Match(tail, @"^\s*</div>\s*<div class=""body"">(.*?)</div>", RegexOptions.Singleline);
                string summary = WebUtility.HtmlDecode(Regex.Replace(body.Groups[1].Value, "<[^>]+>", ""));
                summary = Regex.Replace(summary, @"\[h\d=[^\]]*\]", "").Trim();
                entries.Add(new ModEntry { Chinese = chinese, English = english, Url = "https://www.mcmod.cn/class/" + id + ".html",
                    Summary = summary.Length > 150 ? summary.Substring(0, 150) + "…" : summary });
                if (entries.Count == 12) break;
            }
            return entries.ToArray();
        }

        internal static async Task<ModEntry[]> SearchChinese(string query)
        {
            try
            {
                using (var timeout = new CancellationTokenSource(3000))
                {
                    string html = await Read("https://search.mcmod.cn/s?key=" + Uri.EscapeDataString(query)
                        + "&filter=1", timeout.Token).ConfigureAwait(false);
                    return ParseSearch(html, query);
                }
            }
            catch (Exception e) when (e is HttpRequestException || e is OperationCanceledException || e is RegexMatchTimeoutException)
            {
                return new ModEntry[0];
            }
        }

        internal static async Task<object> Check(object body)
        {
            string url = Json.Str(Json.Pick(body, "projectUrl")); Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri) || uri.Scheme != "https" || uri.Host != "modrinth.com"
                || !Regex.IsMatch(uri.AbsolutePath, @"^/mod/[A-Za-z0-9_-]+/?$"))
                return new { projectUrl = "", mcmodUrl = "", titleChinese = "" };
            string key = uri.AbsolutePath.TrimEnd('/').Substring(5);
            string confirmed = "", mcmod = "", titleChinese = "";
            try
            {
                using (var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
                {
                    var project = Json.Parse(await Read("https://api.modrinth.com/v2/project/" + Uri.EscapeDataString(key), cancel.Token).ConfigureAwait(false));
                    string slug = Json.Str(Json.Pick(project, "slug"));
                    if (Json.Str(Json.Pick(project, "project_type")) != "mod" || string.IsNullOrEmpty(slug)) return new { projectUrl = "", mcmodUrl = "", titleChinese = "" };
                    confirmed = "https://modrinth.com/mod/" + Uri.EscapeDataString(slug);
                }
                try
                {
                    object resolved = await Resolve(new Dictionary<string, object> { { "projectUrl", confirmed } }).ConfigureAwait(false);
                    mcmod = Json.Str(Json.Pick(resolved, "url"));
                    titleChinese = Json.Str(Json.Pick(resolved, "titleChinese"));
                }
                catch { }
            }
            catch { }
            return new { projectUrl = confirmed, mcmodUrl = mcmod, titleChinese = titleChinese,
                titleSource = string.IsNullOrWhiteSpace(titleChinese) ? "" : "mcmod" };
        }

        // Resolve 只会写入已核对项目链接的条目。列表首屏只读本地，不触发网页查询。
        internal static string CachedTitle(string slug)
        {
            if (string.IsNullOrEmpty(slug) || !Regex.IsMatch(slug, @"\A[A-Za-z0-9_-]{1,128}\z")) return null;
            var cached = Cache.Read("mcmod-links/" + slug + ".json", 24 * 30);
            if (cached == null || !Regex.IsMatch(Json.Str(Json.Pick(cached, "url"), ""),
                @"^https://www\.mcmod\.cn/class/[0-9]+\.html$")) return null;
            string name = Json.Str(Json.Pick(cached, "titleChinese"));
            return Geode.Core.Translate.HasChinese(name) ? name : null;
        }

        internal static async Task<object> Resolve(object body)
        {
            string projectUrl = Json.Str(Json.Pick(body, "projectUrl"), "");
            if (Regex.IsMatch(projectUrl, @"^https://(?:modrinth\.com/(?:modpack|resourcepack|shader|datapack)|www\.curseforge\.com/minecraft/(?:modpacks|texture-packs|shaders|data-packs))/[\w-]+/?$"))
                return await ResolveResource(new Uri(projectUrl), Json.Str(Json.Pick(body, "title"), "")).ConfigureAwait(false);
            Uri projectUri;
            if (!Uri.TryCreate(projectUrl, UriKind.Absolute, out projectUri)
                || projectUri.Scheme != "https" || projectUri.Host != "modrinth.com"
                || !Regex.IsMatch(projectUri.AbsolutePath, @"^/mod/[A-Za-z0-9_-]+/?$"))
                throw new InvalidOperationException("无法识别此模组的 Modrinth 项目。");
            string key = projectUri.AbsolutePath.TrimEnd('/').Substring(5);
            string cacheKey = "mcmod-links/" + key + ".json";
            var cached = Json.Obj(Cache.Read(cacheKey, 24 * 30));
            string cachedUrl = Json.Str(Json.Pick(cached, "url"), "");
            if (Regex.IsMatch(cachedUrl, @"^https://www\.mcmod\.cn/class/[0-9]+\.html$"))
            {
                if (Geode.Core.Translate.HasChinese(Json.Str(Json.Pick(cached, "titleChinese")))) return cached;
                try
                {
                    using (var cachedTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(8)))
                    {
                        string cachedPage = await Read(cachedUrl, cachedTimeout.Token).ConfigureAwait(false);
                        string cachedName = ChineseTitle(cachedPage);
                        if (!string.IsNullOrWhiteSpace(cachedName))
                        {
                            cached["titleChinese"] = cachedName;
                            Cache.Write(cacheKey, Json.Stringify(cached));
                        }
                    }
                }
                catch { }
                return cached;
            }

            using (var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
            {
                try
                {
                    var project = Json.Parse(await Read("https://api.modrinth.com/v2/project/" + Uri.EscapeDataString(key), cancel.Token).ConfigureAwait(false));
                    string slug = Json.Str(Json.Pick(project, "slug"), "");
                    string id = Json.Str(Json.Pick(project, "id"), "");
                    string title = Json.Str(Json.Pick(project, "title"), slug);
                    if (string.IsNullOrEmpty(slug) || string.IsNullOrEmpty(id))
                        throw new InvalidOperationException("无法读取模组的项目标识，请稍后重试。");
                    var visited = new HashSet<string>();
                    foreach (string query in new[] { slug, title })
                    {
                        string results = await Read("https://search.mcmod.cn/s?key=" + Uri.EscapeDataString(query), cancel.Token).ConfigureAwait(false);
                        foreach (Match match in Regex.Matches(results, @"(?:https?:)?//www[.]mcmod[.]cn/class/([0-9]+)[.]html"))
                        {
                            string url = "https://www.mcmod.cn/class/" + match.Groups[1].Value + ".html";
                            if (!visited.Add(url)) continue;
                            if (visited.Count > 8) break;
                            string page = await Read(url, cancel.Token).ConfigureAwait(false);
                            if (!MatchesProject(page, slug, id)) continue;
                            var found = new Dictionary<string, object>
                            {
                                { "url", url }, { "titleChinese", ChineseTitle(page) },
                                { "titleSource", "mcmod" },
                            };
                            Cache.Write(cacheKey, Json.Stringify(found));
                            return found;
                        }
                    }
                    throw new InvalidOperationException("暂未找到与此 Modrinth 项目准确对应的 MC 百科条目。");
                }
                catch (OperationCanceledException)
                {
                    throw new InvalidOperationException("MC 百科条目查询超时，请稍后重试。");
                }
            }
        }

        private static string ChineseTitle(string html)
        {
            if (string.IsNullOrWhiteSpace(html)) return "";
            Match match = Regex.Match(html, @"<title[^>]*>(.*?)</title>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            if (!match.Success) return "";
            string title = WebUtility.HtmlDecode(Regex.Replace(match.Groups[1].Value, "<[^>]+>", " ")).Trim();
            int suffix = title.IndexOf(" - MC百科", StringComparison.OrdinalIgnoreCase);
            if (suffix >= 0) title = title.Substring(0, suffix);
            title = Regex.Replace(title, @"^\s*\[[^\]]{1,40}\]\s*", "");
            title = Regex.Replace(title, @"\s*[（(][^（）()]*[)）].*$", "").Trim();
            return Geode.Core.Translate.HasChinese(title) ? title : "";
        }

        private static async Task<string> Read(string url, CancellationToken token)
        {
            using (var response = await Client.GetAsync(url, token).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            }
        }

        // On-demand only. A similar name is not evidence of a matching project.
        private static async Task<object> ResolveResource(Uri target, string title)
        {
            string path = target.AbsolutePath.TrimEnd('/');
            string slug = path.Substring(path.LastIndexOf('/') + 1);
            string section = path.StartsWith("/modpack/") || path.StartsWith("/minecraft/modpacks/") ? "modpack" : "class";
            string cacheKey = "mcmod-resources/" + target.Host + path + ".json";
            var cached = Cache.Read(cacheKey, 24 * 30);
            string pattern = @"https://www\.mcmod\.cn/" + section + @"/[0-9]+\.html";
            if (Regex.IsMatch(Json.Str(Json.Pick(cached, "url"), ""), "^" + pattern + "$")) return cached;
            if (string.IsNullOrWhiteSpace(title) || title.Length > 160) title = slug;
            using (var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                var visited = new HashSet<string>();
                try
                {
                    foreach (string query in title == slug ? new[] { slug } : new[] { title, slug })
                    {
                        string results = await Read("https://search.mcmod.cn/s?key=" + Uri.EscapeDataString(query), cancel.Token).ConfigureAwait(false);
                        int count = 0;
                        foreach (Match match in Regex.Matches(results, pattern))
                        {
                            if (!visited.Add(match.Value)) continue;
                            string page = await Read(match.Value, cancel.Token).ConfigureAwait(false);
                            if (MatchesOfficialLink(page, target.Host, path, null))
                            {
                                var found = new { url = match.Value };
                                Cache.Write(cacheKey, Json.Stringify(found));
                                return found;
                            }
                            if (++count >= 3) break;
                        }
                    }
                }
                catch (OperationCanceledException) { }
                catch (HttpRequestException) { }
            }
            return new { url = "" };
        }

        // Match only the entry's official project links, never mentions in its description.
        internal static bool MatchesProject(string html, string slug, string id)
        {
            return MatchesOfficialLink(html, "modrinth.com", "/mod/" + slug, "/mod/" + id);
        }

        private static bool MatchesOfficialLink(string html, string host, string expected, string alternate)
        {
            foreach (Match list in Regex.Matches(html, "<ul[^>]*class=\"[^\"]*common-link-icon-frame[^\"]*\"[^>]*>(.*?)</ul>", RegexOptions.Singleline | RegexOptions.IgnoreCase))
            foreach (Match link in Regex.Matches(list.Groups[1].Value, "href=\"([^\"]+)\"", RegexOptions.IgnoreCase))
            {
                string url = WebUtility.HtmlDecode(link.Groups[1].Value);
                const string redirect = "//link.mcmod.cn/target/";
                int at = url.IndexOf(redirect, StringComparison.OrdinalIgnoreCase);
                if (at >= 0)
                {
                    try { url = Encoding.UTF8.GetString(Convert.FromBase64String(url.Substring(at + redirect.Length))); }
                    catch (FormatException) { continue; }
                }
                Uri uri;
                if (!Uri.TryCreate(url, UriKind.Absolute, out uri) || uri.Host != host
                    || (uri.Scheme != "https" && uri.Scheme != "http")) continue;
                string path = uri.AbsolutePath.TrimEnd('/');
                if (string.Equals(path, expected, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(path, alternate, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
    }
}
