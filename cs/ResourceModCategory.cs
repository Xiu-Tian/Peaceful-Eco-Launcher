using System;
using System.Collections.Generic;
using System.Linq;

namespace Pel
{
    /// <summary>Shared category keys mapped to each provider's native mod taxonomy.</summary>
    internal static class ResourceModCategory
    {
        private static readonly Dictionary<string, string[]> Modrinth = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            { "optimization", new[] { "optimization" } },
            { "adventure", new[] { "adventure" } },
            { "technology", new[] { "technology" } },
            { "magic", new[] { "magic" } },
            { "library", new[] { "library" } },
            { "utility", new[] { "utility", "management" } },
            { "worldgen", new[] { "worldgen" } },
            { "equipment", new[] { "equipment" } },
            { "storage", new[] { "storage" } },
            { "decoration", new[] { "decoration" } },
            { "mobs", new[] { "mobs" } },
            { "food", new[] { "food" } },
            { "transportation", new[] { "transportation" } },
            { "gameplay", new[] { "game-mechanics" } },
            { "map", new[] { "utility" } },
        };

        private static readonly Dictionary<string, int[]> CurseForge = new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase)
        {
            { "optimization", new[] { 6814 } },
            { "adventure", new[] { 422 } },
            { "technology", new[] { 412, 4843, 413, 417, 415, 416 } },
            { "magic", new[] { 419, 4485, 430 } },
            { "library", new[] { 421 } },
            { "utility", new[] { 5191, 423, 425, 435, 6821 } },
            { "worldgen", new[] { 406, 407, 409, 408, 410 } },
            { "equipment", new[] { 434 } },
            { "storage", new[] { 420 } },
            { "decoration", new[] { 424 } },
            { "mobs", new[] { 411 } },
            { "food", new[] { 436 } },
            { "transportation", new[] { 414, 415 } },
            { "gameplay", new[] { 422, 425 } },
            { "map", new[] { 423 } },
        };

        // Keep each dimension separate: OR within one dimension, AND across dimensions.
        internal static string[] Values(string raw)
        {
            return (raw ?? "").Split(',').Select(value => value.Trim()).Where(value => value.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }

        internal static string ModrinthFacets(string type, string mc, string loader, string category)
        {
            var groups = new List<string[]>();
            if (!string.IsNullOrEmpty(type)) groups.Add(new[] { "project_type:" + type });
            groups.Add(Values(mc).Select(v => "versions:" + v).ToArray());
            groups.Add(Values(loader).Select(v => "categories:" + v).ToArray());
            groups.Add(Values(category).SelectMany(ModrinthTags).Distinct().Select(v => "categories:" + v).ToArray());
            return Geode.Core.Json.Stringify(groups.Where(group => group.Length > 0).ToArray());
        }

        internal static bool IsKnown(string key)
        {
            return !string.IsNullOrWhiteSpace(key) && Modrinth.ContainsKey(key) && CurseForge.ContainsKey(key);
        }

        internal static string[] ModrinthTags(string key)
        {
            string[] tags;
            return !string.IsNullOrWhiteSpace(key) && Modrinth.TryGetValue(key, out tags) ? tags : new string[0];
        }

        internal static int[] CurseForgeIds(string key)
        {
            int[] ids;
            return !string.IsNullOrWhiteSpace(key) && CurseForge.TryGetValue(key, out ids) ? ids : new int[0];
        }
    }
}
