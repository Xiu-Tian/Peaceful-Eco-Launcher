using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Pel
{
    /// <summary>
    /// 常见模组的中文名与中文搜索别名。翻译接口不稳定时，本地表至少能保证
    /// Sodium / Create / Iris 这类常用模组显示和搜索正常。
    /// </summary>
    internal static class ModNames
    {
        private static readonly Dictionary<string, string> ModIdChinese =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "sodium", "钠" }, { "modmenu", "模组菜单" }, { "lithium", "锂" },
            // Keep project brands intact when no stable translated title exists, and add a
            // short Chinese descriptor so filename localization remains useful offline.
            { "corgilib", "CorgiLib 核心库" }, { "geckolib", "GeckoLib 动画库" },
            { "kubejs", "KubeJS 脚本" }, { "cataclysm", "灾变" },
            { "rubidium", "铷" }, { "create", "机械动力" }, { "jei", "JEI 物品管理器" },
            { "rei", "REI 物品管理器" }, { "emi", "EMI 物品管理器" },
            { "appleskin", "苹果皮" }, { "journeymap", "旅行地图" },
            { "entityculling", "实体剔除" }, { "ferritecore", "铁氧体核心" },
            { "modernfix", "ModernFix 现代化修复" }, { "iris", "Iris 光影" },
            { "oculus", "Oculus 光影" }, { "jade", "玉 Jade" },
            { "xaerominimap", "Xaero 小地图" }, { "xaeroworldmap", "Xaero 世界地图" },
            { "farmersdelight", "农夫乐事" }, { "mekanism", "通用机械" },
            { "botania", "植物魔法" }, { "patchouli", "帕秋莉手册" },
            { "curios", "Curios 饰品栏" }, { "cloth_config", "Cloth Config API" },
            { "architectury", "Architectury API" }, { "fabric-api", "Fabric API" },
            { "fabric_api", "Fabric API" }, { "mcwifipnp", "更高级联机设置" },
        };

        private static readonly Dictionary<string, string> Chinese =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "sodium", "钠" }, { "lithium", "锂" }, { "rubidium", "铷" },
            { "magnesium", "镁" }, { "indium", "铟" }, { "krypton", "氪" },
            { "starlight", "星光" }, { "iris", "Iris 光影" }, { "iris shaders", "Iris 光影" },
            { "oculus", "Oculus 光影" }, { "embeddium", "Embeddium 优化" },
            { "create", "机械动力" }, { "create crafts & additions", "机械动力：附加" },
            { "create mechanical extentions", "机械动力：更多机械" },
            { "farmer's delight", "农夫乐事" }, { "appleskin", "苹果皮" },
            { "jei", "JEI 物品管理器" }, { "just enough items", "JEI 物品管理器" },
            { "rei", "REI 物品管理器" }, { "roughly enough items", "REI 物品管理器" },
            { "emi", "EMI 物品管理器" }, { "mod menu", "模组菜单" },
            { "fabric api", "Fabric API" }, { "architectury api", "Architectury API" },
            { "cloth config api", "Cloth Config API" }, { "forge config api port", "Forge Config API Port" },
            { "entity culling", "实体剔除" }, { "ferritecore", "铁氧体核心" },
            { "modernfix", "ModernFix 现代化修复" }, { "immediatelyfast", "立即加速" },
            { "memory leak fix", "内存泄漏修复" }, { "badoptimizations", "糟糕优化" },
            { "moreculling", "更多剔除" }, { "dynamic fps", "动态帧率" },
            { "journeymap", "旅行地图" }, { "xaero's minimap", "Xaero 小地图" },
            { "xaero's world map", "Xaero 世界地图" }, { "jade", "玉 Jade" },
            { "wthit", "WTHIT" }, { "mouse tweaks", "鼠标手势" },
            { "controlling", "Controlling 按键控制" }, { "toast control", "Toast Control" },
            { "betterf3", "BetterF3" }, { "zoomify", "Zoomify 缩放" },
            { "continuity", "Continuity 连接材质" }, { "sodium extra", "钠：扩展" },
            { "applied energistics 2", "应用能源 2" }, { "refined storage", "精致存储" },
            { "mekanism", "通用机械" }, { "botania", "植物魔法" },
            { "projecte", "等价交换 ProjectE" }, { "avaritia", "无尽贪婪 Avaritia" },
            { "the-twilight-forest", "暮色森林" },
            { "the-twilight-forest-unofficial", "暮色森林：非官方移植版" },
            { "the-twilight-forest-dungeons-villages", "暮色森林：地牢与村庄" },
            { "re-avaritia", "无尽贪婪：重生" }, { "avaritianeo", "无尽贪婪 Neo" },
            { "advanced peripherals", "高级外设" }, { "advanced netherite", "高级下界合金" },
            { "advanced loot info", "高级战利品信息显示" }, { "advanced loot info display", "高级战利品信息显示" },
            { "advanced loot info display mod", "高级战利品信息显示" },
            { "advanced netherite (forge / neoforge)", "高级下界合金" },
            { "advanced netherite (forge and neoforge)", "高级下界合金" },
            { "advanced peripherals (forge)", "高级外设" },
            { "advanced peripherals (neoforge)", "高级外设" },
            { "mcwifipnp", "更高级联机设置" },
            { "lan world plug-n-play", "更高级联机设置" },
            { "lan world plug and play", "更高级联机设置" },
            { "biomes o' plenty", "超多生物群系" }, { "biomes o plenty", "超多生物群系" },
            { "terraria", "泰拉瑞亚" }, { "terralith", "Terralith 地形增强" },
            { "geophilic", "地貌增强" }, { "tectonic", "构造地形" },
            { "the aether", "天堂 Aether" }, { "aether", "天堂 Aether" },
            { "mrcrayfish's furniture mod", "MrCrayfish 家具" }, { "carry on", "随身搬运" },
            { "apple skin", "苹果皮" }, { "xaero's minimap fair-play edition", "Xaero 小地图" },
            { "sophisticated storage", "精妙储存" }, { "iron chests", "铁箱" },
            { "lootr", "战利品袋" }, { "gravestone mod", "墓碑" },
            { "the one probe", "探针" }, { "the one probe (top)", "探针" },
            { "ae2", "应用能源 2" }, { "xaero minimap", "Xaero 小地图" },
            { "xaero world map", "Xaero 世界地图" }, { "curios api", "Curios 饰品栏" },
            { "patchouli", "帕秋莉手册" }, { "bookshelf", "书架前置" },
            { "balm", "Balm 前置" }, { "playeranimator", "玩家动画库" },
            { "immersive engineering", "沉浸工程" },
            { "thermal expansion", "热力膨胀" }, { "tinkers' construct", "匠魂" },
            { "blood magic", "血魔法" }, { "astral sorcery", "星辉魔法" },
            { "thaumcraft", "神秘时代" }, { "draconic evolution", "龙之研究" },
            { "industrial craft", "工业时代" }, { "railcraft", "铁路" },
            { "minecolonies", "殖民地" }, { "quark", "夸克" },
            { "chisel", "凿子" }, { "computercraft", "电脑" }, { "opencomputers", "开放式电脑" },
            { "create: steam 'n' rails", "机械动力：蒸汽铁路" },
            { "farmersdelight", "农夫乐事" }, { "better combat", "更好的战斗" },
            { "epic fight", "史诗战斗" }, { "paraglider", "滑翔伞" },
            { "gravestone", "墓碑" },
            { "inventory sorter", "物品栏整理" }, { "inventory profiles next", "物品栏配置" },
            { "roughly searchable", "REI 搜索增强" },
        };

        // Keep project brands when a free translation could mislead.
        private static readonly Dictionary<string, string> LocalDisplayAliases =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "abnormals_delight", "Abnormals 乐事" },
            { "adorablehamsterpets", "可爱的仓鼠宠物" },
            { "amendments", "Amendments 细节改良" },
            { "animalhatmod", "动物帽子" },
            { "any_lanterns", "更多灯笼" },
            { "astikorcarts", "AstikorCarts 马车" },
            { "badmobs", "BadMobs 生物禁刷" },
            { "beekeeperhut", "友与敌：养蜂人小屋" },
            { "betterdays", "BetterDays 时间调节" },
            { "blueprint", "Blueprint 前置库" },
            { "blueprintfix", "Blueprint 材质修复" },
            { "bosschongsheng", "Boss 重生" },
            { "buzzier_bees", "活跃的蜜蜂" },
            { "cataclysmic_crab_spawn", "灾变：螃蟹生成" },
            { "caves_delight", "Alex 的洞穴乐事" },
            { "chefsdelight", "厨师乐事" },
            { "chimes", "风铃" },
            { "citadel", "Citadel 前置库" },
            { "collective", "Collective 前置库" },
            { "connectorextras", "Connector 额外兼容" },
            { "constantmusic", "持续音乐" },
            { "cozy_home", "温馨之家" },
            { "creativecore", "CreativeCore 前置库" },
            { "ctov", "CTOV 村庄重制" },
            { "dailyshop", "每日商店" },
            { "dimensional_stomach", "次元胃袋" },
            { "euphoria_patcher", "Euphoria 光影补丁" },
            { "extrameat", "更多肉类" },
            { "fancytoasts", "FancyToasts 通知美化" },
            { "farmers_structures", "农夫乐事：建筑结构" },
            { "fastboot", "快速启动" },
            { "fastpaintings", "画作渲染优化" },
            { "fishermens_trap", "渔夫的陷阱" },
            { "flowerymooblooms", "友与敌：繁花哞菇" },
            { "freecam", "自由视角" },
            { "ftblibrary", "FTB 前置库" },
            { "moonlight", "Moonlight 月光库" },
            { "morecritterszhcntranslation", "More Critters 简体中文翻译" },
            { "naturecompassxaero", "自然罗盘与 Xaero 地图联动" },
            { "nerb", "移除原版配方书" },
            { "notrample", "防止踩坏耕地" },
            { "openpartiesandclaims", "开放队伍与领地" },
            { "overflowingbars", "状态栏溢出显示" },
            { "packetfixer", "数据包修复" },
            { "royalvariations", "Royal Variations 生物变体" },
            { "servercore", "ServerCore 服务端优化" },
            { "simple_cream", "简单冰淇淋" },
            { "simply_houses", "简易房屋" },
            { "smoothgui", "平滑界面" },
            { "trotting_wagons", "马拉货车" },
            { "twilightdelight", "暮色乐事" },
            { "watut", "玩家动作显示" },
            { "yungsapi", "YUNG 的前置库" },
        };

        // 中文搜索别名：用户输入中文时优先映射到 Modrinth 常用的英文项目名。
        private static readonly Dictionary<string, string> Aliases =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "钠", "Sodium" }, { "钠优化", "Sodium" }, { "锂", "Lithium" },
            { "铷", "Rubidium" }, { "镁", "Magnesium" }, { "氪", "Krypton" },
            { "星光", "Starlight" }, { "铟", "Indium" },
            { "机械动力", "Create" }, { "机械动力附属", "Create" },
            { "农夫乐事", "Farmer's Delight" }, { "苹果皮", "AppleSkin" },
            { "物品管理器", "Just Enough Items" }, { "jei", "Just Enough Items" },
            { "rei", "Roughly Enough Items" }, { "emi", "EMI" },
            { "模组菜单", "Mod Menu" }, { "旅行地图", "JourneyMap" },
            { "小地图", "Xaero's Minimap" }, { "玉", "Jade" },
            { "实体剔除", "Entity Culling" }, { "铁氧体核心", "FerriteCore" },
            { "现代化修复", "ModernFix" }, { "内存泄漏修复", "Memory Leak Fix" },
            { "等价交换", "ProjectE" }, { "等價交換", "ProjectE" },
            { "无尽贪婪", "Avaritia" }, { "無盡貪婪", "Avaritia" },
            { "暮色森林", "Twilight Forest" }, { "植物魔法", "Botania" },
            { "通用机械", "Mekanism" }, { "应用能源", "Applied Energistics 2" },
            { "精致存储", "Refined Storage" }, { "沉浸工程", "Immersive Engineering" },
            { "热力膨胀", "Thermal Expansion" }, { "匠魂", "Tinkers' Construct" },
            { "神秘时代", "Thaumcraft" }, { "血魔法", "Blood Magic" },
            { "星辉魔法", "Astral Sorcery" }, { "龙之研究", "Draconic Evolution" },
            { "工业时代", "Industrial Craft" }, { "铁路", "Railcraft" },
            { "殖民地", "MineColonies" }, { "精妙背包", "Sophisticated Backpacks" },
            { "储物抽屉", "Storage Drawers" }, { "夸克", "Quark" },
            { "凿子", "Chisel" }, { "电脑", "ComputerCraft" },
            { "开放式电脑", "OpenComputers" }, { "光影", "Iris Shaders" },
            { "高级外设", "Advanced Peripherals" }, { "高级下界合金", "Advanced Netherite" },
            { "高级战利品信息显示", "Advanced Loot Info" },
            { "高清修复", "OptiFine" }, { "优化", "Sodium" },
            { "战斗", "Epic Fight" }, { "传送石碑", "Waystones" },
            { "墓碑", "Gravestone" }, { "尸体", "Corpse" },
            { "物品栏整理", "Inventory Sorter" }, { "滑翔伞", "Paraglider" },
        };

        internal static Dictionary<string, string> ModIdChineseSnapshot() => new Dictionary<string, string>(ModIdChinese, StringComparer.OrdinalIgnoreCase);
        internal static Dictionary<string, string> ChineseSnapshot() => new Dictionary<string, string>(Chinese, StringComparer.OrdinalIgnoreCase);
        internal static Dictionary<string, string> LocalDisplayAliasesSnapshot() => new Dictionary<string, string>(LocalDisplayAliases, StringComparer.OrdinalIgnoreCase);
        internal static Dictionary<string, string> SearchAliasesSnapshot() => new Dictionary<string, string>(Aliases, StringComparer.OrdinalIgnoreCase);

        // PEL's existing local names are also candidates for fuzzy mod queries.
        // Keep one keyword per name; preserve explicitly maintained aliases first.
        internal static IEnumerable<KeyValuePair<string, string>> LocalSearchAliases()
        {
            return Aliases.Concat(Chinese.Where(pair => Geode.Core.Translate.HasChinese(pair.Value))
                .Select(pair => new KeyValuePair<string, string>(pair.Value, pair.Key)))
                .GroupBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase).Select(group => group.First());
        }

        public static string ChineseName(string title, string slug = null)
        {
            if (string.Equals(slug, "mcwifipnp", StringComparison.OrdinalIgnoreCase) || (title ?? "").IndexOf("mcwifipnp", StringComparison.OrdinalIgnoreCase) >= 0 || string.Equals(slug, "RTWpcTBp", StringComparison.OrdinalIgnoreCase)) return "更高级联机设置";
            if (string.IsNullOrWhiteSpace(title)) return "";
            if (Geode.Core.Translate.HasChinese(title)) return title;
            foreach (string key in new[] { slug, title })
            {
                if (string.IsNullOrWhiteSpace(key)) continue;
                string value = key.Trim();
                string hit;
                if (Chinese.TryGetValue(value, out hit)) return hit;
                string identity = NameIdentity(value);
                foreach (var pair in Chinese.OrderByDescending(item => item.Key.Length))
                {
                    string known = NameIdentity(pair.Key);
                    if (known.Length == 0) continue;
                    if (identity == known) return pair.Value;
                    // Platform/build labels are frequently appended by CurseForge titles.
                    // Match the stable project name only at a visible word boundary.
                    if (key == title && identity.StartsWith(known, StringComparison.Ordinal)
                        && HasNameBoundary(value, pair.Key)) return pair.Value;
                }
            }
            return "";
        }

        public static string ChineseNameForMod(string modId, string realName)
        {
            string result;
            if (!string.IsNullOrWhiteSpace(modId) && ModIdChinese.TryGetValue(modId.Trim(), out result)) return result;
            if (!string.IsNullOrWhiteSpace(modId) && LocalDisplayAliases.TryGetValue(modId.Trim(), out result)) return result;
            return ChineseName(realName, modId);
        }

        private static string NameIdentity(string value)
        {
            return new string((value ?? "").ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
        }

        private static bool HasNameBoundary(string value, string known)
        {
            if (value.Length <= known.Length) return false;
            // Compare a separator-preserving prefix because the identity comparison above
            // intentionally ignores punctuation and whitespace.
            string normalizedTitle = Regex.Replace(value, @"\s*\((?:forge|fabric|neoforge|quilt)(?:\s*[/+&]\s*(?:forge|fabric|neoforge|quilt))*\)\s*$", "", RegexOptions.IgnoreCase).Trim();
            string normalizedKnown = known.Trim();
            if (normalizedTitle.Length <= normalizedKnown.Length) return false;
            if (!normalizedTitle.StartsWith(normalizedKnown, StringComparison.OrdinalIgnoreCase)) return false;
            char next = normalizedTitle[normalizedKnown.Length];
            return char.IsWhiteSpace(next) || char.IsPunctuation(next) || char.IsSymbol(next);
        }

        /// <summary>把中文搜索词转成 Modrinth 更容易命中的英文关键词。</summary>
        public static string SearchEnglish(string query, string type = "mod")
        {
            if (string.IsNullOrWhiteSpace(query)) return query;
            if (!Geode.Core.Translate.HasChinese(query)) return query.Trim();
            string normalized = query.Trim();
            if ((type == "mod" || string.IsNullOrEmpty(type)) && (normalized.Contains("更高级联机设置") || normalized.Contains("更高级的联机设置"))) return "mcwifipnp";
            if (type == "mod" || string.IsNullOrEmpty(type))
            {
                if (Aliases.TryGetValue(normalized, out var keyword)) return keyword;
                var matches = Chinese.Where(pair => string.Equals(pair.Value, normalized, StringComparison.OrdinalIgnoreCase))
                    .Select(pair => pair.Key).OrderByDescending(name => name.Length).ToArray();
                if (matches.Length > 0) return matches[0];
            }
            string translated = Geode.Core.Translate.ToEnglish(normalized);
            return string.IsNullOrWhiteSpace(translated) ? normalized : translated;
        }

        public static string ModrinthUrl(string projectType, string slug, string id)
        {
            string kind = "mod";
            if (string.Equals(projectType, "modpack", StringComparison.OrdinalIgnoreCase)) kind = "modpack";
            else if (string.Equals(projectType, "resourcepack", StringComparison.OrdinalIgnoreCase)) kind = "resourcepack";
            else if (string.Equals(projectType, "shader", StringComparison.OrdinalIgnoreCase)) kind = "shader";
            else if (string.Equals(projectType, "datapack", StringComparison.OrdinalIgnoreCase)) kind = "datapack";
            string key = string.IsNullOrWhiteSpace(slug) ? id : slug;
            if (string.IsNullOrWhiteSpace(key)) return "";
            return "https://modrinth.com/" + kind + "/" + Uri.EscapeDataString(key);
        }

        /// <summary>
        /// PCL2 风格：把下载后的模组文件名改成「[中文名] 原文件名.jar」。
        /// </summary>
        public static string PrefixFileName(string path, string chineseName)
        {
            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(chineseName)
                || !System.IO.File.Exists(path)) return path;
            string dir = System.IO.Path.GetDirectoryName(path);
            string file = System.IO.Path.GetFileName(path);
            string safeName = chineseName.Trim();
            foreach (char c in System.IO.Path.GetInvalidFileNameChars())
                safeName = safeName.Replace(c, ' ');
            safeName = safeName.Trim();
            if (safeName.Length == 0) return path;
            string prefix = "[" + safeName + "] ";
            if (file.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return path;
            string dest = System.IO.Path.Combine(dir, prefix + file);
            int index = 2;
            while (System.IO.File.Exists(dest))
                dest = System.IO.Path.Combine(dir, prefix + "(" + index++ + ") " + file);
            System.IO.File.Move(path, dest);
            return dest;
        }
    }
}
