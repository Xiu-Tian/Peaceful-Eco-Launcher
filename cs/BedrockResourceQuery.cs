using System;
using System.Collections.Generic;

namespace Pel
{
    internal static class BedrockResourceQuery
    {
        // Bedrock keywords, not exact Java project aliases. Common searches work
        // even when the optional translation service isn't available.
        private static readonly Dictionary<string, string> Keywords = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "空岛", "skyblock" }, { "空島", "skyblock" }, { "空岛生存", "skyblock" }, { "空島生存", "skyblock" },
            { "单方块", "one block" }, { "單方塊", "one block" }, { "跑酷", "parkour" }, { "生存", "survival" },
            { "冒险", "adventure" }, { "冒險", "adventure" }, { "解谜", "puzzle" }, { "解謎", "puzzle" },
            { "城市", "city" }, { "城堡", "castle" }, { "恐怖", "horror" }, { "红石", "redstone" }, { "紅石", "redstone" },
            { "家具", "furniture" }, { "背包", "backpack" }, { "武器", "weapon" }, { "枪械", "gun" }, { "槍械", "gun" },
            { "汽车", "car" }, { "汽車", "car" }, { "动物", "animal" }, { "動物", "animal" }, { "恐龙", "dinosaur" },
            { "恐龍", "dinosaur" }, { "僵尸", "zombie" }, { "殭屍", "zombie" }, { "魔法", "magic" },
            { "小地图", "minimap" }, { "小地圖", "minimap" }, { "光影", "shader" }, { "光追", "RTX" },
            { "写实", "realistic" }, { "寫實", "realistic" }, { "高清", "HD" }, { "夜视", "night vision" },
            { "夜視", "night vision" }, { "界面", "UI" }, { "动画", "animation" }, { "動畫", "animation" },
        };

        internal static string Keyword(string text, Dictionary<string, string> query)
        {
            text = (text ?? "").Trim();
            if (query.TryGetValue("originalQuery", out var original) && original == "1") return text;
            if (Keywords.TryGetValue(text, out var keyword)) return keyword;
            return ModNames.SearchEnglish(text, "bedrock");
        }
    }
}
