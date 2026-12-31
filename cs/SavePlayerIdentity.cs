using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Geode.Core;
using CoreJson = Geode.Core.Json;

namespace Pel
{
    internal static class SavePlayerIdentity
    {
        private const string BackupFolder = ".pel-player-identity";
        private static readonly string[] PlayerFolders = { "playerdata", "stats", "advancements", "players/data", "players/stats", "players/advancements" };
        private static readonly Regex PlayerFile = new Regex(@"\A([0-9a-f-]{32,36})(\.dat(?:_old)?|\.json)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex TxId = new Regex(@"\A[0-9a-f]{32}\z", RegexOptions.CultureInvariant);
        private sealed class Asset
        {
            internal string Uuid, Relative, Folder, Extension;
            internal long Size;
        }
        private sealed class Change
        {
            internal string Relative, BeforeHash, AfterHash;
            internal byte[] Before, After;
        }
        private sealed class Level
        {
            internal string Relative, Uuid, Prefix;
            internal byte[] Bytes;
            internal bool Reference, Unknown;
            internal PlayerNbtIdentity Nbt;
        }

        // Never follow junctions/symlinks, including in parents or backup paths.
        internal static string CheckedPath(string path)
        {
            string full = Path.GetFullPath(path);
            for (string part = full; part != null; part = Path.GetDirectoryName(part))
            {
                FileAttributes flags;
                try { flags = File.GetAttributes(U.IoPath(part)); }
                catch (FileNotFoundException) { continue; }
                catch (DirectoryNotFoundException) { continue; }
                if ((flags & FileAttributes.ReparsePoint) != 0) throw new IOException("不能在链接或重解析点上操作存档");
            }
            return full;
        }

        private static string At(string root, string path) => CheckedPath(Path.Combine(root, path));
    private static bool FileExists(string path) => File.Exists(U.IoPath(path));
    private static bool DirectoryExists(string path) => Directory.Exists(U.IoPath(path));
        private static InvalidOperationException Conflict(string path) => new InvalidOperationException("目标冲突，不会覆盖：" + path);
        private static byte[] Read(string root, string relative, bool required = false)
        {
            string path = At(root, relative);
            FileStream stream;
            try { stream = new FileStream(U.IoPath(path), FileMode.Open, FileAccess.Read, FileShare.Read); }
            catch (FileNotFoundException) when (!required) { return null; }
            catch (DirectoryNotFoundException) when (!required) { return null; }
            using (stream)
            {
                if (stream.Length > PlayerNbtIdentity.Limit) throw new IOException("文件太大：" + relative);
                var bytes = new byte[(int)stream.Length];
                int offset = 0, n;
                while (offset < bytes.Length && (n = stream.Read(bytes, offset, bytes.Length - offset)) > 0) offset += n;
                if (offset != bytes.Length) throw new IOException("文件读取不完整：" + relative);
                return bytes;
            }
        }

        private static string Hash(byte[] data)
        {
            if (data == null) return "";
            using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "");
        }

        private static Level LoadLevel(string world, string relative, bool required)
        {
            var bytes = Read(world, relative, required);
            if (bytes == null) return null;
            var nbt = new PlayerNbtIdentity(bytes);
            bool reference = nbt.Has("Data/singleplayer_uuid");
            bool player = nbt.Has("Data/Player");
            if (reference && player) throw new InvalidDataException("单人主玩家结构不明确：" + relative);
            string prefix = reference ? "Data/" : "Data/Player/";
            string uuid = nbt.Uuid(prefix, reference);
            return new Level { Relative = relative, Nbt = nbt, Prefix = prefix, Bytes = bytes, Reference = reference,
                Uuid = uuid, Unknown = (player || reference) && uuid == null };
        }

        private static bool NewLayout(Level level)
        {
            int version = level.Nbt.DataVersion;
            if (version >= 4786 && version <= 4790) return true; // 26.1 releases
            if (version >= 169 && version <= 4671) return false; // pre-26.1 release layout
            throw new InvalidOperationException("该世界 DataVersion 暂不支持玩家迁移：" + version);
        }

        private static IEnumerable<Asset> Assets(string world)
        {
            foreach (string folder in PlayerFolders)
            {
                string dir = At(world, folder);
                if (FileExists(dir)) throw Conflict(folder);
                if (!DirectoryExists(dir)) continue;
                foreach (string entry in Directory.EnumerateFileSystemEntries(U.IoPath(dir)).Take(20001))
                {
                    var match = PlayerFile.Match(Path.GetFileName(entry));
                    if (!match.Success) continue;
                    string uuid = OfflineIdentity.Normalize(match.Groups[1].Value);
                    string ext = match.Groups[2].Value.ToLowerInvariant();
                    if (uuid == null || (folder == "playerdata" || folder == "players/data") != (ext != ".json")) continue;
                    string path = At(dir, Path.GetFileName(entry));
                    if (DirectoryExists(path)) throw Conflict(folder + "/" + Path.GetFileName(entry));
                    yield return new Asset { Uuid = uuid, Folder = folder, Relative = folder + "/" + Path.GetFileName(entry),
                        Extension = ext, Size = new FileInfo(U.IoPath(path)).Length };
                }
                // Fail closed rather than silently omitting possible conflicts.
                if (Directory.EnumerateFileSystemEntries(U.IoPath(dir)).Skip(20000).Any()) throw new IOException("玩家数据文件过多");
            }
        }

        private static bool IsNew(string folder) => folder.StartsWith("players/", StringComparison.Ordinal);

        private static long Modified(string world, string relative)
            => new DateTimeOffset(File.GetLastWriteTimeUtc(U.IoPath(At(world, relative)))).ToUnixTimeMilliseconds();

        private static double? PlayTicks(string world, IEnumerable<Asset> assets)
        {
            foreach (var file in assets.Where(a => (a.Folder == "stats" || a.Folder == "players/stats") && a.Size <= 2 * 1024 * 1024))
            {
                try
                {
                    var stats = Json.Parse(Encoding.UTF8.GetString(Read(world, file.Relative, true)));
                    object ticks = Json.Pick(stats, "stats", "minecraft:custom", "minecraft:play_time") ??
                        Json.Pick(stats, "stats", "minecraft:custom", "minecraft:play_one_minute") ?? Json.Pick(stats, "stat.playOneMinute");
                    double n = Json.Num(ticks, -1);
                    if (n >= 0 && !double.IsInfinity(n)) return n;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException || ex is ArgumentException) { }
            }
            return null;
        }

        private static object PreviewPlayer(string world, string uuid, List<Asset> files, Level primary, Level previous, bool brief)
        {
            PlayerNbtIdentity nbt = null;
            string relative = null, prefix = "", issue = null;
            bool previousCopy = false;
            if (primary.Uuid == uuid && !primary.Reference)
            {
                nbt = primary.Nbt; relative = primary.Relative; prefix = primary.Prefix;
            }
            else
            {
                var asset = files.Where(a => a.Extension != ".json")
                    .OrderBy(a => a.Extension == ".dat_old")
                    .ThenByDescending(a => IsNew(a.Folder) == (primary.Nbt.DataVersion >= 4786))
                    .ThenBy(a => a.Relative, StringComparer.Ordinal).FirstOrDefault();
                if (asset != null)
                {
                    relative = asset.Relative;
                    previousCopy = asset.Extension == ".dat_old";
                    try
                    {
                        if (brief && asset.Size > 2 * 1024 * 1024) return null;
                        nbt = new PlayerNbtIdentity(Read(world, relative, true));
                        var embedded = nbt.Uuid("");
                        if (embedded != null && embedded != uuid)
                        {
                            nbt = null; issue = "存档中的玩家身份和文件记录不一致";
                        }
                    }
                    catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException)
                    { nbt = null; issue = "无法读取这份玩家数据"; }
                }
                else if (previous?.Uuid == uuid && !previous.Reference)
                {
                    nbt = previous.Nbt; relative = previous.Relative; prefix = previous.Prefix; previousCopy = true;
                }
            }
            long? modified = relative != null ? (long?)Modified(world, relative) :
                files.Select(a => (long?)Modified(world, a.Relative)).DefaultIfEmpty().Max();
            return new { data = nbt?.Preview(prefix), lastModified = modified, playTicks = PlayTicks(world, files),
                previousCopy, issue, snapshot = relative };
        }

        internal static object Scan(string world)
        {
            var primary = LoadLevel(world, "level.dat", true);
            var previous = LoadLevel(world, "level.dat_old", false);
            var assets = Assets(world).ToList();
            var byPlayer = assets.GroupBy(a => a.Uuid).ToDictionary(g => g.Key, g => g.ToList());
            var players = byPlayer.Keys.Concat(new[] { primary.Uuid, previous?.Uuid })
                .Where(u => u != null).Distinct().OrderByDescending(u => u == primary.Uuid).ThenBy(u => u, StringComparer.Ordinal).ToArray();
            return new
            {
                dataVersion = primary.Nbt.DataVersion, host = primary.Uuid, hostUnknown = primary.Unknown,
                players = players.Select((uuid, i) =>
                {
                    var files = byPlayer.TryGetValue(uuid, out var found) ? found : new List<Asset>();
                    var tech = files.Select(a => new { path = a.Relative, bytes = a.Size }).ToList();
                    if (primary.Uuid == uuid) tech.Add(new { path = primary.Relative, bytes = (long)primary.Bytes.Length });
                    if (previous?.Uuid == uuid) tech.Add(new { path = previous.Relative, bytes = (long)previous.Bytes.Length });
                    return new { uuid, files = tech.ToArray(), host = uuid == primary.Uuid, previousHost = uuid == previous?.Uuid,
                        profile = i < 24 ? PreviewPlayer(world, uuid, files, primary, previous, true) : null };
                }).ToArray(),
                backups = Backups(world)
            };
        }

        internal static object Inspect(string world, string uuid)
        {
            var primary = LoadLevel(world, "level.dat", true);
            var previous = LoadLevel(world, "level.dat_old", false);
            var files = Assets(world).Where(a => a.Uuid == uuid).ToList();
            if (uuid == null || (files.Count == 0 && primary.Uuid != uuid && previous?.Uuid != uuid))
                throw new InvalidOperationException("没有找到所选玩家数据");
            return PreviewPlayer(world, uuid, files, primary, previous, false);
        }

        private static List<Change> Plan(string world, string source, string target, out List<object> preview, out string revision)
        {
            if (source == null || target == null || source == target) throw new InvalidOperationException("请选择不同的有效源 UUID 与目标 UUID");
            var level = LoadLevel(world, "level.dat", true);
            bool modern = NewLayout(level);
            var old = LoadLevel(world, "level.dat_old", false);
            var assets = Assets(world).ToList();
            if (DirectoryExists(At(world, "players/data")) && !modern || level.Reference && !modern || level.Nbt.Has("Data/Player") && modern)
                throw new InvalidOperationException("世界版本与玩家存储结构不一致");
            if (assets.Any(a => a.Uuid == target)) throw Conflict(assets.First(a => a.Uuid == target).Relative);
            if (assets.Any(a => a.Uuid == source && IsNew(a.Folder) != modern))
                throw new InvalidOperationException("源 UUID 在非当前版本的玩家目录中也有记录，不能自动迁移");
            var changes = new List<Change>();
            preview = new List<object>();
            var files = assets.Where(a => a.Uuid == source).OrderBy(a => a.Relative, StringComparer.Ordinal).ToList();
            if (files.GroupBy(a => a.Folder + a.Extension).Any(g => g.Count() > 1))
                throw new InvalidOperationException("同一类别存在多份源 UUID 数据，不能自动合并");
            foreach (var a in files)
            {
                string dst = a.Folder + "/" + target + a.Extension;
                if (FileExists(At(world, dst)) || DirectoryExists(At(world, dst))) throw Conflict(dst);
                byte[] before = Read(world, a.Relative, true);
                byte[] after = before;
                int? slots = null, ender = null;
                if (a.Extension != ".json")
                {
                    var nbt = new PlayerNbtIdentity(before);
                    string embedded = nbt.Uuid("");
                    if (embedded != null && embedded != source) throw new InvalidOperationException("文件内 UUID 与源文件名不一致：" + a.Relative);
                    if (embedded != null) after = nbt.WithUuid("", false, target);
                    slots = nbt.Slots("Inventory"); ender = nbt.Slots("EnderItems");
                }
                changes.Add(Make(dst, null, after));
                changes.Add(Make(a.Relative, before, null));
                preview.Add(new { path = a.Relative, destination = dst, bytes = before.Length, inventory = slots, ender });
            }
            foreach (var l in new[] { level, old }.Where(l => l != null))
            {
                if (l.Unknown) throw new InvalidOperationException("单人主玩家 UUID 未知，不能猜测：" + l.Relative);
                if (l.Uuid == target) throw Conflict(l.Relative + " 单人主玩家");
                if (l.Uuid != source) continue;
                if (l.Reference && !files.Any(a => a.Folder == "players/data" && a.Extension == ".dat"))
                    throw new InvalidOperationException("单人主玩家引用的 players/data 文件缺失");
                changes.Add(Make(l.Relative, l.Bytes, l.Nbt.WithUuid(l.Prefix, l.Reference, target)));
                preview.Add(new { path = l.Relative, destination = l.Relative + "（单人主玩家 UUID）", bytes = l.Bytes.Length,
                    inventory = l.Nbt.Slots(l.Prefix + "Inventory"), ender = l.Nbt.Slots(l.Prefix + "EnderItems") });
            }
            if (changes.Count == 0) throw new InvalidOperationException("这个存档找不到源 UUID 的受支持数据");
            revision = Hash(Encoding.UTF8.GetBytes(Json.Stringify(new
            {
                world, source, target, level = Hash(level.Bytes), old = Hash(old?.Bytes),
                files = changes.Select(c => new { c.Relative, c.BeforeHash }).ToArray()
            })));
            return changes;
        }

        private static Change Make(string path, byte[] before, byte[] after) => new Change
            { Relative = path, Before = before, After = after, BeforeHash = Hash(before), AfterHash = Hash(after) };

        internal static object Preview(string world, string source, string target)
        {
            Plan(world, source, target, out var files, out string revision);
            return new { source, target, files, revision };
        }

        private static FileStream LockWorld(string world)
        {
            // Windows FileStream.Lock participates in Java NIO's byte-range lock.
            // Older saves use a timestamp instead, so also conservatively block
            // when any local Java executable is running.
            lock (Launcher.Running)
                if (Launcher.Running.Values.Any(g => g.ExitCode == null))
                    throw new InvalidOperationException("PEL 正在运行游戏，请先退出");
            foreach (var p in Process.GetProcesses())
                using (p)
                    if (p.ProcessName.StartsWith("java", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("检测到 Java 正在运行，请退出游戏、服务端或其他 Java 程序");
            FileStream stream = null;
            try
            {
                stream = new FileStream(U.IoPath(At(world, "session.lock")), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
                stream.Lock(0, long.MaxValue);
                return stream;
            }
            catch (IOException ex)
            {
                stream?.Dispose();
                throw new IOException("无法锁定所选世界（可能正在使用或缺少 session.lock）；未修改存档", ex);
            }
        }

        internal static object Commit(string world, string source, string target, string expected)
        {
            lock (Launcher.OptionsGate)
            using (LockWorld(world))
            {
                if (Backups(world).Any(b => CoreJson.Str(b, "status", "") == "pending"))
                    throw new InvalidOperationException("存在未收尾的迁移，请先从备份回滚");
                var plan = Plan(world, source, target, out _, out string revision);
                if (expected != revision) throw new InvalidOperationException("存档或目标发生变化，请重新预览");
                string tx = Guid.NewGuid().ToString("N");
                string backup = At(world, BackupFolder + "/" + tx);
                Directory.CreateDirectory(U.IoPath(backup));
                for (int i = 0; i < plan.Count; i++)
                    if (plan[i].Before != null)
                    {
                        WriteNew(At(backup, i + ".before"), plan[i].Before);
                        if (Hash(Read(backup, i + ".before", true)) != plan[i].BeforeHash)
                            throw new IOException("备份校验失败，未修改存档");
                    }
                WriteNew(At(backup, "journal.json"), Encoding.UTF8.GetBytes(Json.Stringify(new
                {
                    format = 1, source, target,
                    files = plan.Select(c => new { path = c.Relative, before = c.BeforeHash, after = c.AfterHash }).ToArray()
                })));
                // No world file has been touched before the backup and journal are durable.
                try
                {
                    CheckStates(world, plan, false);
                    foreach (var c in plan) Apply(world, c.Relative, c.BeforeHash, c.After);
                    WriteNew(At(backup, "complete"), new byte[] { 1 });
                }
                catch (Exception e)
                {
                    try { Restore(world, backup, plan); }
                    catch (Exception restore) { throw new IOException("自动恢复未完成，请保留备份并检查：" + backup + "；" + restore.Message, e); }
                    throw new IOException("迁移失败，已恢复原数据：" + e.Message, e);
                }
                return new { backup = tx };
            }
        }

        private static void WriteNew(string path, byte[] bytes)
        {
            using (var stream = new FileStream(U.IoPath(path), FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
            }
        }

        private static void Apply(string world, string relative, string expected, byte[] bytes)
        {
            string path = At(world, relative);
            if (Hash(Read(world, relative)) != expected) throw Conflict(relative);
            if (bytes == null) { File.Delete(U.IoPath(path)); return; }
            string tmp = At(Path.GetDirectoryName(path), ".pel-player-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                WriteNew(tmp, bytes);
                if (Hash(Read(world, relative)) != expected) throw Conflict(relative);
                if (expected == "") File.Move(U.IoPath(tmp), U.IoPath(path));
                else File.Replace(U.IoPath(tmp), U.IoPath(path), null);
            }
            finally { if (FileExists(tmp)) File.Delete(U.IoPath(tmp)); }
        }

        private static void CheckStates(string world, List<Change> plan, bool allowAfter)
        {
            foreach (var c in plan)
            {
                string hash = Hash(Read(world, c.Relative));
                if (hash != c.BeforeHash && (!allowAfter || hash != c.AfterHash)) throw Conflict(c.Relative);
            }
        }

        private static void Restore(string world, string backup, List<Change> plan)
        {
            CheckStates(world, plan, true);
            foreach (var c in plan.AsEnumerable().Reverse())
            {
                string actual = Hash(Read(world, c.Relative));
                if (actual != c.BeforeHash) Apply(world, c.Relative, c.AfterHash, c.Before);
            }
            WriteNew(At(backup, "restored"), new byte[] { 1 });
        }

        private static string Status(string backup) => FileExists(At(backup, "restored")) ? "restored" :
            FileExists(At(backup, "complete")) ? "complete" : "pending";

        private static Dictionary<string, object> ReadJournal(string dir)
        {
            var journal = Json.Obj(Json.Parse(Encoding.UTF8.GetString(Read(dir, "journal.json", true))));
            if (CoreJson.Str(journal, "format", "") != "1") throw new IOException("备份清单版本不支持");
            return journal;
        }

        private static List<Dictionary<string, object>> Backups(string world)
        {
            var list = new List<Dictionary<string, object>>();
            string folder = At(world, BackupFolder);
            if (!DirectoryExists(folder)) return list;
            foreach (string id in Directory.EnumerateDirectories(U.IoPath(folder)).Select(path => Path.GetFileName(path)).Where(id => TxId.IsMatch(id)))
            {
                string dir = At(folder, id);
                if (!FileExists(At(dir, "journal.json"))) continue;
                var j = ReadJournal(dir);
                list.Add(new Dictionary<string, object> { ["id"] = id, ["status"] = Status(dir),
                    ["source"] = CoreJson.Str(j, "source", ""), ["target"] = CoreJson.Str(j, "target", "") });
            }
            return list;
        }

        private static bool ValidJournalPath(string path, string source, string target)
        {
            if (path == "level.dat" || path == "level.dat_old") return true;
            int slash = path.LastIndexOf('/');
            if (slash < 0 || !PlayerFolders.Contains(path.Substring(0, slash))) return false;
            var match = PlayerFile.Match(path.Substring(slash + 1));
            if (!match.Success) return false;
            string uuid = OfflineIdentity.Normalize(match.Groups[1].Value);
            return uuid != null && (uuid == source || uuid == target);
        }

        internal static object Rollback(string world, string tx)
        {
            if (!TxId.IsMatch(tx ?? "")) throw new InvalidOperationException("无效的备份编号");
            lock (Launcher.OptionsGate)
            using (LockWorld(world))
            {
                string dir = At(world, BackupFolder + "/" + tx);
                if (Status(dir) == "restored") throw new InvalidOperationException("这份备份已回滚");
                var j = ReadJournal(dir);
                string source = OfflineIdentity.Normalize(CoreJson.Str(j, "source", "")), target = OfflineIdentity.Normalize(CoreJson.Str(j, "target", ""));
                var plan = new List<Change>();
                foreach (var row in Json.Arr(j["files"]))
                {
                    var obj = Json.Obj(row);
                    string path = CoreJson.Str(obj, "path", ""), before = CoreJson.Str(obj, "before", ""), after = CoreJson.Str(obj, "after", "");
                    if (!ValidJournalPath(path, source, target) || plan.Count >= 30 ||
                        plan.Any(c => String.Equals(c.Relative, path, StringComparison.OrdinalIgnoreCase)) ||
                        before == after || !Regex.IsMatch(before, @"\A(?:[A-F0-9]{64})?\z") || !Regex.IsMatch(after, @"\A(?:[A-F0-9]{64})?\z"))
                        throw new IOException("备份清单无效");
                    byte[] bytes = before == "" ? null : Read(dir, plan.Count + ".before", true);
                    if (Hash(bytes) != before) throw new IOException("备份文件校验失败：" + path);
                    plan.Add(new Change { Relative = path, Before = bytes, BeforeHash = before, AfterHash = after });
                }
                if (plan.Count == 0) throw new IOException("备份清单为空");
                Restore(world, dir, plan);
                return new { restored = true };
            }
        }
    }
}
