using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Geode.Core;

namespace Pel
{
    /// <summary>模组中文显示名、机器翻译候选、显式批量改名与撤销记录。</summary>
    internal static class ModFileNames
    {
        private sealed class RenameChange
        {
            public string Source, Destination;
            public long Length, LastWriteTicks;
            public bool MachineCandidate;
        }
        private sealed class RenameRecord
        {
            public string Original, Renamed, Sha256;
            public long Length;
        }
        private sealed class RenamePlan
        {
            public string Id, GameDir, ModsDir;
            public DateTime CreatedUtc;
            public List<RenameChange> Changes = new List<RenameChange>();
            public List<object> Skipped = new List<object>();
        }
        private sealed class TranslationTarget
        {
            public string ModId, Name;
        }
        private sealed class TranslationJob
        {
            public string Id, GameDir, InstanceId;
            public CancellationTokenSource Cancel = new CancellationTokenSource();
            public List<TranslationTarget> Targets = new List<TranslationTarget>();
            public int Done, Translated, MissingMetadataNames;
            public string State = "running", Error = "";
            public DateTime CreatedUtc = DateTime.UtcNow;
            public Task Worker;
        }

        private static readonly object Gate = new object();
        private static readonly Dictionary<string, string> Overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, string> CandidateCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, List<RenameRecord>> RenameMappings = new Dictionary<string, List<RenameRecord>>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, RenamePlan> Plans = new Dictionary<string, RenamePlan>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, TranslationJob> Jobs = new Dictionary<string, TranslationJob>(StringComparer.OrdinalIgnoreCase);
        private static readonly SemaphoreSlim DisplayTranslationSlots = new SemaphoreSlim(2);
        private static bool Loaded;

        private static string DataDir
        {
            get { return string.IsNullOrWhiteSpace(Store.AppDir) ? Distribution.LauncherDataDirectory(Distribution.Root) : Store.AppDir; }
        }
        private static string StatePath { get { return Path.Combine(DataDir, "mod-file-names.json"); } }
        private static string CandidatePath { get { return Path.Combine(DataDir, "mod-file-name-candidates.json"); } }

        internal static string ChineseName(string modId, string realName, out string source)
        {
            EnsureLoaded();
            source = "";
            string key = IdentityKey(modId, realName);
            string value;
            lock (Gate)
            {
                if (key.Length > 0 && Overrides.TryGetValue(key, out value) && !string.IsNullOrWhiteSpace(value))
                { source = "用户自定义"; return value; }
            }
            if (string.IsNullOrWhiteSpace(modId) && string.IsNullOrWhiteSpace(realName)) return "";
            value = ModNames.ChineseNameForMod(modId, realName);
            if (!string.IsNullOrWhiteSpace(value))
            {
                source = Geode.Core.Translate.HasChinese(realName) ? "模组元数据" : "本地译名库";
                return value;
            }
            return "";
        }

        internal static string CachedCandidate(string modId, string realName)
        {
            EnsureLoaded();
            string key = IdentityKey(modId, realName);
            if (key.Length == 0) return "";
            lock (Gate)
            {
                string candidate;
                return CandidateCache.TryGetValue(key, out candidate) && !IsStaleCandidate(candidate) ? candidate : "";
            }
        }

        private static bool IsStaleCandidate(string candidate)
        {
            string value = (candidate ?? "").Trim();
            return value.Length == 0
                || value.IndexOf("#mandatory", StringComparison.OrdinalIgnoreCase) >= 0
                || value.IndexOf("#optional", StringComparison.OrdinalIgnoreCase) >= 0
                || value.IndexOf("#必填", StringComparison.OrdinalIgnoreCase) >= 0
                || value.IndexOf("#可选", StringComparison.OrdinalIgnoreCase) >= 0
                || value.StartsWith("\"", StringComparison.Ordinal)
                || value.EndsWith("\"", StringComparison.Ordinal);
        }

        private static string DisplayTranslationCacheKey(string modId, string name)
        {
            using (var sha = SHA256.Create())
            {
                var identity = Encoding.UTF8.GetBytes(modId.ToLowerInvariant() + "\n" + name);
                return "mod-display-name-v1/" + U.Hex(sha.ComputeHash(identity)) + ".json";
            }
        }

        private static bool IsDisplayTranslation(string value)
            => value != null && value.Length <= 48 && !value.Any(char.IsControl)
                && !IsStaleCandidate(value) && Geode.Core.Translate.HasChinese(value);

        internal static async Task<object> ResolveDisplayTranslation(Dictionary<string, object> body)
        {
            string modId = Read(body, "modId").Trim(), name = Read(body, "name").Trim();
            if (name.Length == 0 || name.Length > 180 || name.Any(char.IsControl)
                || modId.Length > 100 || modId.Any(char.IsControl))
                return new { nameChinese = "", machine = false };

            string known = ChineseName(modId, name, out _);
            if (!string.IsNullOrWhiteSpace(known)) return new { nameChinese = known, machine = false };
            string candidate = CachedCandidate(modId, name);
            if (IsDisplayTranslation(candidate)) return new { nameChinese = candidate, machine = true };

            string key = DisplayTranslationCacheKey(modId, name);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(38));
            bool acquired = false;
            try
            {
                await DisplayTranslationSlots.WaitAsync(deadline.Token).ConfigureAwait(false);
                acquired = true;
                candidate = Json.Str(Json.Pick(Cache.Read(key, 24 * 90), "text"));
                if (IsDisplayTranslation(candidate)) return new { nameChinese = candidate, machine = true };
                if (Cache.Read(key + ".retry", 5.0 / 60) != null) return new { nameChinese = "", machine = false };
                candidate = await Geode.Core.Translate.TryNameCandidateAsync(name, deadline.Token).ConfigureAwait(false);
                if (!IsDisplayTranslation(candidate))
                {
                    Cache.Write(key + ".retry", "{}");
                    return new { nameChinese = "", machine = false };
                }
                // This cache is separate from the candidate store used by explicit
                // filename previews and never participates in rename planning.
                Cache.Write(key, Json.Stringify(new Dictionary<string, object> { { "text", candidate } }));
                return new { nameChinese = candidate, machine = true };
            }
            catch (OperationCanceledException) { return new { nameChinese = "", machine = false }; }
            finally { if (acquired) DisplayTranslationSlots.Release(); }
        }

        internal static int UndoableCount(string id)
        {
            EnsureLoaded();
            string key = MappingKey(id, Store.McDir, GameContent.GetGameRoot(id));
            lock (Gate)
            {
                List<RenameRecord> records;
                return RenameMappings.TryGetValue(key, out records) ? records.Count : 0;
            }
        }

        internal static object SetCustomName(Dictionary<string, object> body)
        {
            string id = Read(body, "id"), fileName = Read(body, "fileName"), name = Read(body, "chineseName").Trim();
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(fileName)) throw new InvalidOperationException("缺少模组信息，请刷新后重试");
            ValidateChineseName(name);
            ModUpdates.ProtectMutation();
            var item = FindMod(id, fileName);
                string modId = Field(item, "modId"), realName = Field(item, "modNameEnglish");
            string key = IdentityKey(modId, realName);
            if (key.Length == 0) throw new InvalidOperationException("模组没有可用于保存译名的 ID 或真实名称");
            EnsureLoaded();
            if (Json.Bool(body != null && body.ContainsKey("candidateOnly") ? body["candidateOnly"] : null, false)
                && !string.Equals(CachedCandidate(modId, realName), name, StringComparison.Ordinal))
                throw new InvalidOperationException("这个机器翻译候选已过期或不匹配，请刷新后重试");
            lock (Gate)
            {
                Overrides[key] = name;
                SaveStateLocked();
            }
            return new { ok = true, nameChinese = name, source = "用户自定义" };
        }

        private static void ValidateChineseName(string name)
        {
            if (name.Length < 1 || name.Length > 40 || !Geode.Core.Translate.HasChinese(name))
                throw new InvalidOperationException("译名必须为 1–40 个字符且包含简体中文");
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.IndexOfAny(new[] { '[', ']', '\r', '\n' }) >= 0)
                throw new InvalidOperationException("译名不能包含文件名特殊字符或方括号");
        }

        internal static object StartTranslation(Dictionary<string, object> body)
        {
            string id = Read(body, "id");
            if (string.IsNullOrWhiteSpace(id)) throw new InvalidOperationException("请先选择游戏实例");
            ModUpdates.ProtectMutation();
            string modsDir = ResolveModsDir(id);
            if (!Directory.Exists(modsDir)) return new { jobId = "", total = 0, cached = 0, message = "此实例还没有 mods 文件夹" };
            var items = ListModItems(id);
            int cached, missingMetadataNames;
            List<TranslationTarget> targets = CollectTranslationTargets(items, out cached, out missingMetadataNames);
            if (targets.Count == 0)
            {
                string message = cached > 0 ? "已有缓存候选，请在模组列表逐项确认" : "没有需要机器翻译的未知模组名称";
                if (missingMetadataNames > 0) message += "；另有 " + missingMetadataNames + " 个模组无法读取名称元数据，未使用文件名猜译";
                return new { jobId = "", total = 0, cached, missingMetadataNames, message };
            }

            string jobId = Guid.NewGuid().ToString("N");
            var job = new TranslationJob { Id = jobId, InstanceId = id, GameDir = Store.McDir, Targets = targets, MissingMetadataNames = missingMetadataNames };
            lock (Gate)
            {
                foreach (var old in Jobs.Values.Where(x => x.State == "running" && string.Equals(x.GameDir, job.GameDir, StringComparison.OrdinalIgnoreCase)).ToList())
                    throw new InvalidOperationException("此游戏目录已有名称翻译任务正在运行");
                Jobs[jobId] = job;
                PruneJobsLocked();
            }
            job.Worker = Task.Run(async () => await RunTranslation(job).ConfigureAwait(false));
            return new { jobId, total = targets.Count, cached, missingMetadataNames, message = "已开始翻译全部可读取到名称的未知模组；机器译名仅作为候选，不会自动当作官方译名" };
        }

        private static List<TranslationTarget> CollectTranslationTargets(IEnumerable<Dictionary<string, object>> items, out int cached, out int missingMetadataNames)
        {
            var targets = new List<TranslationTarget>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            cached = 0;
            missingMetadataNames = 0;
            foreach (var item in items ?? Enumerable.Empty<Dictionary<string, object>>())
            {
                string modId = Field(item, "modId"), name = Field(item, "modNameEnglish");
                string fileName = Field(item, "fileName");
                if (!string.IsNullOrWhiteSpace(Field(item, "nameChinese"))) continue;
                if (!IsModJar(fileName) || IsChinesePrefixed(fileName)) continue;
                // Some JARs have broken/unsupported metadata. Do not guess a translated
                // title from versioned filenames; surface these separately to the user.
                if (string.IsNullOrWhiteSpace(name)) { missingMetadataNames++; continue; }
                string key = IdentityKey(modId, name);
                if (key.Length == 0) { missingMetadataNames++; continue; }
                string candidate = CachedCandidate(modId, name);
                if (!string.IsNullOrWhiteSpace(candidate)) { cached++; continue; }
                if (seen.Add(key)) targets.Add(new TranslationTarget { ModId = modId, Name = name });
            }
            return targets;
        }

        private static async Task RunTranslation(TranslationJob job)
        {
            try
            {
                using (Store.UseGameDir(job.GameDir))
                {
                    // There used to be an invisible 100-name limit here. Translate every
                    // eligible mod, with bounded concurrency so large instances don't take
                    // several minutes per network timeout and the UI remains responsive.
                    int next = -1;
                    async Task TranslateNext()
                    {
                        while (true)
                        {
                            job.Cancel.Token.ThrowIfCancellationRequested();
                            int index = Interlocked.Increment(ref next);
                            if (index >= job.Targets.Count) return;
                            TranslationTarget target = job.Targets[index];
                            string candidate = null;
                            try
                            {
                                candidate = await Geode.Core.Translate.TryNameCandidateAsync(target.Name, job.Cancel.Token).ConfigureAwait(false);
                                // If the name-specific provider has no usable alias, fall back to
                                // the launcher's general translation pipeline. It is still only a
                                // preview candidate; users confirm every filename change below.
                                if (string.IsNullOrWhiteSpace(candidate) || !Geode.Core.Translate.HasChinese(candidate))
                                {
                                    job.Cancel.Token.ThrowIfCancellationRequested();
                                    string direct = await Task.Run(() => Geode.Core.Translate.ToChinese(target.Name), job.Cancel.Token).ConfigureAwait(false);
                                    if (!string.IsNullOrWhiteSpace(direct) && Geode.Core.Translate.HasChinese(direct))
                                        candidate = direct;
                                }
                            }
                            finally
                            {
                                lock (Gate)
                                {
                                    if (!string.IsNullOrWhiteSpace(candidate) && Geode.Core.Translate.HasChinese(candidate))
                                    {
                                        string key = IdentityKey(target.ModId, target.Name);
                                        CandidateCache[key] = candidate;
                                        SaveCandidatesLocked();
                                        job.Translated++;
                                    }
                                    job.Done++;
                                }
                            }
                        }
                    }
                    int workerCount = Math.Min(3, job.Targets.Count);
                    await Task.WhenAll(Enumerable.Range(0, workerCount).Select(_ => TranslateNext())).ConfigureAwait(false);
                }
                lock (Gate) job.State = "complete";
            }
            catch (OperationCanceledException) { lock (Gate) job.State = "cancelled"; }
            catch (Exception ex) { lock (Gate) { job.State = "error"; job.Error = ex.Message; } }
        }

        internal static object TranslationStatus(Dictionary<string, object> body)
        {
            string id = Read(body, "jobId");
            lock (Gate)
            {
                TranslationJob job;
                if (!Jobs.TryGetValue(id, out job)) return new { state = "missing", done = 0, total = 0, translated = 0, message = "翻译任务已过期，请重新开始" };
                return new { state = job.State, done = job.Done, total = job.Targets.Count, translated = job.Translated,
                    missingMetadataNames = job.MissingMetadataNames, message = job.Error, cancelRequested = job.Cancel.IsCancellationRequested };
            }
        }

        internal static object CancelTranslation(Dictionary<string, object> body)
        {
            string id = Read(body, "jobId");
            lock (Gate)
            {
                TranslationJob job;
                if (!Jobs.TryGetValue(id, out job) || job.State != "running") return new { cancelled = false };
                job.Cancel.Cancel();
                return new { cancelled = true };
            }
        }

        internal static object Preview(Dictionary<string, object> body)
        {
            string id = Read(body, "id");
            if (string.IsNullOrWhiteSpace(id)) throw new InvalidOperationException("请先选择游戏实例");
            ModUpdates.ProtectMutation();
            string modsDir = ResolveModsDir(id);
            if (!Directory.Exists(modsDir)) throw new DirectoryNotFoundException("此实例还没有 mods 文件夹");
            var plan = new RenamePlan { Id = id, GameDir = Store.McDir, ModsDir = modsDir, CreatedUtc = DateTime.UtcNow };
            var occupied = new HashSet<string>(Directory.GetFiles(modsDir).Select(Path.GetFileName)
                .Concat(Directory.GetDirectories(modsDir).Select(Path.GetFileName)), StringComparer.OrdinalIgnoreCase);
            var planned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in ListModItems(id))
            {
                string file = Field(item, "fileName"), chinese = Field(item, "nameChinese");
                bool machineCandidate = false;
                if (!IsModJar(file)) continue;
                if (IsChinesePrefixed(file)) { plan.Skipped.Add(new { fileName = file, reason = "已有中文前缀" }); continue; }
                if (string.IsNullOrWhiteSpace(chinese))
                {
                    chinese = CachedCandidate(Field(item, "modId"), Field(item, "modNameEnglish"));
                    if (!string.IsNullOrWhiteSpace(chinese))
                    {
                        try { ValidateChineseName(chinese); machineCandidate = true; }
                        catch { chinese = ""; }
                    }
                }
                if (string.IsNullOrWhiteSpace(chinese)) { plan.Skipped.Add(new { fileName = file, reason = "没有可用译名" }); continue; }
                string safe = SafePrefix(chinese);
                if (safe.Length == 0) { plan.Skipped.Add(new { fileName = file, reason = "译名无法用于文件名" }); continue; }
                string target = "[" + safe + "]" + file;
                if (occupied.Contains(target) || !planned.Add(target))
                { plan.Skipped.Add(new { fileName = file, reason = "目标文件已存在，避免覆盖" }); continue; }
                string sourcePath = SafeChild(modsDir, file), targetPath = SafeChild(modsDir, target);
                if (!File.Exists(sourcePath)) { plan.Skipped.Add(new { fileName = file, reason = "文件已不存在" }); continue; }
                var info = new FileInfo(sourcePath);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                { plan.Skipped.Add(new { fileName = file, reason = "跳过重定向文件" }); continue; }
                plan.Changes.Add(new RenameChange { Source = file, Destination = target, Length = info.Length, LastWriteTicks = info.LastWriteTimeUtc.Ticks, MachineCandidate = machineCandidate });
            }
            string token = Guid.NewGuid().ToString("N");
            lock (Gate)
            {
                Plans[token] = plan;
                foreach (var expired in Plans.Where(x => DateTime.UtcNow - x.Value.CreatedUtc > TimeSpan.FromMinutes(10)).Select(x => x.Key).ToList()) Plans.Remove(expired);
            }
            var preview = plan.Changes.Select(x => (object)new { original = x.Source, renamed = x.Destination, machineCandidate = x.MachineCandidate }).ToList();
            int machineCandidateCount = plan.Changes.Count(x => x.MachineCandidate);
            return new { previewId = token, id, path = modsDir, changes = preview, skipped = plan.Skipped, changeCount = plan.Changes.Count,
                skippedCount = plan.Skipped.Count, machineCandidateCount, requiresConfirmation = plan.Changes.Count > 0,
                warning = "仅改名，不修改 JAR 内容；游戏运行时禁止应用。" };
        }

        internal static object Apply(Dictionary<string, object> body)
        {
            string token = Read(body, "previewId");
            RenamePlan plan;
            lock (Gate) if (!Plans.TryGetValue(token, out plan)) throw new InvalidOperationException("改名预览已失效，请重新生成预览");
            ValidatePlanContext(plan);
            EnsureNotRunning(plan.Id, plan.GameDir);
            var moved = new List<Tuple<string, string>>();
            try
            {
                foreach (var change in plan.Changes)
                {
                    string source = SafeChild(plan.ModsDir, change.Source), target = SafeChild(plan.ModsDir, change.Destination);
                    if (!File.Exists(source)) throw new IOException("文件已不存在，未继续改名：「" + change.Source + "」");
                    var info = new FileInfo(source);
                    if (info.Length != change.Length || info.LastWriteTimeUtc.Ticks != change.LastWriteTicks)
                        throw new IOException("预览后文件内容或时间已变化，请重新生成预览：「" + change.Source + "」");
                    if (File.Exists(target) || Directory.Exists(target)) throw new IOException("目标文件已出现，未覆盖：「" + change.Destination + "」");
                }
                foreach (var change in plan.Changes)
                {
                    string source = SafeChild(plan.ModsDir, change.Source), target = SafeChild(plan.ModsDir, change.Destination);
                    File.Move(source, target);
                    moved.Add(Tuple.Create(source, target));
                }
                string mappingKey = MappingKey(plan.Id, plan.GameDir, GameContent.GetGameRoot(plan.Id));
                var records = plan.Changes.Select(change =>
                {
                    string renamedPath = SafeChild(plan.ModsDir, change.Destination);
                    return new RenameRecord { Original = change.Source, Renamed = change.Destination, Length = new FileInfo(renamedPath).Length, Sha256 = Sha256(renamedPath) };
                }).ToList();
                lock (Gate)
                {
                    List<RenameRecord> previous;
                    RenameMappings.TryGetValue(mappingKey, out previous);
                    var merged = previous == null ? new List<RenameRecord>() : previous.ToList();
                    foreach (var row in records)
                    {
                        merged.RemoveAll(x => string.Equals(x.Original, row.Original, StringComparison.OrdinalIgnoreCase));
                        merged.Add(row);
                    }
                    RenameMappings[mappingKey] = merged;
                    try { SaveStateLocked(); }
                    catch
                    {
                        if (previous == null) RenameMappings.Remove(mappingKey); else RenameMappings[mappingKey] = previous;
                        throw;
                    }
                }
                lock (Gate) Plans.Remove(token);
                return new { ok = true, renamed = moved.Count, skipped = plan.Skipped, undoable = records.Count };
            }
            catch (Exception ex)
            {
                var rollbackErrors = RollbackMoves(moved);
                throw new IOException("批量改名失败，已尝试回滚已改名文件。" + (rollbackErrors.Count > 0 ? "回滚异常：「" + string.Join("；", rollbackErrors) + "」。" : "") + FriendlyFileError(ex), ex);
            }
        }

        internal static object Undo(Dictionary<string, object> body)
        {
            string id = Read(body, "id");
            if (string.IsNullOrWhiteSpace(id)) throw new InvalidOperationException("请先选择游戏实例");
            ModUpdates.ProtectMutation();
            string modsDir = ResolveModsDir(id), gameDir = Store.McDir;
            EnsureNotRunning(id, gameDir);
            string mappingKey = MappingKey(id, gameDir, GameContent.GetGameRoot(id));
            EnsureLoaded();
            List<RenameRecord> records;
            lock (Gate) RenameMappings.TryGetValue(mappingKey, out records);
            if (records == null || records.Count == 0) return new { ok = true, restored = 0, skipped = new object[0], message = "没有可恢复的文件名" };
            var moves = new List<Tuple<string, string>>();
            var skipped = new List<object>();
            var remaining = new List<RenameRecord>();
            foreach (var record in records)
            {
                string current = SafeChild(modsDir, record.Renamed), original = SafeChild(modsDir, record.Original);
                if (!File.Exists(current)) { skipped.Add(new { fileName = record.Renamed, reason = "文件已不存在" }); continue; }
                if (File.Exists(original) || Directory.Exists(original)) { skipped.Add(new { fileName = record.Renamed, reason = "原始文件名已被占用" }); remaining.Add(record); continue; }
                var info = new FileInfo(current);
                if (info.Length != record.Length || !string.Equals(Sha256(current), record.Sha256, StringComparison.OrdinalIgnoreCase))
                { skipped.Add(new { fileName = record.Renamed, reason = "文件内容已变化，为保护文件不撤销" }); remaining.Add(record); continue; }
                moves.Add(Tuple.Create(current, original));
            }
            var completed = new List<Tuple<string, string>>();
            try
            {
                foreach (var move in moves)
                {
                    if (File.Exists(move.Item2) || Directory.Exists(move.Item2)) throw new IOException("恢复目标被占用：「" + Path.GetFileName(move.Item2) + "」");
                    File.Move(move.Item1, move.Item2);
                    completed.Add(move);
                }
                lock (Gate)
                {
                    var previous = records;
                    if (remaining.Count == 0) RenameMappings.Remove(mappingKey); else RenameMappings[mappingKey] = remaining;
                    try { SaveStateLocked(); }
                    catch { RenameMappings[mappingKey] = previous; throw; }
                }
                return new { ok = true, restored = completed.Count, skipped, remaining = remaining.Count };
            }
            catch (Exception ex)
            {
                var rollbackErrors = RollbackMoves(completed);
                throw new IOException("恢复原始文件名失败，已尝试恢复已处理文件。" + (rollbackErrors.Count > 0 ? "回滚异常：「" + string.Join("；", rollbackErrors) + "」。" : "") + FriendlyFileError(ex), ex);
            }
        }

        private static string FriendlyFileError(Exception ex)
        {
            if (ex is UnauthorizedAccessException) return "没有文件夹写入权限，请检查文件夹权限或关闭安全软件后重试。";
            var io = ex as IOException;
            if (io != null)
            {
                int win32 = io.HResult & 0xFFFF;
                if (win32 == 32 || win32 == 33 || io.Message.IndexOf("另一个进程", StringComparison.OrdinalIgnoreCase) >= 0
                    || io.Message.IndexOf("being used by another process", StringComparison.OrdinalIgnoreCase) >= 0)
                    return "文件正在被游戏、杀毒软件或其他进程占用，请关闭占用程序后重试。";
                if (win32 == 5) return "没有文件夹写入权限，请检查文件夹权限或关闭安全软件后重试。";
            }
            return ex.Message;
        }

        private static List<Dictionary<string, object>> ListModItems(string id)
        {
            var result = Json.Obj(GameContent.List(id, "mods"));
            var list = Json.Arr(result != null && result.ContainsKey("items") ? result["items"] : null);
            return list.Select(Json.Obj).Where(x => x != null).ToList();
        }

        private static Dictionary<string, object> FindMod(string id, string fileName)
        {
            if (!IsSafeBaseName(fileName)) throw new InvalidOperationException("无效的模组文件名");
            var result = ListModItems(id).FirstOrDefault(x => string.Equals(Field(x, "fileName"), fileName, StringComparison.OrdinalIgnoreCase));
            if (result == null) throw new FileNotFoundException("找不到这个模组文件，请刷新后重试", fileName);
            return result;
        }

        private static string ResolveModsDir(string id)
        {
            bool installed = false;
            foreach (var item in Store.ListInstalled(Store.LoadSettings()))
            {
                object rawId;
                if (item != null && item.TryGetValue("id", out rawId)
                    && string.Equals(rawId as string ?? Convert.ToString(rawId), id, StringComparison.OrdinalIgnoreCase))
                { installed = true; break; }
            }
            if (!installed)
                throw new InvalidOperationException("当前游戏实例不存在或未安装");
            string root = Path.GetFullPath(GameContent.GetGameRoot(id));
            string mods = Path.GetFullPath(Path.Combine(root, "mods"));
            string prefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!mods.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("模组目录路径越界");
            if (Directory.Exists(root) && (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("实例目录是重定向目录，已拒绝操作");
            if (Directory.Exists(mods) && (File.GetAttributes(mods) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("mods 目录是重定向目录，已拒绝操作");
            return mods;
        }

        private static void ValidatePlanContext(RenamePlan plan)
        {
            if (plan == null || !string.Equals(Path.GetFullPath(plan.GameDir), Path.GetFullPath(Store.McDir), StringComparison.OrdinalIgnoreCase)
                || !string.Equals(Path.GetFullPath(plan.ModsDir), ResolveModsDir(plan.Id), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("游戏目录已变化，请重新生成改名预览");
        }

        private static void EnsureNotRunning(string id, string gameDir)
        {
            if (Launcher.IsRunning(id, gameDir)) throw new InvalidOperationException("游戏实例正在运行，请退出游戏后再应用或恢复模组文件名");
        }

        private static string SafeChild(string modsDir, string fileName)
        {
            if (!IsSafeBaseName(fileName)) throw new InvalidOperationException("发现无效模组文件名，操作已取消");
            string root = Path.GetFullPath(modsDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string full = Path.GetFullPath(Path.Combine(modsDir, fileName));
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("模组文件路径越界，操作已取消");
            return full;
        }

        private static bool IsSafeBaseName(string name)
        {
            return !string.IsNullOrWhiteSpace(name) && !Path.IsPathRooted(name)
                && name != "." && name != ".." && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
                && name.IndexOf('/') < 0 && name.IndexOf('\\') < 0;
        }

        private static bool IsModJar(string name)
        {
            return name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".jar.pel", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsChinesePrefixed(string fileName)
        {
            if (string.IsNullOrEmpty(fileName) || fileName[0] != '[') return false;
            int close = fileName.IndexOf(']', 1);
            if (close <= 1 || close > 80) return false;
            for (int i = 1; i < close; i++) if (Geode.Core.Translate.HasChinese(fileName[i].ToString())) return true;
            return false;
        }

        private static string SafePrefix(string value)
        {
            string result = (value ?? "").Trim();
            foreach (char c in Path.GetInvalidFileNameChars()) result = result.Replace(c, ' ');
            result = result.Replace('[', ' ').Replace(']', ' ').Trim();
            return result.Length > 40 ? result.Substring(0, 40).Trim() : result;
        }

        private static List<string> RollbackMoves(List<Tuple<string, string>> moves)
        {
            var errors = new List<string>();
            for (int i = moves.Count - 1; i >= 0; i--)
            {
                try
                {
                    var move = moves[i];
                    if (File.Exists(move.Item2) && !File.Exists(move.Item1)) File.Move(move.Item2, move.Item1);
                }
                catch (Exception ex) { errors.Add(Path.GetFileName(moves[i].Item2) + "：" + ex.Message); }
            }
            return errors;
        }

        private static string Sha256(string path)
        {
            using (var sha = SHA256.Create())
            using (var stream = File.OpenRead(path))
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }

        private static string IdentityKey(string modId, string realName)
        {
            string id = NormalizeIdentity(modId);
            if (id.Length > 0) return "id:" + id;
            string name = NormalizeIdentity(realName);
            return name.Length == 0 ? "" : "name:" + name;
        }

        private static string NormalizeIdentity(string value)
        {
            return new string((value ?? "").Trim().ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
        }

        private static string MappingKey(string id, string gameDir, string gameRoot)
        {
            return Path.GetFullPath(gameDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToLowerInvariant()
                + "|" + Path.GetFullPath(gameRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToLowerInvariant()
                + "|" + (id ?? "").ToLowerInvariant();
        }

        private static string Read(Dictionary<string, object> body, string key)
        {
            return Json.Str(body != null && body.ContainsKey(key) ? body[key] : null, "");
        }

        private static string Field(Dictionary<string, object> item, string key, string fallback = "")
        {
            return Json.Str(item != null && item.ContainsKey(key) ? item[key] : null, fallback);
        }

        private static void EnsureLoaded()
        {
            lock (Gate)
            {
                if (Loaded) return;
                Loaded = true;
                try
                {
                    if (File.Exists(StatePath))
                    {
                        var root = Json.Obj(Json.Parse(File.ReadAllText(StatePath, Encoding.UTF8)));
                        var overrides = root != null && root.ContainsKey("overrides") ? Json.Obj(root["overrides"]) : null;
                        if (overrides != null) foreach (var pair in overrides) Overrides[pair.Key] = Json.Str(pair.Value, "");
                        var maps = root != null && root.ContainsKey("mappings") ? Json.Obj(root["mappings"]) : null;
                        if (maps != null)
                        foreach (var pair in maps)
                        {
                            var rows = new List<RenameRecord>();
                            foreach (object raw in Json.Arr(pair.Value))
                            {
                                var row = Json.Obj(raw); if (row == null) continue;
                                string original = Field(row, "original"), renamed = Field(row, "renamed");
                                if (!IsSafeBaseName(original) || !IsSafeBaseName(renamed)) continue;
                                rows.Add(new RenameRecord { Original = original, Renamed = renamed, Sha256 = Field(row, "sha256"), Length = Convert.ToInt64(row.ContainsKey("length") ? row["length"] : 0) });
                            }
                            if (rows.Count > 0) RenameMappings[pair.Key] = rows;
                        }
                    }
                }
                catch (Exception ex) { Geode.Core.Log.Warn("读取模组名称设置失败：" + ex.Message); }
                try
                {
                    if (File.Exists(CandidatePath))
                    {
                        var root = Json.Obj(Json.Parse(File.ReadAllText(CandidatePath, Encoding.UTF8)));
                        if (root != null) foreach (var pair in root) CandidateCache[pair.Key] = Json.Str(pair.Value, "");
                    }
                }
                catch (Exception ex) { Geode.Core.Log.Warn("读取模组机器翻译候选缓存失败：" + ex.Message); }
            }
        }

        private static void SaveStateLocked()
        {
            var mappings = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in RenameMappings)
                mappings[pair.Key] = pair.Value.Select(row => (object)new Dictionary<string, object>
                {
                    { "original", row.Original }, { "renamed", row.Renamed }, { "sha256", row.Sha256 }, { "length", row.Length },
                }).ToArray();
            SaveJson(StatePath, new Dictionary<string, object> { { "overrides", new Dictionary<string, object>(Overrides.ToDictionary(x => x.Key, x => (object)x.Value), StringComparer.OrdinalIgnoreCase) }, { "mappings", mappings } });
        }

        private static void SaveCandidatesLocked()
        {
            SaveJson(CandidatePath, CandidateCache.ToDictionary(x => x.Key, x => (object)x.Value, StringComparer.OrdinalIgnoreCase));
        }

        private static void SaveJson(string path, object data)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(temp, Json.Stringify(data), new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(temp, path, null); else File.Move(temp, path);
            }
            finally { try { if (File.Exists(temp)) File.Delete(temp); } catch { } }
        }

        private static void PruneJobsLocked()
        {
            foreach (string key in Jobs.Where(x => x.Value.State != "running" && DateTime.UtcNow - x.Value.CreatedUtc > TimeSpan.FromHours(2))
                .Select(x => x.Key).ToList()) Jobs.Remove(key);
            while (Jobs.Count > 24)
            {
                var old = Jobs.Values.Where(x => x.State != "running").OrderBy(x => x.CreatedUtc).FirstOrDefault();
                if (old == null) break;
                Jobs.Remove(old.Id);
            }
        }
    }
}
