using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Geode.Core
{
    // Local history keyed by verified content, never by URL or instance path.
    internal static class ModpackDownloadPriority
    {
        private const long LargeFile = 2 * 1024 * 1024;
        private const double DefaultBytesPerSecond = 2 * 1024 * 1024;
        private static readonly object Gate = new object();
        private static string HistoryPath => Path.Combine(Paths.CacheDir, "modpack-transfer-history.json");

        internal static bool CanLearn(string sha1, long size) =>
            size >= LargeFile && sha1 != null && sha1.Length == 40 && sha1.All(Uri.IsHexDigit);

        internal static double EstimateSeconds(long size, string sha1, Dictionary<string, object> history)
        {
            double baseline = Math.Max(0, size) / DefaultBytesPerSecond;
            long previous = CanLearn(sha1, size) ? Json.Long(history, sha1.ToLowerInvariant(), 0) : 0;
            return Math.Max(baseline, Math.Min(3600, previous));
        }

        internal static Dictionary<string, object> Load()
        {
            lock (Gate)
            {
                try
                {
                    var file = new FileInfo(HistoryPath);
                    if (file.Exists && file.Length <= 128 * 1024)
                        return Json.AsObject(Json.Parse(File.ReadAllText(file.FullName))) ?? new Dictionary<string, object>();
                }
                catch { }
                return new Dictionary<string, object>();
            }
        }

        internal static void Save(IDictionary<string, long> samples)
        {
            if (samples.Count == 0) return;
            lock (Gate)
            {
                try
                {
                    var history = Load();
                    var merged = samples.Select(p => new KeyValuePair<string, object>(p.Key, p.Value))
                        .Concat(history.Where(p => !samples.ContainsKey(p.Key))).Take(512)
                        .ToDictionary(p => p.Key, p => p.Value);
                    U.WriteAllText(HistoryPath, Json.Stringify(merged, false));
                }
                catch { /* Scheduling history is optional. */ }
            }
        }
    }
}
