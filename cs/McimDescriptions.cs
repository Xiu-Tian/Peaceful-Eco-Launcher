using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Geode.Core;

namespace Pel
{
    // MCIM returns a sparse, unordered collection of existing translations.
    // Send only public project IDs; never send descriptions, searches or API keys.
    internal static class McimDescriptions
    {
        private const int BatchSize = 32;
        private const int TimeoutMs = 6000;

        private sealed class Entry
        {
            internal int Index;
            internal string Source, Id, Original;
        }

        private static bool ValidProject(string source, string id)
        {
            if (string.IsNullOrEmpty(id) || id.Length > 32) return false;
            if (source == "CurseForge")
                return id[0] != '0' && int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n > 0;
            return source == "Modrinth" && id.All(c => (c >= '0' && c <= '9') ||
                (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'));
        }

        // Preserve the legacy text-only API. Null output slots are eligible for AI fallback.
        internal static void Fill(object[] texts, object[] items, string[] output)
        {
            if (items.Length != texts.Length) return;
            var missing = new List<Entry>();
            for (int i = 0; i < texts.Length; i++)
            {
                string source = Json.Pick(items[i], "source") as string;
                string id = Json.Str(Json.Pick(items[i], "projectId"));
                string original = (texts[i] as string)?.Trim();
                if (!ValidProject(source, id) || !Translate.NeedsDescription(original) || original.Length > 16000)
                    continue;
                output[i] = ResourceLocalization.CachedSummary(source, id, original);
                if (output[i] == null)
                    missing.Add(new Entry { Index = i, Source = source, Id = id, Original = original });
            }
            if (missing.Count == 0) return;
            Parallel.ForEach(missing.GroupBy(e => e.Source), platform =>
            {
                var byId = platform.ToLookup(e => e.Id, StringComparer.Ordinal);
                var ids = byId.Select(g => g.Key).ToArray();
                for (int start = 0; start < ids.Length; start += BatchSize)
                {
                    var batch = ids.Skip(start).Take(BatchSize).ToArray();
                    try
                    {
                        if (!Fetch(platform.Key, batch, byId, output)) break;
                    }
                    catch (Exception ex)
                    {
                        // A failed platform must not discard the other platform's results.
                        Log.Warn("MCIM " + platform.Key + " 简介查询失败：" + ex.GetType().Name);
                        break;
                    }
                }
            });
        }

        private static bool Fetch(string source, string[] ids, ILookup<string, Entry> entries, string[] output)
        {
            bool curse = source == "CurseForge";
            var payload = new Dictionary<string, object>();
            if (curse) payload["modids"] = ids.Select(id => int.Parse(id, CultureInfo.InvariantCulture)).ToArray();
            else payload["project_ids"] = ids;
            string url = "https://mod.mcimirror.top/translate/" + (curse ? "curseforge" : "modrinth");
            var response = HttpApi.PostJsonWithTimeout(url, payload, TimeoutMs);
            if (response == null || !response.Ok)
            {
                Log.Warn("MCIM " + source + " 简介查询失败：" + (response == null ? "超时" : "HTTP " + response.Status));
                return false;
            }
            if (!(Json.Parse(response.Body) is object[] rows)) return false;
            foreach (var row in rows)
            {
                string id = Json.Str(Json.Pick(row, curse ? "modid" : "project_id"));
                if (!ids.Contains(id, StringComparer.Ordinal)) continue;
                string original = (Json.Pick(row, "original") as string)?.Trim();
                string translated = (Json.Pick(row, "translated") as string)?.Trim();
                if (string.IsNullOrEmpty(translated) || translated.Length > 16000 ||
                    translated == original || !Translate.HasChinese(translated)) continue;
                bool matched = false;
                foreach (var entry in entries[id])
                {
                    if (entry.Original != original || output[entry.Index] != null) continue;
                    output[entry.Index] = translated;
                    matched = true;
                }
                if (matched) Translate.SaveProjectDescription(source, id, original, translated);
            }
            return true;
        }
    }
}
