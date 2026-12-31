using System.Collections.Generic;

namespace Pel
{
    internal static class VersionBranding
    {
        internal const string Loader = "pelLoader";
        internal const string LoaderVersion = "pelLoaderVersion";
        internal const string Minecraft = "pelMinecraft";
        internal const string Modpack = "pelModpack";
        internal const string InstalledAt = "pelInstalledAt";

        private static string LegacyKey(string key) => "geode" + key.Substring(3);

        internal static object Read(object data, string key)
        {
            var fields = Json.Obj(data);
            if (fields == null) return null;
            return fields.TryGetValue(key, out var value) ? value : Json.Pick(fields, LegacyKey(key));
        }

        internal static bool Has(Dictionary<string, object> fields, string key)
            => fields.ContainsKey(key) || fields.ContainsKey(LegacyKey(key));

        // Upgrade the newly published metadata only, not existing installations.
        internal static void Normalize(Dictionary<string, object> fields)
        {
            foreach (string key in new[] { Loader, LoaderVersion, Minecraft, Modpack, InstalledAt })
            {
                string legacy = LegacyKey(key);
                if (!fields.TryGetValue(legacy, out var value)) continue;
                if (!fields.ContainsKey(key)) fields[key] = value;
                fields.Remove(legacy);
            }
        }
    }
}
