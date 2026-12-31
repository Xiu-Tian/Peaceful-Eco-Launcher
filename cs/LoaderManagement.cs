using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Pel
{
    internal static class LoaderManagement
    {
        private static readonly string[] Kinds = { "vanilla", "fabric", "quilt", "forge", "neoforge" };
        private static readonly object JournalGate = new object();
        private const string JournalName = "transaction.json";
        private static string Root => Path.Combine(Store.McDir, ".pel-loader-transactions");
        private static bool NameOk(string s) => !string.IsNullOrWhiteSpace(s) && s != "." && s != ".."
            && s == Path.GetFileName(s) && s.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !s.EndsWith(".") && !s.EndsWith(" ");
        private static void Normal(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("不跟随重解析路径：" + path);
        }
        private static string InstanceDir(string id)
        {
            if (!NameOk(id)) throw new InvalidOperationException("实例 ID 无效");
            string dir = VersionLifecycle.CheckedDirectory(Store.LoadSettings(), id);
            Normal(dir);
            return dir;
        }
        private static void WriteAtomic(string path, string text)
        {
            string temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(temp, text, new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        private static void ReplaceFile(string source, string destination)
        {
            string temp = destination + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                File.Copy(source, temp, false);
                if (File.Exists(destination)) File.Replace(temp, destination, null);
                else File.Move(temp, destination);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        private static InstanceRecord Get(string id)
        {
            string dir = InstanceDir(id);
            var identity = new LocalVersionIdentity.Reader(Store.LoadSettings()).Read(id);
            if (!LocalVersionIdentity.IsGameVersion(identity.Mc) || string.IsNullOrEmpty(identity.Loader))
                throw new InvalidOperationException("无法从本地启动配置确认 Minecraft 和加载器");
            var rec = Instances.Find(id) ?? new InstanceRecord { Id = id, Name = id, GameDir = Store.McDir,
                Mc = identity.Mc, Loader = identity.Loader, LoaderVersion = identity.LoaderVersion };
            if (!string.Equals(rec.Mc, identity.Mc, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(rec.Loader, identity.Loader, StringComparison.OrdinalIgnoreCase)
                || (rec.Loader != "vanilla" && !string.IsNullOrEmpty(identity.LoaderVersion)
                    && !string.Equals(rec.LoaderVersion, identity.LoaderVersion, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("实例记录与实际启动配置不一致，请先修复实例");
            if (rec.Loader != "vanilla" && string.IsNullOrEmpty(rec.LoaderVersion))
                throw new InvalidOperationException("无法确认当前加载器版本");
            if (rec.Optifabric || ((rec.Optifine || rec.LiteLoader) && rec.Loader != "forge") ||
                !Kinds.Contains(rec.Loader, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException("此实例含附加或暂不支持的加载器，请先移除附加组件");
            return rec;
        }
        private static List<LoaderModAudit.Mod> Audit(InstanceRecord rec, string kind, string version)
        {
            string dir = Path.Combine(InstanceDir(rec.Id), "mods");
            if (Directory.Exists(dir))
            {
                Normal(dir);
                foreach (string file in Directory.EnumerateFiles(dir, "*.jar")) Normal(file);
            }
            return LoaderModAudit.Inspect(dir, rec.Mc, kind, version);
        }
        private static void CheckKind(string kind, string version)
        {
            if (!Kinds.Contains(kind) || (kind != "vanilla" && (string.IsNullOrWhiteSpace(version)
                || version.Length > 100 || version.Any(c => !(char.IsLetterOrDigit(c) || ".-_+".Contains(c))))))
                throw new InvalidOperationException("加载器或版本无效");
        }
        internal static object ForgeAddons(string mc, string forge)
        {
            CheckKind("forge", forge);
            if (!LocalVersionIdentity.IsGameVersion(mc)) throw new InvalidOperationException("游戏版本无效");
            var job = new Geode.Core.ActionJob("查询 Forge 附加组件", j => { }, false);
            List<Geode.Core.OptifineBuild> builds;
            string error = "";
            try { builds = Geode.Core.OptifineInstaller.FetchBuilds(mc, job, out error); }
            catch (Exception ex) { builds = new List<Geode.Core.OptifineBuild>(); error = ex.Message; }
            var matching = builds.Where(b => MatchesForge(b.ForgeVersion, forge))
                .OrderBy(b => b.Preview).ToList();
            var lite = LiteLoaderSupport.Latest(mc);
            return new { optifine = matching.FirstOrDefault()?.CleanDisplay ?? "", liteloader = lite.Found ? lite.Version : "",
                optifineError = error ?? "" };
        }
        private static bool MatchesForge(string marker, string forge)
        {
            var m = System.Text.RegularExpressions.Regex.Match(marker ?? "", @"^\s*(?:Forge\s*)?#?\s*(\d+(?:\.\d+)*)\s*$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!m.Success) return false;
            string tag = m.Groups[1].Value;
            return tag.Contains(".") ? forge == tag : forge.EndsWith("." + tag, StringComparison.Ordinal);
        }
        internal static async Task<List<Dictionary<string, object>>> Versions(string mc, string kind)
        {
            if (!LocalVersionIdentity.IsGameVersion(mc) || !Kinds.Contains(kind)) throw new InvalidOperationException("版本无效");
            if (kind == "vanilla") return new List<Dictionary<string, object>>();
            if (kind == "forge" || kind == "neoforge")
                return await ForgeMeta.VersionsAsync(mc, kind).ConfigureAwait(false);
            return await Task.Run(() =>
            {
                var job = new Geode.Core.ActionJob("查询加载器版本", j => { }, false);
                return Geode.Core.Loaders.FetchVersions(kind, mc, job)
                    .Select(v => new Dictionary<string, object> { ["version"] = v.Version, ["stable"] = v.Stable }).ToList();
            }).ConfigureAwait(false);
        }
        private static string Fingerprint(string id, string kind, string version, List<LoaderModAudit.Mod> mods)
        {
            // Bind confirmation to the actual file contents, not just their names.
            string dir = Path.Combine(InstanceDir(id), "mods");
            string json = Path.Combine(InstanceDir(id), id + ".json"); Normal(json);
            string value = id + "|" + Geode.Core.U.FileSha1(json) + "|" + kind + "|" + version + "|" + string.Join("|", mods.OrderBy(m => m.File, StringComparer.OrdinalIgnoreCase)
                .Select(m => m.File + ":" + Geode.Core.U.FileSha1(Path.Combine(dir, m.File)) + ":" + m.Status));
            using (var sha = System.Security.Cryptography.SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-", "");
        }
        internal static object Preview(string id, string kind, string version)
        {
            CheckKind(kind, version);
            var rec = Get(id);
            if (rec.Loader == kind && (kind == "vanilla" || rec.LoaderVersion == version))
                throw new InvalidOperationException("当前已是此版本");
            if (Launcher.IsRunning(id, Store.McDir)) throw new InvalidOperationException("游戏正在运行");
            var mods = Audit(rec, kind, version);
            return new { id, mc = rec.Mc, current = rec.Loader, currentVersion = rec.LoaderVersion,
                suggestedName = DisplayName(rec, kind, version),
                target = kind, targetVersion = version, fingerprint = Fingerprint(id, kind, version, mods),
                mods = mods.Select(m => m.ToJson()).ToArray(), customJava = !string.IsNullOrWhiteSpace(rec.JavaPath),
                isolated = Isolated(id) };
        }
        private static string DisplayName(InstanceRecord rec, string kind, string version, string addon = "")
        {
            string label = kind == "vanilla" ? "" : " - " + char.ToUpperInvariant(kind[0]) + kind.Substring(1) + " " + version;
            string suffix = addon == "optifine" ? " + OptiFine" : addon == "liteloader" ? " + LiteLoader" : "";
            string basis = rec.Mc + label + suffix;
            // Names are display metadata, but keep them unique and within the
            // same limit as the manual rename UI, including collision suffixes.
            if (basis.Length > 90) basis = basis.Substring(0, 90).TrimEnd();
            var used = new HashSet<string>(Instances.Load().Where(r => !string.Equals(r.Id, rec.Id, StringComparison.OrdinalIgnoreCase))
                .SelectMany(r => new[] { r.Name, r.Id }), StringComparer.OrdinalIgnoreCase);
            foreach (string dir in Store.VersionDirectories(Store.LoadSettings()))
            {
                string existing = Path.GetFileName(dir);
                if (!string.Equals(existing, rec.Id, StringComparison.OrdinalIgnoreCase)) used.Add(existing);
            }
            string name = basis;
            for (int n = 2; used.Contains(name); n++) name = basis + " (" + n + ")";
            return name;
        }
        private static Dictionary<string, object> RecordState(InstanceRecord r) => new Dictionary<string, object>
        {
            ["name"] = r.Name, ["loader"] = r.Loader, ["loaderVersion"] = r.LoaderVersion, ["optifine"] = r.Optifine,
            ["optifineVersion"] = r.OptifineVersion, ["optifabric"] = r.Optifabric,
            ["optifabricVersion"] = r.OptifabricVersion, ["liteloader"] = r.LiteLoader,
            ["liteloaderVersion"] = r.LiteLoaderVersion
        };
        private static void SetRecord(string id, Dictionary<string, object> state)
        {
            var rec = Instances.Find(id) ?? throw new IOException("实例记录不存在：" + id);
            if (state.ContainsKey("name")) rec.Name = Json.Str(Json.Pick(state, "name"));
            rec.Loader = Json.Str(Json.Pick(state, "loader"));
            rec.LoaderVersion = Json.Str(Json.Pick(state, "loaderVersion"));
            rec.Optifine = Json.Bool(Json.Pick(state, "optifine"));
            rec.OptifineVersion = Json.Str(Json.Pick(state, "optifineVersion"));
            rec.Optifabric = Json.Bool(Json.Pick(state, "optifabric"));
            rec.OptifabricVersion = Json.Str(Json.Pick(state, "optifabricVersion"));
            rec.LiteLoader = Json.Bool(Json.Pick(state, "liteloader"));
            rec.LiteLoaderVersion = Json.Str(Json.Pick(state, "liteloaderVersion"));
            Instances.Add(rec);
        }
        private static void CopyTree(string source, string dest)
        {
            if (!Directory.Exists(source)) return;
            Normal(source);
            Directory.CreateDirectory(dest);
            foreach (string file in Directory.EnumerateFiles(source))
            {
                Tasks.ThrowIfCancelled(); Normal(file);
                File.Copy(file, Path.Combine(dest, Path.GetFileName(file)), false);
            }
            foreach (string dir in Directory.EnumerateDirectories(source))
            {
                Tasks.ThrowIfCancelled();
                CopyTree(dir, Path.Combine(dest, Path.GetFileName(dir)));
            }
        }
        private static void SaveJournal(string dir, Dictionary<string, object> journal)
            => WriteAtomic(Path.Combine(dir, JournalName), Json.Stringify(journal));

        private static void Rollback(string dir, Dictionary<string, object> journal)
        {
            string id = Json.Str(Json.Pick(journal, "id"));
            string instance = InstanceDir(id);
            string mods = Path.Combine(instance, "mods"), quarantine = Path.Combine(dir, "quarantine");
            // Restore only files owned by this transaction; never overwrite user files.
            foreach (object item in Json.Arr(Json.Pick(journal, "moves")))
            {
                string name = Json.Str(item);
                if (!NameOk(name)) throw new IOException("事务模组名称无效");
                string from = Path.Combine(quarantine, name), to = Path.Combine(mods, name);
                if (!File.Exists(from)) continue;
                if (File.Exists(to)) throw new IOException("恢复时存在同名模组：" + name);
                Directory.CreateDirectory(mods); Normal(from); File.Move(from, to);
            }
            string added = Json.Str(Json.Pick(journal, "addedFile"));
            if (!string.IsNullOrEmpty(added))
            {
                if (!NameOk(added)) throw new IOException("事务模组名称无效");
                string file = Path.Combine(mods, added);
                if (File.Exists(file))
                {
                    Normal(file);
                    if (!string.Equals(Geode.Core.U.FileSha1(file), Json.Str(Json.Pick(journal, "addedSha1")), StringComparison.OrdinalIgnoreCase))
                        throw new IOException("回滚时发现模组已被修改：" + added);
                    File.Delete(file);
                }
            }
            ReplaceFile(Path.Combine(dir, "old.json"), Path.Combine(instance, id + ".json"));
            ReplaceFile(Path.Combine(dir, "old.jar"), Path.Combine(instance, id + ".jar"));
            if (Json.Bool(Json.Pick(journal, "hadRecord"), true))
                SetRecord(id, Json.Obj(Json.Pick(journal, "record")));
            else Instances.RemoveRecord(id);
            journal["state"] = "rolledback";
            SaveJournal(dir, journal);
            Geode.Core.Log.Info("加载器事务已回滚：" + id);
        }
        private static IEnumerable<string> Journals()
        {
            if (!Directory.Exists(Root)) yield break;
            Normal(Root);
            foreach (string dir in Directory.EnumerateDirectories(Root))
            {
                Normal(dir);
                string file = Path.Combine(dir, JournalName);
                if (File.Exists(file)) { Normal(file); yield return dir; }
            }
        }
        private static Dictionary<string, object> ReadJournal(string dir)
            => Json.Obj(Json.Parse(File.ReadAllText(Path.Combine(dir, JournalName), Encoding.UTF8)));
        internal static bool HasPending(string id)
        {
            foreach (string dir in Journals())
            {
                var j = ReadJournal(dir);
                if (string.Equals(Json.Str(Json.Pick(j, "id")), id, StringComparison.OrdinalIgnoreCase)
                    && Json.Str(Json.Pick(j, "state")) == "prepared") return true;
            }
            return false;
        }
        internal static void RecoverAll()
        {
            foreach (string root in Store.RegisteredGameDirs())
            using (Store.UseResolvedGameDir(root))
            {
                try
                {
                    foreach (string dir in Journals())
                    {
                        try
                        {
                            var j = ReadJournal(dir);
                            if (Json.Str(Json.Pick(j, "state")) == "prepared") Rollback(dir, j);
                        }
                        catch (Exception ex) { Geode.Core.Log.Warn("加载器事务恢复失败：" + dir + " · " + ex.Message); }
                    }
                }
                catch (Exception ex) { Geode.Core.Log.Warn("扫描加载器事务失败：" + ex.Message); }
            }
        }
        internal static async Task<Dictionary<string, object>> Apply(string id, string kind, string version,
            string fingerprint, string requestedName, Action<InstallProgress> report)
        {
            CheckKind(kind, version);
            // Loader changes must never modify mods or copy saves/configuration.
            string addon = "";
            addon = addon ?? "";
            if (addon != "" && (kind != "forge" || (addon != "optifine" && addon != "liteloader")))
                throw new InvalidOperationException("附加组件无效");
            var ct = Tasks.Token;
            void Phase(string phase, double percent) { ct.ThrowIfCancellationRequested(); report(new InstallProgress { Phase = phase, OverallPercent = percent }); }
            Action<InstallProgress> Range(double start, double end) => p =>
            {
                if (p == null) return;
                report(new InstallProgress { Phase = p.Phase, PendingFiles = p.PendingFiles, Done = p.Done,
                    Total = p.Total, Failed = p.Failed, Bytes = p.Bytes, TotalBytes = p.TotalBytes,
                    ByteTotalExact = p.ByteTotalExact, EtaDownload = p.EtaDownload,
                    OverallPercent = p.OverallPercent < 0 ? -1 : start + (end - start) * Math.Min(100, p.OverallPercent) / 100 });
            };
            var rec = Get(id);
            string displayName = (requestedName ?? "").Trim();
            if (displayName.Length == 0 || displayName.Length > 100 || !NameOk(displayName)
                || System.Text.RegularExpressions.Regex.IsMatch(displayName.Split('.')[0].TrimEnd(), @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                throw new InvalidOperationException("请输入有效的实例名称（最多 100 字符）");
            VersionLifecycle.RequireInstanceTarget(Store.McDir, displayName);
            if (Instances.Load().Any(r => !string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase)
                && (string.Equals(r.Name, displayName, StringComparison.OrdinalIgnoreCase) || string.Equals(r.Id, displayName, StringComparison.OrdinalIgnoreCase))))
                throw new InvalidOperationException("不可与现有游戏实例重名");
            if (Launcher.IsRunning(id, Store.McDir) || HasPending(id)) throw new InvalidOperationException("实例正在运行或存在待恢复事务");
            if (rec.Loader == kind && (kind == "vanilla" || rec.LoaderVersion == version)) throw new InvalidOperationException("目标与当前加载器相同");
            var mods = Audit(rec, kind, version);
            if (Fingerprint(id, kind, version, mods) != fingerprint) throw new InvalidOperationException("模组已变化，请重新预览");
            Phase("校验目标加载器版本", 2);
            if (kind != "vanilla" && !(await Versions(rec.Mc, kind).ConfigureAwait(false))
                .Any(v => Json.Str(Json.Pick(v, "version")) == version))
                throw new InvalidOperationException("目标加载器版本不在当前 Minecraft 的可用列表中");
            var settings = Store.LoadSettings();
            string root = Store.McDir, instance = InstanceDir(id);
            string oldJson = Path.Combine(instance, id + ".json"), oldJar = Path.Combine(instance, id + ".jar");
            Normal(oldJson); Normal(oldJar);
            if (!File.Exists(oldJson) || !File.Exists(oldJar)) throw new IOException("缺少标准实例 JSON 或核心文件");
            using var stage = new VersionInstallStage();
            using var reuse = stage.UseDownloadReuse();
            string candidateJson, candidateJar, addonVersion = "";
            using (Store.UseResolvedGameDir(stage.Root))
            {
                Phase("复用并准备原版文件", 5);
                // Standalone instances often have the Mojang client only under
                // their own ID. Seed a private copy; Installer verifies it
                // against the official client digest before using it.
                string baseDir = Store.VersionDir(settings, rec.Mc);
                Directory.CreateDirectory(baseDir);
                File.Copy(oldJar, Path.Combine(baseDir, rec.Mc + ".jar"), false);
                await Installer.InstallAsync(rec.Mc, settings, OsCtx.Current(), Range(5, 23)).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                string parent = rec.Mc;
                if (kind == "forge" || kind == "neoforge")
                    parent = await ForgeInstaller.EnsureAsync(rec.Mc, kind, version, settings, OsCtx.Current(),
                        (p, d, t) => Phase(p, 30), Range(23, 62)).ConfigureAwait(false);
                else if (kind == "fabric" || kind == "quilt")
                    parent = InstanceService.RunCoreJob("安装 " + kind, j => Geode.Core.Loaders.Install(
                        new Geode.Core.LoaderChoice { Kind = kind, GameVersion = rec.Mc, LoaderVersion = version }, j), ct);
                ct.ThrowIfCancellationRequested();
                var child = new Dictionary<string, object> { ["id"] = stage.Id, ["inheritsFrom"] = parent, ["type"] = "instance",
                    [VersionBranding.Loader] = kind, [VersionBranding.Minecraft] = rec.Mc,
                    [VersionBranding.LoaderVersion] = version ?? "", [VersionBranding.InstalledAt] = DateTime.Now.ToString("s") };
                if (addon == "optifine")
                {
                    Phase("安装兼容的 OptiFine", 56);
                    var job = new Geode.Core.ActionJob("查询 OptiFine", j => { }, false);
                    var build = Geode.Core.OptifineInstaller.FetchBuilds(rec.Mc, job, out _)
                        .Where(b => MatchesForge(b.ForgeVersion, version)).OrderBy(b => b.Preview).FirstOrDefault();
                    if (build == null) throw new InvalidOperationException("没有匹配此 Forge 的 OptiFine");
                    addonVersion = build.CleanDisplay;
                    string profile = InstanceService.RunCoreJob("安装 OptiFine", j => Geode.Core.OptifineInstaller.Install(
                        new Geode.Core.LoaderChoice { Kind = "optifine", GameVersion = rec.Mc, LoaderVersion = addonVersion }, j, true), ct);
                    InstanceService.ApplyForgeOptifine(child, profile, parent, settings);
                }
                else if (addon == "liteloader")
                {
                    Phase("准备 LiteLoader", 56);
                    var lite = LiteLoaderSupport.Require(rec.Mc, "");
                    var baseProfile = await McVersion.ResolveAsync(parent).ConfigureAwait(false);
                    LiteLoaderSupport.ApplyProfile(child, lite, false, Json.Arr(Json.Pick(baseProfile.Data, "libraries")),
                        Json.Str(Json.Pick(baseProfile.Data, "mainClass")), Json.Pick(baseProfile.Data, "arguments", "game") != null);
                    addonVersion = lite.Version;
                }
                string dir = Store.VersionDir(settings, stage.Id);
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, stage.Id + ".json"), Json.Stringify(child), new UTF8Encoding(false));
                await Installer.InstallAsync(stage.Id, settings, OsCtx.Current(), Range(62, 75), true).ConfigureAwait(false);
                await VersionLifecycle.FlattenAsync(stage.Id, settings).ConfigureAwait(false);
                var command = await Launcher.BuildInstallCheckAsync(stage.Id, settings, OsCtx.Current()).ConfigureAwait(false);
                await LaunchDependencies.VerifyInstallationAsync(command, Store.LibrariesDir(settings), kind, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(rec.JavaPath))
                {
                    var java = Geode.Core.Java.Probe(rec.JavaPath);
                    int min = Java.RequiredLaunchMajor(command.Version, rec.Mc);
                    int max = Java.MaximumLaunchMajor(command.Version, min, rec.Mc);
                    if (java == null || java.Major < min || java.Major > max)
                        throw new InvalidOperationException("自定义 Java 不兼容目标配置（需要 Java " + min
                            + (max == int.MaxValue ? "+" : " 至 " + max) + "）。请先在版本设置中调整 Java。");
                }
                candidateJson = Path.Combine(dir, stage.Id + ".json");
                candidateJar = Path.Combine(dir, stage.Id + ".jar");
            }
            ct.ThrowIfCancellationRequested();
            Phase("合并已校验的共享依赖", 78);
            var candidate = Json.Obj(Json.Parse(File.ReadAllText(candidateJson, Encoding.UTF8)));
            stage.MergeDependencies(candidate);
            candidate["id"] = id;
            candidate.Remove("jar"); candidate.Remove("inheritsFrom");
            if (Launcher.IsRunning(id, root) || Fingerprint(id, kind, version, Audit(rec, kind, version)) != fingerprint)
                throw new InvalidOperationException("实例运行状态或模组已变化，请重新预览");
            string tx = Path.Combine(Root, Guid.NewGuid().ToString("N"));
            if (Directory.Exists(Root)) Normal(Root);
            Directory.CreateDirectory(tx); Normal(Root); Normal(tx);
            File.Copy(oldJson, Path.Combine(tx, "old.json"));
            File.Copy(oldJar, Path.Combine(tx, "old.jar"));
            Phase("保存启动配置回滚记录", 82);
            var moves = Array.Empty<string>();
            string apiFile = "", apiSha = "";
            var journal = new Dictionary<string, object> { ["id"] = id, ["state"] = "prepared",
                ["record"] = RecordState(rec), ["hadRecord"] = Instances.Find(id) != null, ["moves"] = moves,
                ["addedFile"] = apiFile, ["addedSha1"] = apiSha };
            ct.ThrowIfCancellationRequested();
            if (Fingerprint(id, kind, version, Audit(rec, kind, version)) != fingerprint)
                throw new InvalidOperationException("备份期间实例已变化，请重新预览");
            SaveJournal(tx, journal);
            try
            {
                Phase("保留现有模组", 88);
                Phase("提交实例启动配置", 92);
                WriteAtomic(oldJson, Json.Stringify(candidate));
                ReplaceFile(candidateJar, oldJar);
                Phase("自动更新实例名称", 94);
                rec.Name = displayName;
                rec.Loader = kind; rec.LoaderVersion = kind == "vanilla" ? "" : version;
                rec.Optifine = addon == "optifine"; rec.LiteLoader = addon == "liteloader";
                rec.OptifineVersion = rec.Optifine ? addonVersion : "";
                rec.LiteLoaderVersion = rec.LiteLoader ? addonVersion : "";
                Instances.Add(rec);
                var finalCommand = await Launcher.BuildInstallCheckAsync(id, settings, OsCtx.Current()).ConfigureAwait(false);
                await LaunchDependencies.VerifyInstallationAsync(finalCommand, Store.LibrariesDir(settings), kind, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                journal["state"] = "committed"; SaveJournal(tx, journal);
                Geode.Core.Log.Info("加载器事务提交成功：" + id + " → " + kind + " " + version);
            }
            catch
            {
                journal["state"] = "prepared";
                Rollback(tx, journal);
                throw;
            }
            return new Dictionary<string, object> { ["id"] = id, ["loader"] = kind, ["isolated"] = moves.Length };
        }
        internal static object[] Isolated(string id)
        {
            var result = new List<object>();
            foreach (string dir in Journals())
            {
                var j = ReadJournal(dir);
                if (Json.Str(Json.Pick(j, "id")) != id || Json.Str(Json.Pick(j, "state")) != "committed") continue;
                string q = Path.Combine(dir, "quarantine");
                if (!Directory.Exists(q)) continue;
                Normal(q);
                foreach (string f in Directory.EnumerateFiles(q))
                    result.Add(new { transaction = Path.GetFileName(dir), file = Path.GetFileName(f) });
            }
            return result.ToArray();
        }
        internal static void Restore(string id, string transaction, string file)
        {
            Get(id);
            if (!NameOk(transaction) || !Guid.TryParseExact(transaction, "N", out _) || !NameOk(file))
                throw new InvalidOperationException("无效隔离文件");
            string dir = Path.Combine(Root, transaction); Normal(dir);
            var j = ReadJournal(dir);
            if (Json.Str(Json.Pick(j, "id")) != id || Json.Str(Json.Pick(j, "state")) != "committed"
                || !Json.Arr(Json.Pick(j, "moves")).Any(x => Json.Str(x) == file))
                throw new InvalidOperationException("隔离记录不存在");
            string q = Path.Combine(dir, "quarantine"); Normal(q);
            string source = Path.Combine(q, file); Normal(source);
            string dest = Path.Combine(InstanceDir(id), "mods");
            Directory.CreateDirectory(dest); Normal(dest);
            File.Move(source, Path.Combine(dest, file)); // Never overwrite.
        }
    }
}
