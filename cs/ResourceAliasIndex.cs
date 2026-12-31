using System;
using System.Linq;
using System.Text;
using Geode.Core;

namespace Pel
{
    // PEL's maintained aliases. Slugs are optional: record a provider identity
    // only when it is known, rather than guessing from the display name.
    internal static class ResourceAliasIndex
    {
        internal sealed class Entry
        {
            internal readonly string Type, Chinese, Keyword, Modrinth, CurseForge;
            internal readonly bool ExactCurseForge;
            internal readonly string CurseForgeId;
            internal readonly string OfficialTitle;
            internal readonly string[] Keys;

            internal Entry(string type, string chinese, string keyword, string aliases,
                string modrinth = "", string curseForge = "", bool exactCurseForge = false,
                string curseForgeId = "", string officialTitle = "")
            {
                Type = type;
                Chinese = chinese;
                Keyword = keyword;
                Modrinth = modrinth;
                CurseForge = curseForge;
                ExactCurseForge = exactCurseForge;
                CurseForgeId = curseForgeId;
                OfficialTitle = officialTitle;
                Keys = (chinese + "|" + keyword + "|" + aliases).Split('|').Select(Key)
                    .Where(key => key.Length > 0).Distinct().ToArray();
            }

            internal bool MatchesProject(string source, string slug, string title)
            {
                if (ExactCurseForge && source != "CurseForge") return false;
                string known = source == "CurseForge" ? CurseForge : Modrinth;
                return known.Length > 0
                    ? string.Equals(known, slug, StringComparison.OrdinalIgnoreCase)
                    : Key(title) == Key(Keyword);
            }

            internal ModrinthHit OfficialReference(int page, string mc, string loader, string category)
            {
                // Identity is known offline; file compatibility and download
                // availability are not. Never add this entry to filtered results.
                if (!ExactCurseForge || CurseForgeId.Length == 0 || OfficialTitle.Length == 0 || page != 1
                    || !string.IsNullOrEmpty(mc) || !string.IsNullOrEmpty(loader) || !string.IsNullOrEmpty(category)) return null;
                return new ModrinthHit
                {
                    Id = CurseForgeId, Slug = CurseForge, Title = OfficialTitle, TitleChinese = Chinese,
                    Source = "CurseForge", ProjectType = Type, ReferenceOnly = true,
                    ProjectUrl = CurseForgeSearch.ProjectUrl(CurseForge, Type)
                };
            }
        }

        private static readonly Entry[] Entries =
        {
            new Entry("mod", "交错次元", "The Betweenlands", "交錯次元|Betweenlands|TBL|[TBL]交错次元|[ANGRY PIXEL] The Betweenlands",
                curseForge: "angry-pixel-the-betweenlands-mod", exactCurseForge: true,
                curseForgeId: "243363", officialTitle: "[ANGRY PIXEL] The Betweenlands"),
            new Entry("mod", "暮色森林", "Twilight Forest", "暮色|暮色森林官方|暮色森林官方版|官方暮色森林|暮色森林原版|The Twilight Forest",
                curseForge: "the-twilight-forest", exactCurseForge: true,
                curseForgeId: "227639", officialTitle: "The Twilight Forest"),
            new Entry("mod", "暮色森林：非官方移植版", "The Twilight Forest Unofficial",
                "暮色森林非官方版|暮色森林非官方移植|暮色森林Fabric移植", modrinth: "the-twilight-forest-unofficial"),
            new Entry("mod", "钠", "Sodium", "钠优化|鈉|鈉優化", "sodium", "sodium"),
            new Entry("mod", "机械动力", "Create", "機械動力", "create", "create"),
            new Entry("mod", "Iris 光影", "Iris Shaders", "Iris|虹膜光影", "iris", "irisshaders"),
            new Entry("mod", "等价交换", "ProjectE", "等價交換|等价交换2|Equivalent Exchange",
                curseForge: "projecte", exactCurseForge: true),
            new Entry("mod", "无尽贪婪", "Avaritia", "無盡貪婪",
                curseForge: "avaritia", exactCurseForge: true),
            new Entry("mod", "应用能源 2", "Applied Energistics 2", "应用能源|應用能源|AE2"),
            new Entry("mod", "农夫乐事", "Farmer's Delight", "農夫樂事"),
            new Entry("mod", "精妙背包", "Sophisticated Backpacks", "精妙揹包"),
            new Entry("mod", "自然罗盘", "Nature's Compass", "自然羅盤"),
            new Entry("mod", "传送石碑", "Waystones", "傳送石碑"),
            new Entry("mod", "实体剔除", "Entity Culling", "實體剔除"),
            new Entry("mod", "动态帧率", "Dynamic FPS", "动态FPS|動態幀率"),
            new Entry("mod", "生物群系探险家", "Explorer's Compass", "探险家罗盘|探險家羅盤"),
            new Entry("modpack", "机械动力：超越", "Create Above and Beyond", "超越机械动力|机械动力超越"),
            new Entry("modpack", "格雷科技：新视野", "GT New Horizons", "格雷科技新视野|格雷新视野|GTNH"),
            new Entry("modpack", "惊悚生存 RLCraft", "RLCraft", "RLCraft整合包"),
            new Entry("modpack", "优化整合包 Fabulously Optimized", "Fabulously Optimized", "极致优化|FO优化"),
            new Entry("resourcepack", "生动动画", "Fresh Animations", "清新动画|生動動畫"),
            new Entry("resourcepack", "忠实材质", "Faithful", "忠实原版材质|忠實材質"),
            new Entry("resourcepack", "立体方块模型", "Default 3D", "原版3D材质"),
            new Entry("shader", "互补光影", "Complementary", "互補光影|互补"),
            new Entry("shader", "互补光影：重制", "Complementary Reimagined", "互补光影重制版"),
            new Entry("shader", "无界光影", "Complementary Unbound", "互补光影无界"),
            new Entry("shader", "BSL 光影", "BSL Shaders", "BSL"),
            new Entry("shader", "苏斯光影", "SEUS", "蘇斯光影"),
            new Entry("datapack", "地形增强", "Terralith", "地形重塑"),
            new Entry("datapack", "末地拓展", "Nullscape", "末地地形增强"),
            new Entry("datapack", "地狱拓展", "Incendium", "下界拓展|下界地形增强"),
            new Entry("datapack", "一键砍树", "Timber", "砍树数据包"),
        };

        internal static Entry[] EntriesSnapshot() => Entries.ToArray();

        private static readonly Lazy<Entry[]> LocalModEntries = new Lazy<Entry[]>(() =>
            ModNames.LocalSearchAliases().Select(pair => new Entry("mod", pair.Key, pair.Value, "")).ToArray());

        private static string Key(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "";
            return new string(value.Normalize(NormalizationForm.FormKC).ToLowerInvariant()
                .Where(char.IsLetterOrDigit).ToArray());
        }

        internal static Entry Find(string type, string query)
        {
            string key = Key(query);
            if (key.Length == 0) return null;
            var matches = Entries.Where(row => (row.Type == type || string.IsNullOrEmpty(type)) && row.Keys.Contains(key)).Take(2).ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }

        internal static Entry FindForSearch(string type, string query)
        {
            var exact = Find(type, query);
            if (exact != null) return exact;
            if (string.IsNullOrWhiteSpace(query) || query.Length > 64) return null;
            string key = Key(query);
            if (key.Length == 0) return null;
            // Normalize simple shorthand and mistakes locally. A partial match
            // only wins if it points to one project rather than guessing a tie.
            var candidates = Entries.Where(row => row.Type == type || string.IsNullOrEmpty(type));
            if (type == "mod" || string.IsNullOrEmpty(type)) candidates = candidates.Concat(LocalModEntries.Value);

            var ranked = candidates.Select(row => new
                {
                    Row = row,
                    Score = row.Keys.Max(candidate => ScoreKey(key, candidate))
                })
                .Where(match => match.Score > 0)
                .GroupBy(match => match.Row.Type + ":" + Key(match.Row.Keyword))
                .Select(group => new { Row = group.First().Row, Score = group.Max(match => match.Score) })
                .OrderByDescending(match => match.Score).Take(2).ToArray();
            if (ranked.Length == 0 || ranked.Length > 1 && ranked[0].Score - ranked[1].Score < 3) return null;
            var best = ranked[0].Row;
            // A local display alias may match first while its verified identity
            // lives under a different spelling in the curated table.
            return Entries.FirstOrDefault(row => row.Type == best.Type && Key(row.Keyword) == Key(best.Keyword)) ?? best;
        }

        // Use the same typo rule for upstream results of an untranslated
        // keyword, so the catalog's typo-tolerant result is not discarded.
        internal static bool IsCloseTitle(string query, string title)
        {
            if (string.IsNullOrWhiteSpace(query) || string.IsNullOrWhiteSpace(title) || query.Length > 64) return false;
            return ScoreKey(Key(query), Key(title)) >= 35;
        }

        private static int ScoreKey(string query, string candidate)
        {
            if (query.Length == 0 || candidate.Length == 0) return 0;
            if (query == candidate) return 120;
            bool chinese = Translate.HasChinese(query);
            int minPrefix = chinese ? 2 : 4;
            if (query.Length < minPrefix || Translate.HasChinese(candidate) != chinese) return 0;
            int extra = candidate.Length - query.Length;
            if (extra > 0 && candidate.StartsWith(query, StringComparison.Ordinal))
                return 90 - Math.Min(24, extra * 3);
            if (extra > 0 && query.Length >= minPrefix + 1 && candidate.Contains(query))
                return 60 - Math.Min(16, extra * 2);
            if (query.Contains("非官") != candidate.Contains("非官")) return 0;
            if (chinese && extra == 1 && query.Length >= 3)
                return OneMissingLetter(query, candidate);
            if (!chinese && Math.Abs(extra) == 1 && Math.Min(query.Length, candidate.Length) >= 5)
                return extra > 0 ? OneMissingLetter(query, candidate) : OneMissingLetter(candidate, query);
            // For same-length names allow a single substitution or adjacent swap.
            if (extra != 0 || query.Length < (chinese ? 4 : 5)) return 0;
            int first = -1, second = -1;
            for (int i = 0; i < query.Length; i++)
            {
                if (query[i] == candidate[i]) continue;
                if (first < 0) first = i;
                else if (second < 0) second = i;
                else return 0;
            }
            if (second < 0) return 36;
            return second == first + 1 && query[first] == candidate[second] && query[second] == candidate[first] ? 35 : 0;
        }

        private static int OneMissingLetter(string shorter, string longer)
        {
            int i = 0;
            while (i < shorter.Length && shorter[i] == longer[i]) i++;
            while (i < shorter.Length && shorter[i] == longer[i + 1]) i++;
            return i == shorter.Length ? 35 : 0;
        }

        internal static bool AreCrossPlatformSlugsMapped(string first, string second)
        {
            if (string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second)) return false;
            return Entries.Any(row => EqualsSlug(row.Modrinth, first) && EqualsSlug(row.CurseForge, second)
                || EqualsSlug(row.Modrinth, second) && EqualsSlug(row.CurseForge, first));
        }

        internal static string CurseForgeSlugForModrinth(string slug)
            => Entries.FirstOrDefault(row => row.Modrinth.Length > 0 && EqualsSlug(row.Modrinth, slug))?.CurseForge ?? "";

        internal static string ModrinthSlugForCurseForge(string slug)
            => Entries.FirstOrDefault(row => row.CurseForge.Length > 0 && EqualsSlug(row.CurseForge, slug))?.Modrinth ?? "";

        private static bool EqualsSlug(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }
}
