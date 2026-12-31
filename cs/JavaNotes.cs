using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Pel
{
    /// <summary>Java 版的中文简介随启动器发布，不要求用户先下载日志或配置翻译服务。</summary>
    internal static class JavaNotes
    {
        private static readonly Dictionary<string, object> Summaries = LoadSummaries();
        private static readonly Regex Patch = new Regex(@"^(\d+\.\d+)\.\d+$");

        private static Dictionary<string, object> LoadSummaries()
        {
            try
            {
                using (var stream = typeof(JavaNotes).Assembly.GetManifestResourceStream("java-notes-zh.json"))
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                    return Json.Obj(Json.Parse(reader.ReadToEnd())) ?? new Dictionary<string, object>();
            }
            catch (Exception ex)
            {
                Geode.Core.Log.Warn("未能加载内置 Java 版简介：" + ex.Message);
                return new Dictionary<string, object>();
            }
        }

        // Catalog and the cover lookup both return neighbouring patches when an
        // exact match is unavailable. Never borrow another version's article.
        internal static Dictionary<string, object> Brief(string version, Dictionary<string, object> candidate, bool detail = false)
        {
            if (string.IsNullOrWhiteSpace(version)) return null;
            var image = Json.Str(Json.Pick(candidate, "image"));
            var exact = string.Equals(version, Json.Str(Json.Pick(candidate, "version")), StringComparison.OrdinalIgnoreCase)
                ? candidate : null;
            var original = Json.Str(Json.Pick(exact, "short"), "");
            var summary = Json.Str(Json.Pick(Summaries, version));
            var source = "builtin";
            if (string.IsNullOrWhiteSpace(summary))
            {
                summary = Geode.Core.Translate.CachedChinese(original);
                source = "translated";
                if (string.IsNullOrWhiteSpace(summary))
                {
                    // A series overview is not a patch changelog. Never apply it
                    // to snapshots, release candidates or arbitrary instance IDs.
                    var match = Patch.Match(version);
                    summary = match.Success ? Json.Str(Json.Pick(Summaries, match.Groups[1].Value)) : null;
                    source = string.IsNullOrWhiteSpace(summary) ? "unavailable" : "series";
                }
            }
            if (summary == null && exact == null && string.IsNullOrEmpty(image)) return null;
            var brief = new Dictionary<string, object>
            {
                { "version", version }, { "title", "Minecraft " + version }, { "short", summary },
                { "source", source }, { "image", image }, { "date", Json.Pick(exact, "date") }
            };
            if (detail)
            {
                brief["contentPath"] = Json.Pick(exact, "contentPath");
                brief["originalShort"] = original;
            }
            return brief;
        }
    }
}
