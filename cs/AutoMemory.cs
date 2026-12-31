using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Pel
{
    internal sealed class AutoMemoryDecision
    {
        public long TotalMb, FreeMb;
        public int EnabledModCount, MinimumMb, RecommendedMb, HighLoadMb, SafeHeapMb, AllocatedMb, PackRecommendedMb;
        public bool CanLaunch;
        public string Loader = "vanilla", Reason = "";

        public Dictionary<string, object> ToJson()
        {
            return new Dictionary<string, object>
            {
                { "totalMb", TotalMb }, { "freeMb", FreeMb }, { "enabledModCount", EnabledModCount },
                { "loader", Loader }, { "minimumMb", MinimumMb }, { "recommendedMb", RecommendedMb },
                { "highLoadMb", HighLoadMb }, { "safeHeapMb", SafeHeapMb }, { "allocatedMb", AllocatedMb },
                { "packRecommendedMb", PackRecommendedMb }, { "canLaunch", CanLaunch }, { "reason", Reason },
            };
        }
    }

    /// <summary>Instance-aware heap recommendation. All inputs are MB and the pure calculation is testable.</summary>
    internal static class AutoMemory
    {
        private const int MaxHeapMb = 32768;

        internal static AutoMemoryDecision Calculate(long totalMb, long freeMb, string minecraft,
            string loader, bool optifine, int enabledMods, int packRecommendedMb)
        {
            totalMb = Math.Max(0, totalMb);
            freeMb = Math.Max(0, Math.Min(totalMb, freeMb));
            enabledMods = Math.Max(0, enabledMods);
            string kind = NormalizeLoader(loader, optifine);

            int baseMb = BaseRequirement(minecraft);
            int loaderMb = kind == "forge" || kind == "neoforge" ? 512
                : kind == "fabric" || kind == "quilt" ? 256 : kind == "optifine" ? 256 : 0;
            int modMinimum = Math.Min(3072, ((enabledMods + 79) / 80) * 256);
            int minimum = Round256(baseMb + loaderMb + modMinimum);
            int modRecommended = enabledMods <= 10 ? 0 : enabledMods <= 50 ? 256
                : enabledMods <= 100 ? 768 : enabledMods <= 200 ? 1536
                : 1536 + ((enabledMods - 200 + 99) / 100) * 512;
            int recommended = Round256(Math.Max(2048, baseMb + loaderMb + modRecommended));
            if (packRecommendedMb > 0) recommended = Math.Max(recommended, Round256(packRecommendedMb));
            recommended = Math.Min(MaxHeapMb, recommended);
            int high = Math.Min(MaxHeapMb, recommended + Math.Max(1024, Round256(recommended / 3)));

            // Preserve headroom for Windows/other processes and native JVM/LWJGL allocations.
            long osReserve = Math.Min(4096, Math.Max(1536, totalMb * 18 / 100));
            long backgroundReserve = Math.Min(2048, Math.Max(768, totalMb * 8 / 100));
            int nativeReserve = Math.Max(512, Round256(recommended * 15 / 100));
            int safe = (int)Math.Max(0, Math.Min(totalMb - osReserve - nativeReserve,
                freeMb - backgroundReserve - nativeReserve));
            safe = Math.Min(MaxHeapMb, safe / 256 * 256);

            var result = new AutoMemoryDecision
            {
                TotalMb = totalMb, FreeMb = freeMb, EnabledModCount = enabledMods, Loader = kind,
                MinimumMb = minimum, RecommendedMb = recommended, HighLoadMb = high,
                SafeHeapMb = safe, PackRecommendedMb = Math.Max(0, packRecommendedMb),
                CanLaunch = safe >= minimum,
            };
            result.AllocatedMb = result.CanLaunch ? Math.Min(recommended, safe) : 0;
            result.Reason = result.CanLaunch ? "" :
                "当前可安全分配约 " + safe + " MB，低于此实例最低建议 " + minimum
                + " MB（已启用模组 " + enabledMods + " 个）。请先关闭占用内存的程序或调整内存设置后重试。";
            return result;
        }

        internal static AutoMemoryDecision ForInstance(Settings settings, InstanceRecord instance, string versionId = null)
        {
            Mem.Refresh();
            string id = string.IsNullOrWhiteSpace(versionId) ? instance?.Id : versionId;
            string mc = instance?.Mc;
            string loader = instance?.Loader;
            bool optifine = instance?.Optifine ?? false;
            if (string.IsNullOrWhiteSpace(mc))
            {
                var version = Regex.Match(id ?? "", @"^\d+\.\d+(?:\.\d+)?");
                if (version.Success) mc = version.Value;
            }
            if (instance == null || string.IsNullOrWhiteSpace(loader) || string.Equals(loader, "vanilla", StringComparison.OrdinalIgnoreCase))
            {
                string inferred = (id ?? "").ToLowerInvariant();
                loader = inferred.Contains("neoforge") ? "neoforge" : inferred.Contains("quilt") ? "quilt"
                    : inferred.Contains("fabric") ? "fabric" : inferred.Contains("forge") ? "forge"
                    : inferred.Contains("optifine") ? "optifine" : (loader ?? "vanilla");
                if (inferred.Contains("optifine")) optifine = true;
            }
            int count = 0;
            int packMemory = 0;
            if (!string.IsNullOrWhiteSpace(id))
            {
                try
                {
                    string root = Store.VersionDir(settings ?? Store.LoadSettings(), id);
                    count = CountEnabledMods(Path.Combine(root, "mods"));
                    packMemory = ReadPackRecommendation(root, id);
                }
                catch (Exception ex) { Geode.Core.Log.Warn("自动内存读取实例信息失败：" + ex.Message); }
            }
            return Calculate(Mem.TotalMb, Mem.FreeMb, mc, loader, optifine, count, packMemory);
        }

        internal static int CountEnabledMods(string modsDirectory)
        {
            try
            {
                if (!Directory.Exists(modsDirectory)) return 0;
                return Directory.EnumerateFiles(modsDirectory, "*", SearchOption.TopDirectoryOnly)
                    .Count(path =>
                    {
                        string name = Path.GetFileName(path);
                        return name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)
                            && !name.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase)
                            && !name.EndsWith(".jar.pel", StringComparison.OrdinalIgnoreCase);
                    });
            }
            catch { return 0; }
        }

        private static int ReadPackRecommendation(string root, string id)
        {
            foreach (string file in new[]
            {
                Path.Combine(root, "modpack.json"), Path.Combine(root, "manifest.json"),
                Path.Combine(root, "modrinth.index.json"), Path.Combine(root, id + ".json"),
            })
            {
                try
                {
                    var info = new FileInfo(file);
                    if (!info.Exists || info.Length <= 0 || info.Length > 2 * 1024 * 1024) continue;
                    string text = File.ReadAllText(file);
                    var match = Regex.Match(text,
                        @"""(?:recommendedMemoryMb|recommendedRamMb|memoryMb|recommendedMemory|recommendedRam|memory|ram)""\s*:\s*(?:""([^""]+)""|([0-9]+))",
                        RegexOptions.IgnoreCase);
                    if (!match.Success) continue;
                    string value = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
                    if (int.TryParse(value, out int mb) && mb >= 512 && mb <= MaxHeapMb) return mb;
                    var units = Regex.Match(value, @"^\s*([0-9]+(?:\.[0-9]+)?)\s*(gb|g|mb|m)?\s*$", RegexOptions.IgnoreCase);
                    if (units.Success && double.TryParse(units.Groups[1].Value, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out double amount))
                    {
                        bool gb = units.Groups[2].Value.StartsWith("g", StringComparison.OrdinalIgnoreCase);
                        int parsed = (int)Math.Round(amount * (gb ? 1024 : 1));
                        if (parsed >= 512 && parsed <= MaxHeapMb) return parsed;
                    }
                }
                catch { }
            }
            return 0;
        }

        private static int BaseRequirement(string mc)
        {
            var m = Regex.Match(mc ?? "", @"^(\d+)\.(\d+)");
            if (!m.Success || !int.TryParse(m.Groups[1].Value, out int major) || !int.TryParse(m.Groups[2].Value, out int minor))
                return 2048;
            if (major > 1 || minor >= 18) return 2048;
            if (minor >= 12) return 1536;
            return 1024;
        }

        private static string NormalizeLoader(string loader, bool optifine)
        {
            string name = (loader ?? "vanilla").Trim().ToLowerInvariant();
            if (name.Contains("neoforge")) return "neoforge";
            if (name.Contains("quilt")) return "quilt";
            if (name.Contains("forge")) return "forge";
            if (name.Contains("fabric") && optifine) return "optifine";
            if (name.Contains("fabric")) return "fabric";
            if (optifine || name.Contains("optifine")) return "optifine";
            return "vanilla";
        }

        private static int Round256(int mb) => Math.Max(256, (mb + 255) / 256 * 256);
    }
}
