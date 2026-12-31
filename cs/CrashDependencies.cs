using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Geode.Core;
using Row = System.Collections.Generic.Dictionary<string, object>;

namespace Pel
{
    internal sealed class FeedbackDependencyContext
    {
        internal string Version, GameDir;
        internal Dictionary<string, string[]> Missing;
        internal ConfigurationTarget Target;
        internal List<Row> Files;
        internal string Token;
        internal bool Submitted, RecommendFabricApi;

        internal void CheckFabricApi(string loader, string workingDir)
        {
            // An API recommendation is not a dependency reported by the loader.
            if (Missing.ContainsKey("fabric-api") || !FabricModCompatibility.NeedsApi(loader, workingDir)) return;
            Missing = new Dictionary<string, string[]>(Missing, StringComparer.OrdinalIgnoreCase)
            {
                ["fabric-api"] = new[] { "*" }
            };
            RecommendFabricApi = true;
        }
    }

    internal static class CrashDependencies
    {
        private static string Slug(string id)
        {
            switch (id)
            {
                case "architectury": return "architectury-api";
                default: return id.Replace('_', '-');
            }
        }

        // Convert loader diagnostics to predicates understood by the existing Fabric version matcher.
        // Unknown constraints must not be treated as "any version".
        internal static bool Matches(string version, string requirement)
        {
            string range = (requirement ?? "").Trim();
            if (range == "" || range == "*" || range.Equals("any version", StringComparison.OrdinalIgnoreCase)) return true;
            if (string.IsNullOrWhiteSpace(version)) return false;
            if (range.StartsWith("[") || range.StartsWith("("))
            {
                if (!range.EndsWith("]") && !range.EndsWith(")")) return false;
                var parts = range.Substring(1, range.Length - 2).Split(',').Select(p => p.Trim()).ToArray();
                if (parts.Length == 1) return range.StartsWith("[") && range.EndsWith("]") && parts[0].Length > 0
                    && FabricModCompatibility.Matches(version, "=" + parts[0]);
                return parts.Length == 2
                    && (parts[0] == "" || FabricModCompatibility.Matches(version, (range.StartsWith("[") ? ">=" : ">") + parts[0]))
                    && (parts[1] == "" || FabricModCompatibility.Matches(version, (range.EndsWith("]") ? "<=" : "<") + parts[1]));
            }
            range = Regex.Replace(range, @"(?i)^version\s+", "");
            var bound = Regex.Match(range, @"(?i)^(\S+) or (later|newer|higher|above|earlier|older|lower|below)$");
            if (bound.Success)
                range = (Regex.IsMatch(bound.Groups[2].Value, @"(?i)later|newer|higher|above") ? ">=" : "<=") + bound.Groups[1].Value;
            return FabricModCompatibility.Matches(version, range);
        }

        internal static bool MatchesLabel(string label, string mc, string[] ranges)
        {
            // e.g. mc1.21.1-0.6.13-fabric, fabric-api-0.92.2+1.20.1.
            string text = Regex.Replace(label ?? "", @"(?i)(?<!\d)(?:mc)?" + Regex.Escape(mc) + @"(?![\d.])", " ");
            var versions = Regex.Matches(text, @"(?i)(?<![\d.])\d+(?:\.\d+)+(?:-(?:alpha|beta|rc|pre)[.0-9]*)?");
            string version = versions.Count == 1 ? versions[0].Value : null;
            return ranges.All(range => Matches(version, range));
        }

        private static string ResolveProject(string id, ModCart.Catalog catalog, ConfigurationTarget target,
            Func<string, Row, bool> accept, CancellationToken ct)
        {
            for (int provider = 0; provider < 2; provider++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    string slug = Slug(id), key;
                    if (provider == 0) key = catalog.ModIdBySlug(slug);
                    else
                    {
                        var hit = CurseForgeSearch.Search(slug, "mod", target.McVersion, target.Loader, 5, 0, "relevance",
                            exactSlugOverride: slug, cancellationToken: ct).Hits.FirstOrDefault(h => h.Slug == slug);
                        key = hit == null ? null : "cf-" + hit.Id;
                    }
                    if (key != null && catalog.Versions(key).Any(v => accept(id, v))) return key;
                }
                catch (Exception ex)
                {
                    ct.ThrowIfCancellationRequested();
                    Log.Warn("[crash-dependency] " + id + (provider == 0 ? " Modrinth " : " CurseForge ") + ex.GetType().Name);
                }
            }
            return null;
        }

        internal static object Find(FeedbackDependencyContext context)
        {
            if (!Monitor.TryEnter(context)) throw new InvalidOperationException("正在处理前置，请稍候。");
            try
            {
                if (context.Submitted) throw new InvalidOperationException("已加入任务，请在任务页查看。");
                context.Token = null;
                var target = ConfigurationTargets.ReadAll().FirstOrDefault(t => t.Id == context.Version
                    && ConfigurationTargets.SameDirectory(t.StorageRoot, context.GameDir));
                if (target == null || string.IsNullOrEmpty(target.Loader) || target.Loader == "vanilla")
                    throw new InvalidOperationException("找不到对应的模组实例。");
                if (context.RecommendFabricApi && target.Loader != "fabric")
                    throw new InvalidOperationException("实例加载器已变更，请重新启动游戏后再检查。");
                if (ConfigurationTargets.IsRunning(target)) throw new InvalidOperationException("请先退出游戏。");
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
                var ct = timeout.Token;
                var catalog = new ModCart.Catalog(ct, null, target.McVersion, target.Loader);
                var roots = new Dictionary<string, string>();
                var unmatched = new List<string>();
                bool Accept(string id, Row file) => ModCart.CanAutoInstall(file, target.McVersion, target.Loader)
                    && (id == null || MatchesLabel(Json.Str(file["version_number"]), target.McVersion, context.Missing[id]));
                foreach (string id in context.Missing.Keys)
                {
                    string key = ResolveProject(id, catalog, target, Accept, ct);
                    if (key == null || roots.ContainsKey(key)) unmatched.Add(id);
                    else roots.Add(key, id);
                }
                var files = new List<Row>();
                if (roots.Count > 0)
                {
                    // Solve the whole set, including pinned transitive dependencies and declared conflicts.
                    // Do not force Fabric API on an unrelated installation.
                    var solver = new ModCart.Solver(catalog.Versions, catalog.Version, catalog.Title, ct)
                    {
                        RequireFabricApi = roots.ContainsValue("fabric-api"),
                        AcceptFile = (key, file) => Accept(roots.TryGetValue(key, out string id) ? id : null, file)
                    };
                    var pins = new Dictionary<string, string>();
                    var selected = solver.Solve(target.McVersion, target.Loader, roots.Keys.ToArray(), pins);
                    if (!solver.RequireFabricApi && solver.SkippedFabricApi)
                    {
                        solver.RequireFabricApi = true;
                        selected = solver.Solve(target.McVersion, target.Loader, roots.Keys.ToArray(), pins);
                    }
                    if (selected == null || roots.Keys.Any(key => !selected.ContainsKey(key)))
                        throw new InvalidOperationException(solver.Issues.FirstOrDefault() ?? "未找到可同时安装的前置版本。");
                    files = ModCart.PrepareRows(catalog, selected, roots.Keys, target.McVersion, target.Loader, target,
                        new Dictionary<string, string>(), ct);
                    foreach (var row in files)
                    {
                        string key = (Json.Str(row["source"]) == "CurseForge" ? "cf-" : "") + Json.Str(row["projectId"]);
                        if (roots.TryGetValue(key, out var id)) row["missingId"] = id;
                    }
                }
                context.Target = target;
                context.Files = files;
                if (files.Any(f => Json.Str(f["existingStatus"]) == "add")) context.Token = Guid.NewGuid().ToString("N");
                return new {
                    token = context.Token, target = target.Name, mc = target.McVersion, loader = target.Loader, unmatched,
                    files = files.Select(f => new {
                        title = f["title"], version = f["version"], source = f["source"], versionId = f["versionId"],
                        installed = Json.Str(f["existingStatus"]) == "installed", manualUrl = Json.Pick(f, "manualUrl"),
                        fileName = Json.Pick(f, "file", "filename")
                    }).ToArray()
                };
            }
            catch (OperationCanceledException) { throw new TimeoutException("匹配超时，请检查网络后重试。"); }
            finally { Monitor.Exit(context); }
        }

        internal static object Install(FeedbackDependencyContext context, Row body)
        {
            if (!Monitor.TryEnter(context)) throw new InvalidOperationException("正在处理前置，请稍候。");
            try
            {
                if (context.Submitted || context.Token == null || Json.Str(Json.Pick(body, "token")) != context.Token)
                    throw new InvalidOperationException("安装清单已提交或失效，请重新匹配。");
                var requirements = context.Missing;
                void Verify(Row row, string path)
                {
                    string expected = Json.Str(Json.Pick(row, "missingId"));
                    if (string.IsNullOrEmpty(expected)) return;
                    string actual = GameContent.ModIdentity(path, out string version);
                    if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase)
                        || !requirements[expected].All(range => Matches(version, range)))
                        throw new IOException("下载文件的模组 ID 或版本与日志要求不符，未安装：" + expected);
                }
                var result = ModCart.QueueMissingMods(context.Target, context.Files, Json.Obj(Json.Pick(body, "manualFiles")), Verify);
                context.Submitted = true;
                context.Files = null;
                context.Token = null;
                return result;
            }
            finally { Monitor.Exit(context); }
        }
    }
}
