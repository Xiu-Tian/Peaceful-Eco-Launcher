using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Geode.Core
{
    /// <summary>某个版本的更新公告。</summary>
    public class PatchNote
    {
        public string Version = "";
        public string Title = "";
        public string DateText = "";
        public string Body = "";        // 已转成纯文本
        public string Id = "";
    }

    /// <summary>
    /// 版本更新公告：来自 Mojang 官方启动器使用的补丁说明接口
    /// （launchercontent.mojang.com/v2/javaPatchNotes.json），
    /// 比抓维基稳定，且每个版本都有完整的更新正文。
    /// </summary>
    public static class PatchNotes
    {
        private const string IndexUrl = "https://launchercontent.mojang.com/v2/javaPatchNotes.json";
        private const string ContentBase = "https://launchercontent.mojang.com/v2/";
        private static readonly TimeSpan CacheAge = TimeSpan.FromHours(12);

        private static List<PatchNote> _index;          // 只存元数据，正文按需取
        private static readonly object _lock = new object();

        private static string CacheDir
        {
            get { return Path.Combine(Paths.CacheDir, "patchnotes"); }
        }

        /// <summary>找某个版本的公告；没有就返回 null。version 用版本清单里的 id。</summary>
        public static PatchNote Find(string version, Job job)
        {
            if (string.IsNullOrEmpty(version)) return null;
            if (job != null) job.Phase = "读取 " + version + " 的更新公告";

            List<PatchNote> index = LoadIndex(job);
            if (index == null || index.Count == 0) return null;

            PatchNote hit = Match(index, version);
            if (hit == null) return null;

            // 正文单独取（带缓存）
            string body = LoadBody(hit, job);
            hit.Body = body ?? "";
            return hit;
        }

        private static PatchNote Match(List<PatchNote> index, string version)
        {
            foreach (PatchNote n in index)
                if (string.Equals(n.Version, version, StringComparison.OrdinalIgnoreCase)) return Clone(n);

            // 有些版本 id 带后缀，做一次宽松匹配
            foreach (PatchNote n in index)
            {
                if (string.IsNullOrEmpty(n.Version)) continue;
                if (version.StartsWith(n.Version, StringComparison.OrdinalIgnoreCase)
                    || n.Version.StartsWith(version, StringComparison.OrdinalIgnoreCase))
                    return Clone(n);
            }
            return null;
        }

        private static PatchNote Clone(PatchNote n)
        {
            return new PatchNote { Id = n.Id, Version = n.Version, Title = n.Title, DateText = n.DateText };
        }

        // ---------- 索引 ----------

        private static List<PatchNote> LoadIndex(Job job)
        {
            lock (_lock)
            {
                if (_index != null) return _index;
            }

            string file = Path.Combine(CacheDir, "index.json");
            string text = null;
            if (IsFresh(file)) text = SafeRead(file);

            if (text == null)
            {
                try
                {
                    if (job != null) job.Phase = "获取更新公告列表";
                    HttpApi.Response resp = HttpApi.Get(IndexUrl, null);
                    if (!resp.Ok || string.IsNullOrEmpty(resp.Body))
                    {
                        Log.Warn("更新公告列表获取失败（HTTP " + resp.Status + "）");
                        text = File.Exists(file) ? SafeRead(file) : null;   // 退化用旧缓存
                    }
                    else
                    {
                        text = resp.Body;
                        U.EnsureDir(CacheDir);
                        U.WriteAllText(file, text);
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn("更新公告列表获取异常：" + ex.Message);
                    text = File.Exists(file) ? SafeRead(file) : null;
                }
            }

            if (text == null) return null;

            List<PatchNote> list = ParseIndex(text);
            lock (_lock) _index = list;
            return list;
        }

        private static List<PatchNote> ParseIndex(string json)
        {
            var list = new List<PatchNote>();
            try
            {
                var root = Json.AsObject(Json.Parse(json));
                List<object> entries = root == null ? null : Json.Arr(root, "entries");
                if (entries == null) return list;
                foreach (object item in entries)
                {
                    var d = Json.AsObject(item);
                    if (d == null) continue;
                    var note = new PatchNote
                    {
                        Id = Json.Str(d, "id"),
                        Version = Json.Str(d, "version"),
                        Title = Json.Str(d, "title"),
                        DateText = ShortDate(Json.Str(d, "date"))
                    };
                    if (!string.IsNullOrEmpty(note.Version)) list.Add(note);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("更新公告列表解析失败：" + ex.Message);
            }
            return list;
        }

        private static string ShortDate(string iso)
        {
            // 2026-10-20T12:15:06.000Z → 2026-10-20
            if (string.IsNullOrEmpty(iso)) return "";
            int t = iso.IndexOf('T');
            return t > 0 ? iso.Substring(0, t) : iso;
        }

        // ---------- 正文 ----------

        private static string LoadBody(PatchNote note, Job job)
        {
            string file = Path.Combine(CacheDir, (note.Id ?? "unknown") + ".txt");
            if (IsFresh(file)) return SafeRead(file);

            try
            {
                string url = ContentBase + "javaPatchNotes/" + Uri.EscapeDataString(note.Id) + ".json";
                HttpApi.Response resp = HttpApi.Get(url, null);
                if (!resp.Ok || string.IsNullOrEmpty(resp.Body)) return null;
                var d = Json.AsObject(Json.Parse(resp.Body));
                if (d == null) return null;

                string html = Json.Str(d, "body");
                string title = Json.Str(d, "title");
                if (!string.IsNullOrEmpty(title)) note.Title = title;
                string date = ShortDate(Json.Str(d, "date"));
                if (!string.IsNullOrEmpty(date)) note.DateText = date;

                string text = HtmlToText(html);
                U.EnsureDir(CacheDir);
                U.WriteAllText(file, text);
                return text;
            }
            catch (Exception ex)
            {
                Log.Warn("更新公告正文获取失败：" + ex.Message);
                return null;
            }
        }

        /// <summary>把补丁说明的 HTML 转成可读纯文本（保留段落与列表行）。</summary>
        public static string HtmlToText(string html)
        {
            if (string.IsNullOrEmpty(html)) return "";

            string s = html;
            // 块级标签 → 换行
            s = s.Replace("\r\n", "\n");
            s = ReplaceTag(s, "br", "\n");
            s = ReplaceTag(s, "p", "\n");
            s = ReplaceTag(s, "li", "\n• ");
            s = ReplaceTag(s, "h1", "\n");
            s = ReplaceTag(s, "h2", "\n\n");
            s = ReplaceTag(s, "h3", "\n\n");
            s = ReplaceTag(s, "h4", "\n\n");
            s = ReplaceTag(s, "div", "\n");
            s = ReplaceTag(s, "tr", "\n");

            // 去掉剩下的所有标签
            var sb = new StringBuilder(s.Length);
            bool inTag = false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '<') { inTag = true; continue; }
                if (c == '>') { inTag = false; continue; }
                if (!inTag) sb.Append(c);
            }

            s = sb.ToString();
            s = s.Replace("&nbsp;", " ").Replace("&amp;", "&").Replace("&lt;", "<")
                 .Replace("&gt;", ">").Replace("&quot;", "\"").Replace("&#39;", "'")
                 .Replace("&#x27;", "'").Replace("&apos;", "'");

            // 压缩空行、去掉行尾空格
            var lines = new List<string>();
            bool lastBlank = true;
            foreach (string raw in s.Split('\n'))
            {
                string line = raw.TrimEnd();
                bool blank = line.Trim().Length == 0;
                if (blank && lastBlank) continue;
                lines.Add(blank ? "" : line);
                lastBlank = blank;
            }
            return string.Join("\n", lines.ToArray()).Trim();
        }

        private static string ReplaceTag(string s, string tag, string replacement)
        {
            s = System.Text.RegularExpressions.Regex.Replace(s,
                "<" + tag + "(\\s[^>]*)?>", replacement,
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            return System.Text.RegularExpressions.Regex.Replace(s,
                "</" + tag + "\\s*>", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }

        // ---------- 缓存工具 ----------

        private static bool IsFresh(string file)
        {
            try
            {
                if (!File.Exists(file)) return false;
                return DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < CacheAge;
            }
            catch { return false; }
        }

        private static string SafeRead(string file)
        {
            try { return File.ReadAllText(file, Encoding.UTF8); }
            catch { return null; }
        }
    }
}
