using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace Geode.Core
{
    // Check the versions declared inside Fabric JARs, not storefront labels or filenames.
    // Only check pairs we can identify; runtime components and nested/missing mods remain Loader's job.
    internal static class FabricModCompatibility
    {
        internal sealed class Metadata
        {
            internal string Id, Version;
            internal HashSet<string> Provides;
            internal Dictionary<string, object> Depends, Breaks;
        }

        internal static Metadata Read(string jar)
        {
            try
            {
                using (var zip = ZipFile.OpenRead(jar))
                {
                    var entry = zip.GetEntry("fabric.mod.json");
                    if (entry == null || entry.Length <= 0 || entry.Length > 512 * 1024) return null;
                    using (var reader = new StreamReader(entry.Open()))
                    {
                        var buffer = new char[(int)entry.Length + 1];
                        int count = reader.ReadBlock(buffer, 0, buffer.Length);
                        if (count == buffer.Length) return null;
                        var data = Json.AsObject(Json.Parse(new string(buffer, 0, count)));
                        string id = Json.Str(data, "id"), version = Json.Str(data, "version");
                        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(version)) return null;
                        return new Metadata
                        {
                            Id = id, Version = version,
                            Provides = new HashSet<string>(Json.Arr(data, "provides").OfType<string>(), StringComparer.Ordinal),
                            Depends = Json.Obj(data, "depends"), Breaks = Json.Obj(data, "breaks")
                        };
                    }
                }
            }
            catch (Exception ex) when (ex is InvalidDataException || ex is IOException || ex is JsonException
                || ex is UnauthorizedAccessException) { return null; }
        }

        // Check enabled top-level JARs only. Filenames affect scan order, not identity.
        internal static IEnumerable<string> InstalledApis(string mods)
        {
            if (!Directory.Exists(mods)) yield break;
            foreach (var path in Directory.EnumerateFiles(mods, "*.jar")
                .Where(p => !Path.GetFileName(p).StartsWith(".", StringComparison.Ordinal)
                    && string.Equals(Path.GetExtension(p), ".jar", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(p => Path.GetFileName(p).StartsWith("fabric-api", StringComparison.OrdinalIgnoreCase)))
            {
                if ((File.GetAttributes(path) & FileAttributes.Hidden) == 0
                    && string.Equals(Read(path)?.Id, "fabric-api", StringComparison.OrdinalIgnoreCase))
                    yield return path;
            }
        }

        internal static bool NeedsApi(string loader, string gameRoot)
        {
            if (!string.Equals(loader, "fabric", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(gameRoot)) return false;
            try { return !InstalledApis(Path.Combine(gameRoot, "mods")).Any(); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Log.Warn("无法检查 Fabric API：" + ex.GetType().Name);
                return false;
            }
        }

        // Acquires a verified artifact into a scratch file. FileTransfer can reuse it later
        // through the existing shared object cache; never runs classes from the JAR.
        internal sealed class Probe
        {
            private readonly Dictionary<string, Metadata> byHash = new Dictionary<string, Metadata>(StringComparer.OrdinalIgnoreCase);
            private int failedDownloads, attempts;
            internal Metadata Get(string url, string hash, long size, CancellationToken ct)
            {
                if (string.IsNullOrEmpty(url) || hash == null || hash.Length != 40
                    || !hash.All(Uri.IsHexDigit) || size <= 0 || size > 64L * 1024 * 1024) return null;
                Metadata cached;
                if (byHash.TryGetValue(hash, out cached)) return cached;
                if (++attempts > 48 || failedDownloads >= 3) return null;
                string path = Path.Combine(Pel.Store.StagingDir, "fabric-probe", Guid.NewGuid().ToString("N") + ".jar");
                try
                {
                    using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        timeout.CancelAfter(TimeSpan.FromSeconds(8));
                        FileTransfer.DownloadAsync(new[] { url }, path, hash, size, null, timeout.Token).GetAwaiter().GetResult();
                    }
                    cached = Read(path);
                }
                catch (Exception ex) when (ex is IOException || ex is TimeoutException
                    || ex is OperationCanceledException || ex is UnauthorizedAccessException
                    || ex is System.Net.Http.HttpRequestException)
                {
                    ct.ThrowIfCancellationRequested();
                    failedDownloads++;
                    cached = null; // Deferred/manual files are checked after staging instead.
                }
                finally { U.TryDelete(path); }
                byHash[hash] = cached;
                return cached;
            }
        }

        internal static IEnumerable<Metadata> Runtime(string minecraft, string loader)
        {
            foreach (var component in new[] { Tuple.Create("minecraft", minecraft), Tuple.Create("fabricloader", loader) })
                if (!string.IsNullOrWhiteSpace(component.Item2))
                    yield return new Metadata { Id = component.Item1, Version = component.Item2,
                        Provides = new HashSet<string>(StringComparer.Ordinal), Depends = new Dictionary<string, object>(),
                        Breaks = new Dictionary<string, object>() };
        }

        internal static string Conflict(IEnumerable<Metadata> planned, IEnumerable<Metadata> existing = null)
        {
            var incoming = planned.Where(m => m != null).ToList();
            var unchanged = (existing ?? Enumerable.Empty<Metadata>()).Where(m => m != null).ToList();
            var all = incoming.Concat(unchanged).ToList();
            var incomingSet = new HashSet<Metadata>(incoming);
            var ids = all.GroupBy(m => m.Id).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
            var aliases = all.SelectMany(m => m.Provides.Select(id => new { id, Mod = m }))
                .GroupBy(p => p.id).ToDictionary(g => g.Key, g => g.Select(p => p.Mod).ToList(), StringComparer.Ordinal);
            foreach (var mod in all)
            {
                bool changed = incomingSet.Contains(mod);
                if (changed && ids[mod.Id].Count > 1)
                    return "检测到两个启用的「" + mod.Id + "」版本（"
                        + string.Join(" / ", ids[mod.Id].Select(m => m.Version))
                        + "）。请在模组管理中先停用旧版本，再安装所选文件；未覆盖现有模组。";
                foreach (var rules in new[] { mod.Depends, mod.Breaks })
                foreach (var rule in rules)
                {
                    List<Metadata> targets;
                    if (!ids.TryGetValue(rule.Key, out targets) && !aliases.TryGetValue(rule.Key, out targets)) continue;
                    if (!changed && !targets.Any(incomingSet.Contains)) continue;
                    var versions = rule.Value is string single ? new[] { single }
                        : (rule.Value as List<object> ?? new List<object>()).OfType<string>().ToArray();
                    if (versions.Length == 0) continue;
                    bool breaks = ReferenceEquals(rules, mod.Breaks);
                    bool matching = targets.Any(t => versions.Any(v => Matches(t.Version, v)));
                    if (matching == breaks)
                        return "「" + mod.Id + " " + mod.Version + "」"
                            + (breaks ? "与「" : "需要「") + rule.Key + " "
                            + string.Join(" 或 ", versions) + (breaks ? "」冲突" : "」")
                            + "，当前方案为 " + string.Join(" / ", targets.Select(t => t.Version)) + "。";
                }
            }
            return null;
        }

        private static readonly Regex Semantic = new Regex(
            @"^([0-9]+(?:\.[0-9]+)*)(?:-([A-Za-z0-9.-]*))?(?:\+[^\s]+)?$", RegexOptions.CultureInvariant);
        private static readonly Regex Wildcard = new Regex(
            @"^([0-9]+(?:\.[0-9]+)*)(?:\.[xX*])+$", RegexOptions.CultureInvariant);

        internal static bool Matches(string version, string range)
        {
            foreach (string term in range.Split((char[])null, StringSplitOptions.RemoveEmptyEntries))
            {
                if (term == "*") continue;
                string op = new[] { ">=", "<=", ">", "<", "=", "~", "^" }
                    .FirstOrDefault(o => term.StartsWith(o, StringComparison.Ordinal)) ?? "";
                string bound = term.Substring(op.Length);
                if (bound.Length == 0) return false;
                var actual = Semantic.Match(version);
                var wildcard = Wildcard.Match(bound);
                if (wildcard.Success && (op == "" || op == "="))
                {
                    if (!actual.Success || !SameComponents(actual.Groups[1].Value.Split('.'), wildcard.Groups[1].Value.Split('.'),
                        wildcard.Groups[1].Value.Split('.').Length)) return false;
                    continue;
                }
                var expected = Semantic.Match(bound);
                if (!actual.Success || !expected.Success)
                {
                    if (op == ">" || op == "<" || !string.Equals(version, bound, StringComparison.Ordinal)) return false;
                    continue;
                }
                var a = actual.Groups[1].Value.Split('.');
                var b = expected.Groups[1].Value.Split('.');
                int cmp = 0;
                for (int i = 0; i < Math.Max(a.Length, b.Length) && cmp == 0; i++)
                    cmp = CompareNumber(Component(a, i), Component(b, i));
                if (cmp == 0) cmp = ComparePrerelease(actual.Groups[2], expected.Groups[2]);
                bool ok;
                switch (op)
                {
                    case ">=": ok = cmp >= 0; break;
                    case "<=": ok = cmp <= 0; break;
                    case ">": ok = cmp > 0; break;
                    case "<": ok = cmp < 0; break;
                    case "~": ok = cmp >= 0 && SameComponents(a, b, 2); break;
                    case "^": ok = cmp >= 0 && SameComponents(a, b, 1); break;
                    default: ok = cmp == 0; break;
                }
                if (!ok) return false;
            }
            return true;
        }

        private static string Component(string[] values, int i) => i < values.Length ? values[i] : "0";
        private static bool SameComponents(string[] a, string[] b, int count)
        {
            for (int i = 0; i < count; i++) if (CompareNumber(Component(a, i), Component(b, i)) != 0) return false;
            return true;
        }
        private static int CompareNumber(string a, string b)
        {
            a = a.TrimStart('0'); b = b.TrimStart('0');
            return a.Length != b.Length ? a.Length.CompareTo(b.Length) : string.CompareOrdinal(a, b);
        }
        private static int ComparePrerelease(Group a, Group b)
        {
            if (a.Success != b.Success) return a.Success ? -1 : 1;
            if (!a.Success || a.Value == b.Value) return 0;
            if (a.Length == 0 || b.Length == 0) return a.Length.CompareTo(b.Length);
            var left = a.Value.Split('.'); var right = b.Value.Split('.');
            for (int i = 0; i < Math.Min(left.Length, right.Length); i++)
            {
                bool ln = left[i].All(c => c >= '0' && c <= '9'), rn = right[i].All(c => c >= '0' && c <= '9');
                int cmp = ln && rn ? CompareNumber(left[i], right[i]) : ln != rn
                    ? (ln ? -1 : 1) : string.CompareOrdinal(left[i], right[i]);
                if (cmp != 0) return cmp;
            }
            return left.Length.CompareTo(right.Length);
        }
    }
}
