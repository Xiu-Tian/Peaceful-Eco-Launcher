using System;
using System.Collections.Generic;
using System.IO;
using Geode.Core;

namespace Pel
{
    // PEL 自编展示名和简述，不是作者原文的逐字翻译。只以区分大小写的
    // 平台和项目 ID 关联，避免同名项目、改名和跨平台 slug 冲突。
    internal static class ResourceLocalization
    {
        private sealed class Copy
        {
            internal readonly string Name, Summary;
            internal Copy(string name, string summary) { Name = name; Summary = summary; }
        }

        internal static Dictionary<string, object> Apply(Dictionary<string, object> project)
        {
            string source = Json.Str(Json.Pick(project, "source"), "Modrinth");
            string id = Json.Str(Json.Pick(project, "id"));
            string title = Json.Str(Json.Pick(project, "title"));
            string description = Json.Str(Json.Pick(project, "description"));
            if (!Catalog.TryGetValue(source + "|" + id, out var local))
                Catalog.TryGetValue(Json.Str(Json.Pick(project, "alternateSource")) + "|" + Json.Str(Json.Pick(project, "alternateId")), out local);
            if (!Translate.HasChinese(title))
            {
                if (local != null)
                {
                    project["titleChinese"] = local.Name;
                    project["titleSource"] = "local";
                }
                else if (!Translate.HasChinese(Json.Str(Json.Pick(project, "titleChinese"))))
                {
                    string wiki = source == "Modrinth" && Json.Str(Json.Pick(project, "projectType")) == "mod"
                        ? McmodLinks.CachedTitle(Json.Str(Json.Pick(project, "slug"))) : null;
                    string scope = source + "|" + Json.Str(Json.Pick(project, "projectType"), "mod") + "|" + Json.Str(Json.Pick(project, "id"));
                    string name = wiki ?? Translate.CachedName(title, scope);
                    if (name != null)
                    {
                        project["titleChinese"] = name;
                        project["titleSource"] = wiki != null ? "mcmod" : "machine";
                    }
                }
            }
            if (string.IsNullOrWhiteSpace(description) || Translate.NeedsDescription(description))
            {
                string summary = local?.Summary ?? CachedSummary(source, id, description);
                if (summary != null)
                {
                    project["descriptionOriginal"] = description;
                    project["descriptionTranslated"] = local?.Summary == null;
                    project["descriptionLocal"] = local?.Summary != null;
                    project["description"] = summary;
                }
            }
            return project;
        }

        private static readonly Dictionary<string, Copy> Catalog = LoadCatalog();

        internal static string CachedSummary(string source, string id, string original)
        {
            if (Catalog.TryGetValue(source + "|" + id, out var local) && local.Summary != null) return local.Summary;
            if (!Translate.NeedsDescription(original)) return null;
            return Translate.CachedProjectDescription(source, id, original) ?? Translate.CachedDescription(original);
        }

        // 用户可以在 PEL/resource-zh.tsv 新增或纠正映射，重启后生效。
        private static Dictionary<string, Copy> LoadCatalog()
        {
            var entries = new Dictionary<string, Copy>(StringComparer.Ordinal);
            using (var stream = typeof(ResourceLocalization).Assembly.GetManifestResourceStream("resource-zh.tsv"))
                if (stream != null) ReadCatalog(stream, entries);
            if (!string.IsNullOrEmpty(Store.AppDir))
            {
                try
                {
                    string file = Path.Combine(Store.AppDir, "resource-zh.tsv");
                    if (File.Exists(file) && new FileInfo(file).Length <= 4 * 1024 * 1024)
                        using (var stream = File.OpenRead(file)) ReadCatalog(stream, entries);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                { Log.Warn("本地译名库不可用：" + e.GetType().Name); }
            }
            return entries;
        }

        private static void ReadCatalog(Stream stream, Dictionary<string, Copy> entries)
        {
            using (var reader = new StreamReader(stream))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (line.Length == 0 || line[0] == '#' || line.Length > 1024) continue;
                    var parts = line.Split('\t');
                    if (parts.Length < 4 || parts.Length > 5 || !Translate.HasChinese(parts[3]) || parts[3].Length > 80) continue;
                    if (parts[0] != "Modrinth" && parts[0] != "CurseForge") continue;
                    if (!System.Text.RegularExpressions.Regex.IsMatch(parts[1], @"^[A-Za-z0-9_-]{1,64}$")) continue;
                    string key = parts[0] + "|" + parts[1];
                    entries.TryGetValue(key, out var prior);
                    string summary = parts.Length == 5 && Translate.HasChinese(parts[4]) ? parts[4] : prior?.Summary;
                    entries[key] = new Copy(parts[3].Trim(), summary);
                }
            }
        }
    }
}
