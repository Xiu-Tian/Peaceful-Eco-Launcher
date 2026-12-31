using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using Geode.Core;

namespace Pel
{
    // OptionsGate serializes the last filesystem check with process creation and mod commits.
    internal static partial class ModUpdates
    {
        private static string preparing;
        private static Timer recovery;
        private static int recovering;
        private static string Journal => Path.Combine(Store.AppDir, "pending-mods");
        private static string Key(string path)
        {
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(
                Path.GetFullPath(path).TrimEnd('\\').ToUpperInvariant()))).Replace("-", "").Substring(0, 32);
        }
        private static string FolderFor(string root) => Path.Combine(Journal, Key(root));
        private static bool Same(string a, string b) => !string.IsNullOrEmpty(a) && ConfigurationTargets.SameDirectory(a, b);

        // Persist process identity, including start time to guard against PID reuse after restart.
        internal static void Track(RunningGame game)
        {
            try
            {
                string folder = FolderFor(game.WorkingDir);
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, game.Pid + ".pid"),
                    game.Process.StartTime.ToUniversalTime().Ticks.ToString());
            }
            catch (Exception ex) { Log.Warn("记录游戏进程失败：" + ex.Message); }
        }

        private static bool InUse(string root, bool startingOnly = false)
        {
            lock (Launcher.Running)
                foreach (var game in Launcher.Running.Values)
                    if (Same(game.WorkingDir, root) && (!startingOnly || game.State != "running")) return true;
            // A reattached game has no readiness log. Do not assume scanning has finished.
            if (startingOnly)
            {
                lock (Launcher.Running)
                    if (Launcher.Running.Values.Any(g => Same(g.WorkingDir, root))) return false;
            }
            string folder = FolderFor(root);
            if (!Directory.Exists(folder)) return false;
            foreach (var path in Directory.GetFiles(folder, "*.pid"))
            {
                if (!int.TryParse(Path.GetFileNameWithoutExtension(path), out int pid)) continue;
                try
                {
                    using var process = Process.GetProcessById(pid);
                    if (!process.HasExited && process.StartTime.ToUniversalTime().Ticks.ToString() == File.ReadAllText(path))
                        return true;
                }
                catch (ArgumentException) { }
                catch { return true; }
                File.Delete(path);
            }
            return false;
        }

        internal static async System.Threading.Tasks.Task WaitForExit(string id, Action<InstallProgress> report)
        {
            string root = GameContent.GetGameRoot(id);
            bool reported = false;
            while (true)
            {
                Tasks.ThrowIfCancelled();
                lock (Launcher.OptionsGate)
                {
                    if (!Launcher.IsRunning(id) && !InUse(root))
                    {
                        if (!Same(root, GameContent.GetGameRoot(id))) throw new IOException("实例目录已变化，请重新操作");
                        Drain(root);
                        return;
                    }
                }
                if (!reported) report(new InstallProgress { Phase = "等待游戏退出" });
                reported = true;
                await System.Threading.Tasks.Task.Delay(1000, Tasks.Token).ConfigureAwait(false);
            }
        }

        internal static void PrepareLaunch(string root)
        {
            lock (Launcher.OptionsGate)
            {
                if (!InUse(root)) Drain(root);
                preparing = root;
            }
        }
        internal static void EndLaunch()
        {
            lock (Launcher.OptionsGate) preparing = null;
        }

        // Never wait while holding OptionsGate: the game needs it to reach process startup.
        internal static void EnterInstall(string root, Job job)
        {
            while (true)
            {
                job?.Pump();
                Monitor.Enter(Launcher.OptionsGate);
                try
                {
                    if (!Same(preparing, root) && !InUse(root, true)) return;
                }
                catch { Monitor.Exit(Launcher.OptionsGate); throw; }
                Monitor.Exit(Launcher.OptionsGate);
                Thread.Sleep(200);
            }
        }

        private sealed class Pending
        {
            public string Root, GameDir, Id, Action, Name, Hash, Stage, Mc, Loader;
            public List<Entry> Updates;
        }
        private static void Save(string path, Pending change)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temp = Path.Combine(Path.GetDirectoryName(path), Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                File.WriteAllText(temp, new JavaScriptSerializer().Serialize(change));
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        private static Pending Read(string path) => new JavaScriptSerializer().Deserialize<Pending>(File.ReadAllText(path));
        private static string ModPath(string root, string name)
        {
            if (string.IsNullOrWhiteSpace(name) || name != Path.GetFileName(name)
                || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || !System.Text.RegularExpressions.Regex.IsMatch(name, @"\.jar(\.pel|\.disabled)?\z",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                throw new IOException("无效的模组文件名：" + name);
            return Path.Combine(root, "mods", name);
        }
        private static string ToggleName(string name, bool enable) => enable
            ? Path.GetFileNameWithoutExtension(name) : name + ".pel";

        internal static bool ChangeFile(string id, string path, string action)
        {
            lock (Launcher.OptionsGate)
            {
                string root = Path.GetDirectoryName(Path.GetDirectoryName(path));
                string name = Path.GetFileName(path);
                if (!Same(root, GameContent.GetGameRoot(id)) || !Same(ModPath(root, name), path))
                    throw new IOException("模组路径已变化");
                EnsureDirectory(Path.GetDirectoryName(path));
                if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                    throw new IOException("仅支持普通模组文件");
                string record = Path.Combine(FolderFor(root), Key(path) + ".json");
                string update = Path.Combine(FolderFor(root), "update.json");
                if (File.Exists(update) && Read(update).Updates.Any(e => string.Equals(e.OldName, name, StringComparison.OrdinalIgnoreCase)))
                    throw new IOException("该模组已有更新等待游戏退出，暂时不能再次修改");
                bool noChange = action != "delete" && (action == "enable") == name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase);
                if (noChange) { if (File.Exists(record)) File.Delete(record); return false; }
                string target = action == "delete" ? null : ModPath(root, ToggleName(name, action == "enable"));
                if (target != null && (File.Exists(target) || Directory.Exists(target)))
                    throw new IOException("目标文件已存在：" + Path.GetFileName(target));
                if (Same(preparing, root) || InUse(root))
                {
                    Save(record, new Pending { Root = root, GameDir = Store.McDir, Id = id,
                        Name = name, Hash = U.FileSha1(path), Action = action });
                    return true;
                }
                if (File.Exists(record)) File.Delete(record);
                if (target == null) File.Delete(path);
                else File.Move(path, target);
                return false;
            }
        }

        internal static void ProjectPending(string root, List<object> items)
        {
            lock (Launcher.OptionsGate)
            {
                string folder = FolderFor(root);
                if (!Directory.Exists(folder)) return;
                var changes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (string path in Directory.GetFiles(folder, "*.json"))
                {
                    var change = Read(path);
                    if (change.Name != null) changes[change.Name] = change.Action;
                }
                items.RemoveAll(value =>
                {
                    var row = (Dictionary<string, object>)value;
                    if (!changes.TryGetValue(Json.Str(row["fileName"]), out string action)) return false;
                    row["pending"] = true;
                    row["disabled"] = action == "disable";
                    return action == "delete";
                });
            }
        }

        private static void QueueUpdate(Plan plan, List<Entry> selected, string stage)
        {
            string folder = FolderFor(plan.Root);
            string record = Path.Combine(folder, "update.json");
            if (File.Exists(record)) throw new IOException("已有模组更新等待游戏退出，请稍后再试");
            foreach (var e in selected)
            {
                if (File.Exists(Path.Combine(folder, Key(ModPath(plan.Root, e.OldName)) + ".json")))
                    throw new IOException("模组已有待执行的启停或删除操作：" + e.OldName);
                e.Metadata = null;
                e.Url = null;
            }
            Save(record, new Pending { Root = plan.Root, GameDir = plan.GameDir, Id = plan.Id,
                Action = "update", Updates = selected, Stage = Path.GetFileName(stage), Mc = plan.Mc, Loader = plan.Loader });
        }

        private static void Drain(string root)
        {
            string folder = FolderFor(root);
            if (!Directory.Exists(folder)) return;
            foreach (string path in Directory.GetFiles(folder, "*.json").OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
            {
                try { ApplyPending(root, path); }
                catch (Exception ex) when (ex is IOException || ex is InvalidOperationException || ex is ArgumentException)
                {
                    // Retain a rejected request for diagnosis, but never retry a stale delete against a new file.
                    string rejected = Path.ChangeExtension(path, Guid.NewGuid().ToString("N") + ".rejected");
                    File.Move(path, rejected);
                    Log.Warn("模组待办未应用：" + ex.Message);
                    throw;
                }
            }
        }

        private static void ApplyPending(string root, string path)
        {
            var change = Read(path);
            if (!Same(root, change.Root)) throw new IOException("待执行模组目录不匹配");
            var request = new Dictionary<string, object> { ["gameDir"] = change.GameDir };
            using (Store.UseGameDir(Store.ResolveRequestGameDir("", request)))
            {
                if (!Same(root, GameContent.GetGameRoot(change.Id))) throw new IOException("待执行模组的实例已变化");
                string mods = Path.Combine(root, "mods");
                EnsureDirectory(mods);
                if (change.Action == "update")
                {
                    var plan = Context(change.Id);
                    if (!Same(root, plan.Root) || plan.Mc != change.Mc || plan.Loader != change.Loader ||
                        !System.Text.RegularExpressions.Regex.IsMatch(change.Stage, @"^\.pel-update-[a-f0-9]{32}\z"))
                        throw new IOException("待执行更新的实例或加载器已变化");
                    string stage = Path.Combine(mods, change.Stage);
                    EnsureDirectory(stage);
                    foreach (var entry in change.Updates)
                    {
                        ModPath(root, entry.OldName);
                        ModPath(root, entry.NewName);
                        if ((File.GetAttributes(Path.Combine(stage, entry.NewName)) & FileAttributes.ReparsePoint) != 0)
                            throw new IOException("更新文件不能是链接");
                    }
                    Commit(plan, change.Updates, stage, Path.Combine(root, ".pel-mod-update-backups", Guid.NewGuid().ToString("N")));
                    File.Delete(path);
                    try { Directory.Delete(stage); } catch { }
                    return;
                }
                string source = ModPath(root, change.Name);
                if (File.Exists(source))
                {
                    if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0 ||
                        string.IsNullOrEmpty(change.Hash) || !U.FileSha1Matches(source, change.Hash))
                        throw new IOException("原模组已改变，未执行待办：" + change.Name);
                    if (change.Action == "delete") File.Delete(source);
                    else if (change.Action == "enable" || change.Action == "disable")
                        File.Move(source, ModPath(root, ToggleName(change.Name, change.Action == "enable")));
                    else throw new IOException("无效的模组待办");
                }
                File.Delete(path);
            }
        }

        internal static void StartRecovery()
        {
            recovery = new Timer(_ =>
            {
                if (Interlocked.Exchange(ref recovering, 1) != 0) return;
                try
                {
                    if (!Directory.Exists(Journal)) return;
                    foreach (var folder in Directory.GetDirectories(Journal))
                    {
                        lock (Launcher.OptionsGate)
                        {
                            string first = Directory.GetFiles(folder, "*.json").FirstOrDefault();
                            if (first == null) continue;
                            string root = Read(first).Root;
                            if (Same(folder, FolderFor(root)) && !Same(preparing, root) && !InUse(root)) Drain(root);
                        }
                    }
                }
                catch (Exception ex) { Log.Warn("恢复模组操作失败：" + ex.Message); }
                finally { Interlocked.Exchange(ref recovering, 0); }
            }, null, 1000, 3000);
        }
    }
}
