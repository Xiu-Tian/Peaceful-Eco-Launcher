using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Pel
{
    // Small, immutable-at-runtime identity/index layer for offline resource names.
    internal static class ModNameIndex
    {
        internal sealed class Entry
        {
            internal readonly string Type, Chinese, English, Keyword, ModrinthSlug, CurseForgeSlug, ModrinthId, CurseForgeId;
            internal readonly string[] ChineseNames, Aliases;
            internal Entry(string type, string chinese, string english, string keyword, string aliases,
                string modrinthSlug = "", string curseForgeSlug = "", string modrinthId = "", string curseForgeId = "")
            {
                Type = type ?? "mod"; Chinese = chinese ?? ""; English = english ?? ""; Keyword = keyword ?? english ?? "";
                ChineseNames = (Chinese + "|" + (aliases ?? "")).Split('|').Select(s => s.Trim()).Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                Aliases = (aliases ?? "").Split('|').Select(s => s.Trim()).Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                ModrinthSlug = modrinthSlug ?? ""; CurseForgeSlug = curseForgeSlug ?? ""; ModrinthId = modrinthId ?? ""; CurseForgeId = curseForgeId ?? "";
            }
        }
        internal sealed class Resolution { internal readonly string Name, Source; internal Resolution(string name, string source) { Name = name ?? ""; Source = source ?? ""; } }
        internal sealed class SearchCandidate { internal readonly Entry Item; internal readonly int Score; internal SearchCandidate(Entry item, int score) { Item = item; Score = score; } }

        private static readonly Entry[] All;
        private static readonly Dictionary<string, Entry> BySlug, ById, ByTitle;
        private static readonly HashSet<string> AmbiguousSlugs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> AmbiguousIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> AmbiguousTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static ModNameIndex()
        {
            var rows = new List<Entry>();
            foreach (var row in ResourceAliasIndex.EntriesSnapshot())
                rows.Add(new Entry(row.Type, row.Chinese, row.Keyword, row.Keyword, row.Keys == null ? "" : string.Join("|", row.Keys),
                    row.Modrinth, row.CurseForge, "", row.CurseForgeId));
            foreach (var pair in ModNames.ModIdChineseSnapshot()) rows.Add(new Entry("mod", pair.Value, pair.Key, pair.Key, pair.Value));
            foreach (var pair in ModNames.ChineseSnapshot()) rows.Add(new Entry("mod", pair.Value, pair.Key, pair.Key, pair.Value));
            foreach (var pair in ModNames.LocalDisplayAliasesSnapshot()) rows.Add(new Entry("mod", pair.Value, pair.Key, pair.Key, pair.Value));
            foreach (var pair in ModNames.SearchAliasesSnapshot()) rows.Add(new Entry("mod", pair.Key, pair.Value, pair.Value, pair.Key + "|" + pair.Value));
            // Curated additions: stable public project slugs only; IDs are deliberately omitted unless already verified above.
            rows.AddRange(new[] {
                new Entry("mod","钠","Sodium","Sodium","鈉|钠优化|Sodium Optimization","sodium"),
                new Entry("mod","机械动力","Create","Create","機械動力|机械动力模组|Create Mod","create"),
                new Entry("mod","Iris 光影","Iris Shaders","Iris Shaders","虹膜光影|Iris","iris"),
                new Entry("mod","农夫乐事","Farmer's Delight","Farmer's Delight","農夫樂事|农夫的乐事|Farmer Delight","farmers-delight"),
                new Entry("mod","JEI 物品管理器","Just Enough Items","JEI","物品管理器|合成表查询|Just Enough Items","jei"),
                new Entry("mod","苹果皮","AppleSkin","AppleSkin","Apple Skin|苹果饱食度","appleskin"),
                new Entry("mod","Xaero 小地图","Xaero's Minimap","Xaero's Minimap","Xaero小地图|小地图|Xaero Minimap","xaeros-minimap"),
                new Entry("mod","Xaero 世界地图","Xaero's World Map","Xaero's World Map","Xaero世界地图|世界地图|Xaero World Map","xaeros-world-map"),
                new Entry("mod","暮色森林","The Twilight Forest","Twilight Forest","暮色|暮色森林|暮色森林官方|The Twilight Forest","the-twilight-forest"),
                new Entry("mod","锂","Lithium","Lithium","锂优化|Lithium Optimization","lithium"),
                new Entry("mod","模组菜单","Mod Menu","Mod Menu","模组列表|模组管理菜单","modmenu"),
                new Entry("mod","实体剔除","Entity Culling","Entity Culling","实体隐藏|EntityCulling","entityculling"),
                new Entry("mod","铁氧体核心","FerriteCore","FerriteCore","内存优化|Ferrite Core","ferrite-core"),
                new Entry("mod","现代化修复","ModernFix","ModernFix","现代修复|Modern Fix","modernfix"),
                new Entry("mod","玉","Jade","Jade","玉石|信息显示|Jade Mod","jade"),
                new Entry("mod","旅行地图","JourneyMap","JourneyMap","旅行地图模组|Journey Map","journeymap"),
                new Entry("mod","通用机械","Mekanism","Mekanism","機械动力|Mekanism Mod","mekanism"),
                new Entry("mod","植物魔法","Botania","Botania","植物魔法模组|自然魔法","botania"),
                new Entry("mod","帕秋莉手册","Patchouli","Patchouli","帕秋莉|手册前置","patchouli"),
                new Entry("mod","精致存储","Refined Storage","Refined Storage","精致储存|精炼存储","refined-storage"),
                new Entry("mod","应用能源 2","Applied Energistics 2","AE2","应用能源|应用能源2|Applied Energistics","appliedenergistics2"),
                new Entry("mod","光影加载器","Oculus","Oculus","光影|光影模组","oculus"),
                new Entry("mod","连续性","Continuity","Continuity","连接材质|连续材质","continuity"),
                new Entry("mod","动态帧率","Dynamic FPS","Dynamic FPS","动态FPS|动态帧数","dynamic-fps"),
                new Entry("mod","夸克","Quark","Quark","夸克模组","quark"),
                new Entry("mod","Waystones 传送石碑","Waystones","Waystones","传送石碑|传送石","waystones"),
                new Entry("mod","超多生物群系","Biomes O' Plenty","Biomes O' Plenty","超多生物群系|丰富生物群系","biomes-o-plenty"),
                new Entry("mod","地形增强","Terralith","Terralith","地形重塑|地形扩展","terralith"),
                new Entry("mod","灾变","L_Ender's Cataclysm","Cataclysm","灾变模组|灾厄","cataclysm"),
                new Entry("modpack","机械动力：超越","Create: Above and Beyond","Create Above and Beyond","超越机械动力|机械动力超越"),
                new Entry("modpack","格雷科技：新视野","GT New Horizons","GTNH","格雷新视野|格雷科技新视野"),
                new Entry("modpack","惊悚生存 RLCraft","RLCraft","RLCraft","Rlcraft整合包"),
                new Entry("resourcepack","忠实材质","Faithful","Faithful","忠实原版材质|Faithful 32x"),
                new Entry("resourcepack","生动动画","Fresh Animations","Fresh Animations","清新动画"),
                new Entry("shader","互补光影","Complementary Shaders","Complementary","互补|互補光影"),
                new Entry("shader","BSL 光影","BSL Shaders","BSL","BSL"),
                new Entry("datapack","地狱拓展","Incendium","Incendium","下界拓展|地狱地形扩展"),
            });
            All = Merge(rows).ToArray();
            BySlug = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            ById = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            ByTitle = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in All)
            {
                AddIdentity(BySlug, AmbiguousSlugs, row.Type + "|" + Key(row.ModrinthSlug), row);
                AddIdentity(BySlug, AmbiguousSlugs, row.Type + "|" + Key(row.CurseForgeSlug), row);
                AddIdentity(ById, AmbiguousIds, row.Type + "|" + Key(row.ModrinthId), row);
                AddIdentity(ById, AmbiguousIds, row.Type + "|" + Key(row.CurseForgeId), row);
                AddIdentity(ByTitle, AmbiguousTitles, row.Type + "|" + Key(row.English), row);
                AddIdentity(ByTitle, AmbiguousTitles, row.Type + "|" + Key(row.Keyword), row);
                foreach (var name in row.ChineseNames) AddIdentity(ByTitle, AmbiguousTitles, row.Type + "|" + Key(name), row);
            }
        }
        private static IEnumerable<Entry> Merge(IEnumerable<Entry> source)
        {
            foreach (var group in source.Where(x => x != null && !string.IsNullOrWhiteSpace(x.Chinese))
                .GroupBy(x => x.Type + "|" + Key(x.English.Length == 0 ? x.Keyword : x.English), StringComparer.OrdinalIgnoreCase))
            {
                Entry first = group.First();
                string aliases = string.Join("|", group.SelectMany(x => x.ChineseNames).Distinct(StringComparer.OrdinalIgnoreCase));
                Entry preferred = group.FirstOrDefault(x => x.ModrinthSlug.Length > 0 || x.CurseForgeSlug.Length > 0) ?? first;
                yield return new Entry(first.Type, first.Chinese, first.English, first.Keyword, aliases,
                    preferred.ModrinthSlug, preferred.CurseForgeSlug, preferred.ModrinthId, preferred.CurseForgeId);
            }
        }
        private static void AddIdentity(Dictionary<string, Entry> map, HashSet<string> ambiguous, string key, Entry row)
        {
            if (key.EndsWith("|", StringComparison.Ordinal) || ambiguous.Contains(key)) return;
            if (!map.ContainsKey(key)) map[key] = row;
            else if (map[key].Chinese != row.Chinese) { map.Remove(key); ambiguous.Add(key); }
        }
        private static string Key(string value) => string.IsNullOrWhiteSpace(value) ? "" : new string(value.Normalize(NormalizationForm.FormKC).ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
        internal static Resolution Resolve(string type, string title, string slug, string id)
        {
            type = string.IsNullOrWhiteSpace(type) ? "mod" : type;
            Entry row; string key;
            if (!string.IsNullOrWhiteSpace(slug) && BySlug.TryGetValue(type + "|" + Key(slug), out row)) return new Resolution(row.Chinese, "local");
            if (!string.IsNullOrWhiteSpace(id) && ById.TryGetValue(type + "|" + Key(id), out row)) return new Resolution(row.Chinese, "local");
            if (!string.IsNullOrWhiteSpace(title) && ByTitle.TryGetValue(type + "|" + (key = Key(title)), out row)) return new Resolution(row.Chinese, "local");
            return new Resolution("", "");
        }
        internal static SearchCandidate[] Search(string type, string query)
        {
            string q = Key(query);
            if (q.Length < 2 || !TranslateHasChinese(query)) return new SearchCandidate[0];
            var ranked = All.Where(row => row.Type == type || string.IsNullOrEmpty(type))
                .Select(row => new SearchCandidate(row, row.ChineseNames.Select(name => Similarity(q, Key(name))).Concat(new[] { Similarity(q, Key(row.Chinese)), Similarity(q, Key(row.Keyword)) }).Max()))
                .Where(x => x.Score >= 45).GroupBy(x => x.Item.Type + "|" + Key(x.Item.English)).Select(g => g.OrderByDescending(x => x.Score).First())
                .OrderByDescending(x => x.Score).ThenBy(x => x.Item.English, StringComparer.OrdinalIgnoreCase).Take(3).ToArray();
            return ranked;
        }
        private static bool TranslateHasChinese(string s) => !string.IsNullOrEmpty(s) && s.Any(c => c >= 0x4e00 && c <= 0x9fff);
        private static int Similarity(string q, string candidate)
        {
            if (q.Length < 2 || candidate.Length == 0) return 0;
            if (q == candidate) return 120;
            if (candidate.Contains(q)) return 88 + Math.Min(20, q.Length * 2);
            if (q.Contains(candidate) && candidate.Length >= 3) return 72 + Math.Min(20, candidate.Length * 2);
            if (q.Length >= 3 && candidate.Length >= 3)
            {
                int common = q.Intersect(candidate).Count();
                int score = common * 100 / Math.Max(q.Length, candidate.Length);
                if (score >= 65) return 45 + score / 3;
            }
            return 0;
        }
        internal static Entry[] Enumerate() => All.ToArray();
    }
}

