using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Geode.Core;

namespace Pel
{
    internal static partial class ModUpdates
    {
        private sealed class Entry
        {
            public string Name, OldName, OldHash, Project, CurrentId, CurrentDate, CurrentVersion;
            public string NewName, NewHash, Sha512, NewId, NewVersion, Url, Status = "unknown", Reason = "";
            public long Size;
            public bool Disabled, CurseForge;
            public Dictionary<string, object> Metadata;
            public object ToJson() { return new Dictionary<string, object> {
                { "fileName", OldName }, { "name", Name }, { "currentVersion", CurrentVersion },
                { "newVersion", NewVersion }, { "status", Status }, { "reason", Reason }, { "disabled", Disabled } }; }
        }
        private sealed class Plan
        {
            public string Token, Id, Root, GameDir, Mc, Loader;
            public bool Modpack;
            public DateTime Created = DateTime.UtcNow;
            public List<Entry> Entries = new List<Entry>();
        }
        private sealed class UpdateJob : Job
        {
            public UpdateJob(Action<InstallProgress> report) : base("更新模组")
            {
                ProgressChanged += (sender, p) => report(new InstallProgress {
                    Phase = p.Phase, Done = p.DoneFiles, Total = p.TotalFiles, Bytes = p.DoneBytes,
                    TotalBytes = p.TotalBytes, ByteTotalExact = p.ByteTotalExact, OverallPercent = p.OverallPercent });
            }
            protected override void Execute() { }
        }
        private static readonly object Gate = new object();
        private static readonly SemaphoreSlim CheckGate = new SemaphoreSlim(1, 1);
        private static readonly Dictionary<string, Plan> Plans = new Dictionary<string, Plan>();

        internal static void ProtectMutation()
        {
            if (Tasks.Current.Kind == "modupdate" && Tasks.Current.State == "running")
                throw new InvalidOperationException("模组正在更新，请等待更新完成或取消任务后再修改文件");
        }

        internal static bool IsModpack(string id)
        {
            try
            {
                string dir = VersionLifecycle.CheckedDirectory(Store.LoadSettings(), id);
                string json = Path.Combine(dir, id + ".json");
                if (File.Exists(json))
                {
                    var data = Json.Obj(Json.Parse(File.ReadAllText(json, Encoding.UTF8)));
                    if (!string.IsNullOrEmpty(Json.Str(Pel.VersionBranding.Read(data, Pel.VersionBranding.Modpack)))) return true;
                }
                return File.Exists(Path.Combine(dir, "modrinth.index.json")) || File.Exists(Path.Combine(dir, "manifest.json"));
            }
            catch { return false; }
        }

        private static Plan Context(string id)
        {
            var settings = Store.LoadSettings();
            var installed = Store.ListInstalled(settings).FirstOrDefault(v => string.Equals(Json.Str(v["id"]), id, StringComparison.OrdinalIgnoreCase));
            if (installed == null) throw new InvalidOperationException("游戏实例不存在或尚未安装");
            string loader = Json.Str(installed["loader"]);
            if (!new[] { "fabric", "forge", "neoforge", "quilt" }.Contains(loader))
                throw new InvalidOperationException("当前加载器暂不支持可靠的模组更新检测");
            string root = Path.GetFullPath(Json.Str(installed["gameRoot"]));
            EnsureDirectory(root);
            return new Plan { Id = id, Root = root, GameDir = Store.McDir, Mc = Json.Str(installed["mc"]), Loader = loader,
                Modpack = IsModpack(id), Token = Guid.NewGuid().ToString("N") };
        }

        internal static void EnsureDirectory(string root)
        {
            for (var dir = new DirectoryInfo(root); dir != null && dir.Exists; dir = dir.Parent)
                if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("模组更新不支持重定向目录：" + dir.FullName);
        }
        private static Dictionary<string, object> Request(string relative, object body, CancellationToken ct, bool officialOnly = false)
        {
            var hosts = officialOnly || Store.SourceMode() == 1 ? new[] { "https://api.modrinth.com/v2" }
                : new[] { "https://mod.mcimirror.top/modrinth/v2", "https://api.modrinth.com/v2" };
            Exception last = null;
            bool notFound = false;
            foreach (string host in hosts)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    using (var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, host + relative))
                    {
                        timeout.CancelAfter(Downloader.MetaTimeoutMs);
                        if (body != null) request.Content = new StringContent(Json.Stringify(body), Encoding.UTF8, "application/json");
                        using (var response = Downloader.TransferClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token).GetAwaiter().GetResult())
                        {
                            if (response.StatusCode == HttpStatusCode.NotFound) { notFound = true; continue; }
                            if (!response.IsSuccessStatusCode) throw new IOException("更新接口 HTTP " + (int)response.StatusCode);
                            return Json.Obj(Json.Parse(response.Content.ReadAsStringAsync().GetAwaiter().GetResult()));
                        }
                    }
                }
                catch (Exception ex) { ct.ThrowIfCancellationRequested(); last = ex; }
            }
            if (last == null && notFound) return null;
            throw new IOException("模组更新查询失败：" + (last == null ? "未知错误" : last.Message), last);
        }

        public static object Check(Dictionary<string, object> body)
        {
            if (!CheckGate.Wait(0)) throw new InvalidOperationException("已有模组更新检查正在进行，请稍候");
            try
            {
                if (Tasks.DownloadBusy) throw new InvalidOperationException("请等待当前下载或安装任务完成后检查更新");
                var plan = Context(Json.Str(Json.Pick(body, "id")));
                string mods = Path.Combine(plan.Root, "mods");
                if (Directory.Exists(mods))
                {
                    EnsureDirectory(mods);
                    foreach (string path in Directory.GetFiles(mods).OrderBy(Path.GetFileName))
                    {
                        string name = Path.GetFileName(path);
                        if (!name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)
                            && !name.EndsWith(".jar.pel", StringComparison.OrdinalIgnoreCase)
                            && !name.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase)) continue;
                        plan.Entries.Add(new Entry { OldName = name, Name = name,
                            Disabled = !name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) });
                    }
                }
                using (var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5)))
                    Parallel.ForEach(plan.Entries, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = timeout.Token }, entry =>
                    {
                        try
                        {
                            string path = Path.Combine(mods, entry.OldName);
                            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("不支持链接文件");
                            entry.OldHash = U.FileSha1(path);
                            Dictionary<string, object> current;
                            try { current = Request("/version_file/" + entry.OldHash + "?algorithm=sha1", null, timeout.Token); }
                            catch (IOException)
                            {
                                if (TryCheckCurseForge(plan, entry, path, timeout.Token)) return;
                                throw;
                            }
                            if (current == null)
                            {
                                if (!TryCheckCurseForge(plan, entry, path, timeout.Token))
                                    entry.Reason = "Modrinth / CurseForge 均未精确识别该文件，不能确认是否最新";
                                return;
                            }
                            if (!Json.Arr(Json.Pick(current, "files")).Any(f => string.Equals(Json.Str(Json.Pick(Json.Obj(f), "hashes", "sha1")), entry.OldHash, StringComparison.OrdinalIgnoreCase)))
                                throw new IOException("远程文件哈希与本地模组不符，未识别为可更新项目");
                            entry.Project = Json.Str(Json.Pick(current, "project_id"));
                            entry.CurrentId = Json.Str(Json.Pick(current, "id"));
                            entry.CurrentDate = Json.Str(Json.Pick(current, "date_published"));
                            entry.CurrentVersion = Json.Str(Json.Pick(current, "version_number"));
                            entry.Name = Json.Str(Json.Pick(current, "name"), entry.OldName);
                            var next = Request("/version_file/" + entry.OldHash + "/update?algorithm=sha1", new Dictionary<string, object> {
                                { "loaders", new[] { plan.Loader } }, { "game_versions", new[] { plan.Mc } }, { "version_types", new[] { "release" } }
                            }, timeout.Token);
                            FillCandidate(entry, next, plan.Mc, plan.Loader);
                        }
                        catch (Exception ex) { entry.Status = "error"; entry.Reason = ex.Message; }
                    });
                // Reject ambiguous duplicate projects and required dependencies which are absent.
                foreach (var entry in plan.Entries.Where(e => e.Status == "update"))
                {
                    try { ValidateDependencies(plan, new List<Entry> { entry }, false); }
                    catch (Exception ex) { entry.Status = "blocked"; entry.Reason = ex.Message; }
                }
                lock (Gate)
                {
                    foreach (string token in Plans.Where(p => (DateTime.UtcNow - p.Value.Created).TotalMinutes > 15 || p.Value.Id == plan.Id).Select(p => p.Key).ToArray()) Plans.Remove(token);
                    Plans[plan.Token] = plan;
                }
                return new Dictionary<string, object> { { "token", plan.Token }, { "id", plan.Id }, { "isModpack", plan.Modpack },
                    { "items", plan.Entries.Select(e => e.ToJson()).ToArray() }, { "updates", plan.Entries.Count(e => e.Status == "update") } };
            }
            finally { CheckGate.Release(); }
        }

        private static void FillCandidate(Entry entry, Dictionary<string, object> next, string mc, string loader)
        {
            if (next == null) { entry.Reason = "未查到匹配的稳定版，不能确认是否最新"; return; }
            entry.Status = "latest";
            if (Json.Str(Json.Pick(next, "id")) == entry.CurrentId) return;
            if (Json.Str(Json.Pick(next, "project_id")) != entry.Project
                || !Json.Arr(Json.Pick(next, "game_versions")).Any(v => Json.Str(v) == mc)
                || !Json.Arr(Json.Pick(next, "loaders")).Any(v => Json.Str(v) == loader)
                || Json.Str(Json.Pick(next, "version_type")) != "release")
                throw new IOException("更新元数据与游戏版本、加载器或稳定版条件不符");
            DateTimeOffset oldDate, newDate;
            if (!DateTimeOffset.TryParse(entry.CurrentDate, out oldDate)
                || !DateTimeOffset.TryParse(Json.Str(Json.Pick(next, "date_published")), out newDate))
                throw new IOException("无法核对发布时间，未自动选择更新");
            if (newDate <= oldDate) return; // Never downgrade a newer beta to an older stable release.
            var files = Json.Arr(Json.Pick(next, "files")).Select(Json.Obj).Where(f => f != null).ToList();
            var file = files.FirstOrDefault(f => Json.Bool(Json.Pick(f, "primary"))) ?? (files.Count == 1 ? files[0] : null);
            if (file == null) throw new IOException("无法确定应安装的模组文件");
            string hash = Json.Str(Json.Pick(file, "hashes", "sha1"));
            string strong = Json.Str(Json.Pick(file, "hashes", "sha512"));
            if (strong != null && (strong.Length != 128 || !strong.All(Uri.IsHexDigit)))
                throw new IOException("更新文件 SHA-512 格式无效");
            entry.Sha512 = strong;
            string name = Json.Str(Json.Pick(file, "filename"));
            string url = Json.Str(Json.Pick(file, "url"));
            Uri uri;
            if (string.IsNullOrEmpty(hash) || hash.Length != 40 || !hash.All(Uri.IsHexDigit)
                || string.IsNullOrEmpty(name) || Path.GetFileName(name) != name || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || !name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)
                || !Uri.TryCreate(url, UriKind.Absolute, out uri) || uri.Scheme != "https"
                || (entry.CurseForge ? !uri.Host.EndsWith(".forgecdn.net", StringComparison.OrdinalIgnoreCase) : uri.Host != "cdn.modrinth.com")
                || !string.IsNullOrEmpty(uri.UserInfo) || !uri.IsDefaultPort)
                throw new IOException("更新文件地址、名称或哈希无效");
            if (hash.Equals(entry.OldHash, StringComparison.OrdinalIgnoreCase)) return;
            entry.NewHash = hash; entry.NewName = name + (entry.Disabled ? (entry.OldName.EndsWith(".pel", StringComparison.OrdinalIgnoreCase) ? ".pel" : ".disabled") : "");
            entry.NewId = Json.Str(Json.Pick(next, "id")); entry.NewVersion = Json.Str(Json.Pick(next, "version_number"));
            entry.Url = url; entry.Size = Json.Long(Json.Pick(file, "size"), -1); entry.Metadata = next;
            if (entry.Size <= 0) throw new IOException("更新文件缺少大小信息");
            entry.Status = "update";
        }

        private static void ValidateDependencies(Plan plan, List<Entry> selected, bool final)
        {
            foreach (var entry in selected)
            {
                if (plan.Entries.Count(e => e.Project == entry.Project && e.Disabled == entry.Disabled) > 1)
                    throw new IOException("该项目存在多个本地文件，请先处理重复模组：" + entry.OldName);
                foreach (var raw in Json.Arr(Json.Pick(entry.Metadata, "dependencies")))
                {
                    var dependency = Json.Obj(raw);
                    string type = Json.Str(Json.Pick(dependency, "dependency_type"));
                    if (type != "required" && type != "incompatible") continue;
                    string project = Json.Str(Json.Pick(dependency, "project_id"));
                    string version = Json.Str(Json.Pick(dependency, "version_id"));
                    var matches = plan.Entries.Where(e => (entry.Disabled || !e.Disabled)
                        && ((!string.IsNullOrEmpty(project) && e.Project == project)
                            || (!string.IsNullOrEmpty(version) && (e.CurrentId == version || e.NewId == version)))).ToList();
                    bool satisfied = matches.Any(e => string.IsNullOrEmpty(version) || (final && selected.Contains(e) ? e.NewId : e.CurrentId) == version
                        || (!final && e.Status == "update" && e.NewId == version));
                    if ((type == "required" && !satisfied) || (type == "incompatible" && satisfied))
                        throw new IOException(type == "required" ? "缺少所需前置或前置版本不匹配，请先安装/同时更新相关前置" : "更新声明了与当前模组不兼容的依赖");
                }
            }
        }

        public static object Start(Dictionary<string, object> body)
        {
            Plan plan;
            lock (Gate)
                if (!Plans.TryGetValue(Json.Str(Json.Pick(body, "token")), out plan) || (DateTime.UtcNow - plan.Created).TotalMinutes > 15)
                    throw new InvalidOperationException("检查结果已过期，请重新检查模组更新");
            var current = Context(plan.Id);
            if (current.Root != plan.Root || current.Mc != plan.Mc || current.Loader != plan.Loader)
                throw new InvalidOperationException("实例设置已经改变，请重新检查更新");
            if (!Json.Bool(Json.Pick(body, "confirmed"))) throw new InvalidOperationException("请先确认更新所选模组");
            if ((current.Modpack || plan.Modpack) && !Json.Bool(Json.Pick(body, "modpackConfirmed")))
                throw new InvalidOperationException("这是整合包，更新模组可能破坏整合包兼容性，请谨慎更新并明确确认");
            var names = new HashSet<string>(Json.Arr(Json.Pick(body, "files")).Select(v => Json.Str(v)), StringComparer.OrdinalIgnoreCase);
            var selected = plan.Entries.Where(e => e.Status == "update" && names.Contains(e.OldName)).ToList();
            if (selected.Count == 0 || selected.Count != names.Count) throw new InvalidOperationException("没有有效的待更新模组，请重新检查");
            ValidateDependencies(plan, selected, true);
            if (Tasks.DownloadBusy) throw new InvalidOperationException("请等待当前下载或安装任务完成");
            Tasks.Run("modupdate", "更新模组 · " + plan.Id, tick =>
            {
                var job = new UpdateJob(tick);
                bool pending;
                using (Tasks.Token.Register(job.Cancel)) pending = Execute(plan, selected, job);
                lock (Gate) Plans.Remove(plan.Token);
                return Task.FromResult(new Dictionary<string, object> { ["updated"] = pending ? 0 : selected.Count,
                    ["warning"] = pending ? "模组更新已下载，游戏退出后自动替换" : "" });
            }, null, Path.Combine(plan.Root, "mods"));
            return new Dictionary<string, object> { { "started", true }, { "count", selected.Count } };
        }

        private static bool Execute(Plan plan, List<Entry> selected, Job job)
        {
            string mods = Path.Combine(plan.Root, "mods");
            EnsureDirectory(mods);
            bool queued = false;
            string stage = Path.Combine(mods, ".pel-update-" + Guid.NewGuid().ToString("N"));
            string backup = Path.Combine(plan.Root, ".pel-mod-update-backups", DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(stage);
                using (job.ScopeProgress(0, 90))
                {
                    bool exactByteTotal = selected.All(e => e.Size > 0);
                    long totalBytes = exactByteTotal ? selected.Sum(e => e.Size) : 0;
                    job.BeginPhase("下载模组更新", selected.Count, totalBytes, exactByteTotal);
                    foreach (var entry in selected)
                    {
                        job.Pump(); job.Phase = "下载更新：" + entry.OldName;
                        try { Downloader.DownloadFile(new[] { entry.Url }, Path.Combine(stage, entry.NewName), entry.NewHash, entry.Size, job, true, null); }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex) { throw new IOException("模组更新下载失败「" + entry.OldName + "」：" + ex.Message, ex); }
                    }
                }
                job.Pump();
                lock (Launcher.OptionsGate)
                {
                    var current = Context(plan.Id);
                    if (!string.Equals(current.Root, plan.Root, StringComparison.OrdinalIgnoreCase)
                        || current.Mc != plan.Mc || current.Loader != plan.Loader)
                        throw new IOException("实例目录或加载器设置已变化，未替换任何模组，请重新检查更新");
                    if (Same(preparing, plan.Root) || InUse(plan.Root))
                    {
                        QueueUpdate(plan, selected, stage);
                        queued = true;
                        return true;
                    }
                    Commit(plan, selected, stage, backup);
                }
                job.Phase = "模组更新完成，原文件备份于：" + backup;
                return false;
            }
            finally { try { if (!queued && Directory.Exists(stage)) Directory.Delete(stage, true); } catch { } }
        }

        private static void CheckStrongHash(string file, string expected)
        {
            if (expected == null) return; // Some providers publish only SHA-1.
            using var stream = File.OpenRead(file);
            using var sha = System.Security.Cryptography.SHA512.Create();
            if (!string.Equals(U.Hex(sha.ComputeHash(stream)), expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("模组更新 SHA-512 不匹配，已保留原文件");
        }

        private static void Commit(Plan plan, List<Entry> selected, string stage, string backup)
        {
            string mods = Path.Combine(plan.Root, "mods");
            EnsureDirectory(mods);
            // The new batch doesn't exist yet: validate its parent independently.
            EnsureDirectory(Path.GetDirectoryName(backup));
            EnsureDirectory(backup);
            var destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in selected)
            {
                string original = Path.Combine(mods, entry.OldName), target = Path.Combine(mods, entry.NewName);
                if (!File.Exists(original) || (File.GetAttributes(original) & FileAttributes.ReparsePoint) != 0
                    || !U.FileSha1Matches(original, entry.OldHash)) throw new IOException("原模组已改变，请重新检查：" + entry.OldName);
                if (!destinations.Add(target) || Directory.Exists(target) || (!string.Equals(original, target, StringComparison.OrdinalIgnoreCase) && File.Exists(target)))
                    throw new IOException("目标文件已存在或重复，未覆盖：" + entry.NewName);
                if (!FileTransfer.IsUsable(Path.Combine(stage, entry.NewName), entry.NewHash, entry.Size)) throw new IOException("更新文件校验失败：" + entry.NewName);
                CheckStrongHash(Path.Combine(stage, entry.NewName), entry.Sha512);
            }
            Directory.CreateDirectory(backup);
            var moved = new List<Entry>(); var committed = new List<Entry>();
            var rec = Instances.Find(plan.Id); var oldRecords = rec == null ? null : rec.Mods;
            string registry = Instances.MetadataPath;
            string savedRegistry = Path.Combine(backup, "instances.json");
            bool registrySaved = rec != null && File.Exists(registry);
            if (registrySaved) File.Copy(registry, savedRegistry, false);
            try
            {
                foreach (var entry in selected)
                {
                    File.Move(Path.Combine(mods, entry.OldName), Path.Combine(backup, entry.OldName)); moved.Add(entry);
                    File.Move(Path.Combine(stage, entry.NewName), Path.Combine(mods, entry.NewName)); committed.Add(entry);
                }
                if (rec != null)
                {
                    rec.Mods = oldRecords.Where(r => !selected.Any(e => string.Equals(e.OldName, r.FileName, StringComparison.OrdinalIgnoreCase))).ToList();
                    foreach (var e in selected) rec.Mods.Add(new ModRecord { ProjectId = e.CurseForge ? e.Project.Substring(3) : e.Project,
                        VersionId = e.CurseForge ? e.NewId.Substring(3) : e.NewId, Name = e.Name,
                        FileName = e.NewName, Sha1 = e.NewHash, Size = e.Size });
                    Instances.Add(rec);
                }
            }
            catch (Exception failure)
            {
                if (rec != null) rec.Mods = oldRecords;
                var errors = new List<string>();
                if (rec != null && File.Exists(savedRegistry))
                    try { File.Copy(savedRegistry, registry, true); } catch (Exception ex) { errors.Add("实例记录恢复失败：" + ex.Message); }
                foreach (var e in committed) try { File.Delete(Path.Combine(mods, e.NewName)); } catch (Exception ex) { errors.Add(ex.Message); }
                foreach (var e in moved) try { File.Move(Path.Combine(backup, e.OldName), Path.Combine(mods, e.OldName)); } catch (Exception ex) { errors.Add(ex.Message); }
                if (errors.Count > 0) throw new IOException("更新失败且部分文件回滚失败，请保留备份目录 " + backup + "；" + string.Join("；", errors), failure);
                throw new IOException("更新失败，已恢复原模组：" + failure.Message, failure);
            }
            // Never rotate backups from a failed or partially rolled back transaction.
            try { RetainLatestBackup(plan, selected, backup, registrySaved); }
            catch (Exception ex)
            {
                try { Geode.Core.Log.Warn("模组更新已完成，保留未能清理的旧备份：" + ex.Message); } catch { }
            }
        }
    }
}
