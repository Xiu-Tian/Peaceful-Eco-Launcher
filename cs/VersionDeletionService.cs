using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.ComponentModel;
using System.Threading.Tasks;

namespace Pel
{
    /// <summary>
    /// Coordinates version deletion and protects a version while it is being launched,
    /// installed, or removed. Large trees are moved out of the visible version tree first,
    /// then deleted by the existing single-task worker.
    /// </summary>
    internal static class VersionDeletionService
    {
        private const uint InvalidFileAttributes = 0xFFFFFFFF;
        private const int ErrorFileNotFound = 2;
        private const int ErrorPathNotFound = 3;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFileAttributesW(string fileName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetFileAttributesW(string fileName, uint attributes);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool DeleteFileW(string fileName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool RemoveDirectoryW(string path);

        private const string PendingDirectoryName = ".pel-pending-delete";
        private const string MarkerName = ".pel-delete-root";
        private const string MarkerValue = "PeacefulEcoLauncher version deletion queue v1";
        private const int SchemaVersion = 1;
        private static readonly object Gate = new object();
        private static readonly HashSet<string> Moving = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> Deleting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, int> ActiveOperations = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        internal sealed class Entry
        {
            public int Index;
            public string Kind;
            public string Id;
            public string FolderId;
            public string Source;
            public string Target;
            public string State = "pending";
        }

        internal sealed class Plan
        {
            public string GameDir;
            public string Id;
            public string FolderId;
            public string JobId;
            public string JobDirectory;
            public string ManifestPath;
            public readonly List<Entry> Entries = new List<Entry>();
            public readonly List<string> HelperIds = new List<string>();
            public readonly List<string> RemovedVersionIds = new List<string>();
            public bool Durable;
            public bool Committed;
        }

        private sealed class PendingJob
        {
            public string GameDir;
            public string JobDirectory;
            public string Id;
        }

        private sealed class OperationLease : IDisposable
        {
            private string _key;
            public OperationLease(string key) { _key = key; }
            public void Dispose()
            {
                string key = System.Threading.Interlocked.Exchange(ref _key, null);
                if (key == null) return;
                lock (Gate)
                {
                    int count;
                    if (!ActiveOperations.TryGetValue(key, out count)) return;
                    if (count <= 1) ActiveOperations.Remove(key);
                    else ActiveOperations[key] = count - 1;
                }
            }
        }

        private sealed class IdentityChangeLease : IDisposable
        {
            private readonly string source, destination;
            private bool released;
            internal IdentityChangeLease(string source, string destination)
            { this.source = source; this.destination = destination; }
            public void Dispose()
            {
                lock (Gate)
                {
                    if (released) return;
                    released = true;
                    Moving.Remove(source);
                    Moving.Remove(destination);
                }
            }
        }

        internal static bool TryReserveIdentityChange(string gameDir, string sourceId, string destinationId,
            out IDisposable lease, out string reason)
        {
            lease = null;
            reason = null;
            if (!SafeId(sourceId) || !SafeId(destinationId)) { reason = "版本名称无效"; return false; }
            using (Store.UseResolvedGameDir(gameDir))
                if (LoaderManagement.HasPending(sourceId) || LoaderManagement.HasPending(destinationId))
                { reason = "该实例存在待恢复的加载器事务"; return false; }
            string source = Key(gameDir, sourceId), destination = Key(gameDir, destinationId);
            lock (Gate)
            {
                if (Deleting.Contains(source) || Deleting.Contains(destination) ||
                    Moving.Contains(source) || Moving.Contains(destination) ||
                    ActiveOperations.ContainsKey(source) || ActiveOperations.ContainsKey(destination))
                {
                    reason = "版本正在启动、安装、移动或删除，暂时不能改名";
                    return false;
                }
                Moving.Add(source);
                Moving.Add(destination);
                lease = new IdentityChangeLease(source, destination);
                return true;
            }
        }

        private static string NormalizeRoot(string gameDir)
        {
            if (string.IsNullOrWhiteSpace(gameDir)) throw new InvalidOperationException("游戏目录不能为空");
            return Path.GetFullPath(gameDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        private static string Key(string gameDir, string id)
        {
            return NormalizeRoot(gameDir) + "|" + (id ?? "").ToUpperInvariant();
        }

        private static bool SafeId(string id)
        {
            return !string.IsNullOrWhiteSpace(id) && id != "." && id != ".."
                && id.Length <= 180 && string.Equals(Path.GetFileName(id), id, StringComparison.Ordinal)
                && id.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
                && !id.EndsWith(".", StringComparison.Ordinal) && !id.EndsWith(" ", StringComparison.Ordinal);
        }

        internal static bool TryAcquireOperation(string gameDir, string id, out IDisposable lease, out string reason)
        {
            lease = null;
            reason = null;
            if (!SafeId(id)) { reason = "版本名称无效"; return false; }
            using (Store.UseResolvedGameDir(gameDir))
                if (LoaderManagement.HasPending(id)) { reason = "该实例存在待恢复的加载器事务"; return false; }
            using (Store.UseResolvedGameDir(gameDir))
                if (LoaderManagement.HasPending(id)) { reason = "该实例存在待恢复的加载器事务"; return false; }
            string key = Key(gameDir, id);
            lock (Gate)
            {
                if (Moving.Contains(key))
                {
                    reason = "该版本正在迁移或重命名，请稍后重试";
                    return false;
                }
                if (Deleting.Contains(key))
                {
                    reason = "该版本正在删除或等待清理，请完成后再启动或安装";
                    return false;
                }
                int count;
                ActiveOperations.TryGetValue(key, out count);
                ActiveOperations[key] = count + 1;
                lease = new OperationLease(key);
                return true;
            }
        }

        internal static bool TryReserveDelete(string gameDir, string id, out string reason)
        {
            reason = null;
            if (!SafeId(id)) { reason = "版本名称无效"; return false; }
            string key = Key(gameDir, id);
            lock (Gate)
            {
                if (Moving.Contains(key))
                {
                    reason = "该版本正在迁移或重命名，请稍后重试";
                    return false;
                }
                if (Deleting.Contains(key)) { reason = "该版本已有删除任务或待恢复清理任务"; return false; }
                int active;
                if (ActiveOperations.TryGetValue(key, out active) && active > 0)
                {
                    reason = "该版本正在启动或安装，请稍后再删除";
                    return false;
                }
                Deleting.Add(key);
                return true;
            }
        }

        internal static void ReleaseDelete(string gameDir, string id)
        {
            if (string.IsNullOrWhiteSpace(gameDir) || string.IsNullOrWhiteSpace(id)) return;
            try { lock (Gate) Deleting.Remove(Key(gameDir, id)); } catch { }
        }

        internal static bool IsDeleting(string gameDir, string id)
        {
            if (string.IsNullOrWhiteSpace(gameDir) || string.IsNullOrWhiteSpace(id)) return false;
            try { lock (Gate) return Deleting.Contains(Key(gameDir, id)); } catch { return true; }
        }

        internal static Plan BuildPlan(Settings settings, string id,
            Dictionary<string, Dictionary<string, object>> versionGraph)
        {
            if (!SafeId(id)) throw new InvalidOperationException("版本名称无效，拒绝删除");
            var plan = new Plan
            {
                GameDir = NormalizeRoot(Store.McDir),
                Id = id,
                FolderId = LibraryFolders.FolderId(id),
                JobId = Guid.NewGuid().ToString("N"),
            };
            string versionDir = VersionLifecycle.CheckedDirectory(settings, id, plan.FolderId);
            EnsureDirectChild(Path.GetDirectoryName(versionDir), versionDir, "版本目录");
            AddEntry(plan, "version", id, plan.FolderId, versionDir);

            string instancesRoot = Path.GetFullPath(Path.Combine(Store.McDir, "instances"));
            string profileDir = Path.GetFullPath(Path.Combine(instancesRoot, id));
            EnsureDirectChild(instancesRoot, profileDir, "实例数据目录");
            AddEntry(plan, "profile", id, "", profileDir);

            var helpers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pending = new Queue<string>();
            pending.Enqueue(id);
            while (pending.Count > 0)
            {
                Dictionary<string, object> config;
                if (!versionGraph.TryGetValue(pending.Dequeue(), out config)) continue;
                foreach (string key in new[] { "inheritsFrom", "jar" })
                {
                    string parent = Json.Str(config.ContainsKey(key) ? config[key] : null);
                    if (!string.IsNullOrWhiteSpace(parent) && !string.Equals(parent, id, StringComparison.OrdinalIgnoreCase)
                        && helpers.Add(parent)) pending.Enqueue(parent);
                }
            }
            var instanceRecord = Instances.Find(id);
            if (instanceRecord != null && instanceRecord.Optifine)
                helpers.Add(instanceRecord.Mc + "-OptiFine_" + instanceRecord.OptifineVersion);

            foreach (string helperId in VersionLifecycle.CollectUnused(settings, helpers, id))
            {
                string folderId = LibraryFolders.FolderId(helperId);
                string helperDir = VersionLifecycle.CheckedDirectory(settings, helperId, folderId);
                EnsureDirectChild(Path.GetDirectoryName(helperDir), helperDir, "加载器辅助目录");
                plan.HelperIds.Add(helperId);
                AddEntry(plan, "helper", helperId, folderId, helperDir);
            }
            plan.RemovedVersionIds.Add(id);
            plan.RemovedVersionIds.AddRange(plan.HelperIds);
            for (int i = 0; i < plan.Entries.Count; i++)
            {
                plan.Entries[i].Index = i;
                plan.Entries[i].Target = Path.Combine(JobPath(plan.GameDir, plan.JobId), "data", i.ToString("D4"));
            }
            plan.JobDirectory = JobPath(plan.GameDir, plan.JobId);
            plan.ManifestPath = Path.Combine(plan.JobDirectory, "manifest.json");
            return plan;
        }

        private static void AddEntry(Plan plan, string kind, string id, string folderId, string source)
        {
            if (plan.Entries.Any(entry => string.Equals(entry.Source, source, StringComparison.OrdinalIgnoreCase))) return;
            plan.Entries.Add(new Entry
            {
                Index = plan.Entries.Count,
                Kind = kind,
                Id = id,
                FolderId = folderId ?? "",
                Source = Path.GetFullPath(source),
            });
        }

        private static string PendingRoot(string gameDir)
        {
            return Path.Combine(NormalizeRoot(gameDir), PendingDirectoryName);
        }

        private static string JobPath(string gameDir, string jobId)
        {
            if (jobId == null || jobId.Length != 32 || jobId.Any(ch => !Uri.IsHexDigit(ch)))
                throw new IOException("待删除任务编号无效");
            return Path.Combine(PendingRoot(gameDir), jobId.ToLowerInvariant());
        }

        private static string Io(string path)
        {
            return Geode.Core.U.IoPath(Path.GetFullPath(path));
        }

        private static void EnsureDirectChild(string parent, string child, string label)
        {
            parent = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            child = Path.GetFullPath(child);
            if (!string.Equals(Path.GetDirectoryName(child).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                parent, StringComparison.OrdinalIgnoreCase))
                throw new IOException(label + "超出了允许的父目录，已拒绝删除：" + child);
        }

        private static void EnsureNoReparseComponents(string root, string path)
        {
            root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            path = Path.GetFullPath(path);
            string prefix = root + Path.DirectorySeparatorChar;
            if (!string.Equals(path, root, StringComparison.OrdinalIgnoreCase)
                && !path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                throw new IOException("删除路径超出游戏目录边界：" + path);

            var components = new Stack<string>();
            string current = path;
            while (true)
            {
                components.Push(current);
                if (string.Equals(current.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), root,
                    StringComparison.OrdinalIgnoreCase)) break;
                current = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(current)) throw new IOException("无法验证删除路径：" + path);
            }
            while (components.Count > 0)
            {
                string item = components.Pop();
                FileAttributes attributes;
                if (!TryGetAttributes(item, out attributes)) continue;
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("删除路徑包含符号链接或 Junction，已为安全起见停止：" + item);
            }
        }

        private static bool TryGetAttributes(string path, out FileAttributes attributes)
        {
            string io = Io(path);
            if (io.StartsWith(@"\\?\", StringComparison.Ordinal))
            {
                uint value = GetFileAttributesW(io);
                if (value != InvalidFileAttributes) { attributes = (FileAttributes)value; return true; }
                int error = Marshal.GetLastWin32Error();
                if (error == ErrorFileNotFound || error == ErrorPathNotFound) { attributes = 0; return false; }
                throw new IOException("读取删除路径属性失败：" + io, new Win32Exception(error));
            }
            try { attributes = File.GetAttributes(io); return true; }
            catch (FileNotFoundException) { attributes = 0; return false; }
            catch (DirectoryNotFoundException) { attributes = 0; return false; }
        }

        private static void DeletePathNoFollow(string path, bool directory, FileAttributes attributes)
        {
            string io = Io(path);
            bool extended = io.StartsWith(@"\\?\", StringComparison.Ordinal);
            if ((attributes & FileAttributes.ReadOnly) != 0)
            {
                if (extended)
                {
                    if (!SetFileAttributesW(io, (uint)(attributes & ~FileAttributes.ReadOnly)))
                        throw new IOException("无法清除只读属性：" + path, new Win32Exception(Marshal.GetLastWin32Error()));
                }
                else File.SetAttributes(io, attributes & ~FileAttributes.ReadOnly);
            }
            bool deleted = extended
                ? (directory ? RemoveDirectoryW(io) : DeleteFileW(io))
                : DeleteNormalPath(io, directory);
            if (!deleted) throw new IOException("无法删除路径：" + path, new Win32Exception(Marshal.GetLastWin32Error()));
        }

        private static bool DeleteNormalPath(string path, bool directory)
        {
            if (directory) Directory.Delete(path, false);
            else File.Delete(path);
            return true;
        }

        private static void EnsurePendingRoot(string gameDir)
        {
            string root = PendingRoot(gameDir);
            EnsureNoReparseComponents(gameDir, root);
            if (!Directory.Exists(Io(root))) Directory.CreateDirectory(Io(root));
            FileAttributes rootAttributes;
            if (!TryGetAttributes(root, out rootAttributes) || (rootAttributes & FileAttributes.Directory) == 0
                || (rootAttributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("待清理目录不是安全的普通目录：" + root);

            string marker = Path.Combine(root, MarkerName);
            FileAttributes markerAttributes;
            if (TryGetAttributes(marker, out markerAttributes))
            {
                if ((markerAttributes & FileAttributes.ReparsePoint) != 0
                    || !string.Equals(File.ReadAllText(Io(marker), Encoding.UTF8), MarkerValue, StringComparison.Ordinal))
                    throw new IOException("发现同名的非 PEL 待清理目录，未触碰其内容：" + root);
            }
            else
            {
                using (var stream = new FileStream(Io(marker), FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false))) writer.Write(MarkerValue);
            }
        }

        private static Dictionary<string, object> Manifest(Plan plan)
        {
            return new Dictionary<string, object>
            {
                { "schema", SchemaVersion },
                { "jobId", plan.JobId },
                { "gameDir", plan.GameDir },
                { "id", plan.Id },
                { "folderId", plan.FolderId },
                { "helperIds", plan.HelperIds.Cast<object>().ToList() },
                { "removedVersionIds", plan.RemovedVersionIds.Cast<object>().ToList() },
                { "committed", plan.Committed },
                { "entries", plan.Entries.Select(entry => (object)new Dictionary<string, object>
                    {
                        { "index", entry.Index }, { "kind", entry.Kind }, { "id", entry.Id },
                        { "folderId", entry.FolderId }, { "source", entry.Source },
                        { "target", entry.Target }, { "state", entry.State },
                    }).ToList() },
            };
        }

        private static void SaveManifest(Plan plan)
        {
            string temp = plan.ManifestPath + ".tmp";
            byte[] bytes = new UTF8Encoding(false).GetBytes(Json.Stringify(Manifest(plan)));
            using (var stream = new FileStream(Io(temp), FileMode.Create, FileAccess.Write, FileShare.None))
                stream.Write(bytes, 0, bytes.Length);
            if (File.Exists(Io(plan.ManifestPath)))
                File.Replace(Io(temp), Io(plan.ManifestPath), null);
            else
                File.Move(Io(temp), Io(plan.ManifestPath));
        }

        internal static Task<Dictionary<string, object>> ExecuteAsync(Plan plan, Action<InstallProgress> tick)
        {
            return Task.FromResult(Execute(plan, tick));
        }

        private static Dictionary<string, object> Execute(Plan plan, Action<InstallProgress> tick)
        {
            int total = Math.Max(1, plan.Entries.Count * 2 + 1);
            int completed = 0;
            Action<string> report = phase => tick(new InstallProgress
            {
                Phase = phase,
                Done = completed,
                Total = total,
                OverallPercent = Math.Min(99, completed * 100.0 / total),
            });
            try
            {
                report("准备删除");
                EnsurePendingRoot(plan.GameDir);
                EnsureNoReparseComponents(plan.GameDir, plan.JobDirectory);
                if (Directory.Exists(Io(plan.JobDirectory)) || File.Exists(Io(plan.JobDirectory)))
                    throw new IOException("待删除任务目录已存在，拒绝覆盖：" + plan.JobDirectory);
                Directory.CreateDirectory(Io(Path.Combine(plan.JobDirectory, "data")));
                SaveManifest(plan);
                plan.Durable = true;

                foreach (Entry entry in plan.Entries)
                {
                    ValidateEntry(plan, entry, Store.LoadSettings());
                    EnsureNoReparseComponents(plan.GameDir, entry.Source);
                    EnsureNoReparseComponents(plan.GameDir, Path.GetDirectoryName(entry.Target));
                    FileAttributes attributes;
                    if (!TryGetAttributes(entry.Source, out attributes))
                    {
                        entry.State = "missing";
                    }
                    else
                    {
                        if ((attributes & FileAttributes.Directory) == 0)
                            throw new IOException("待删除目标不是目录，已停止以保护数据：" + entry.Source);
                        if ((attributes & FileAttributes.ReparsePoint) != 0)
                            throw new IOException("版本目录本身是符号链接或 Junction，已拒绝删除：" + entry.Source);
                        if (Directory.Exists(Io(entry.Target)) || File.Exists(Io(entry.Target)))
                            throw new IOException("待删除临时目录已被占用，未覆盖任何数据：" + entry.Target);
                        try
                        {
                            Directory.Move(Io(entry.Source), Io(entry.Target));
                            entry.State = "staged";
                        }
                        catch (Exception moveError)
                        {
                            // A same-volume rename is the fast path. If the filesystem refuses
                            // the rename, retain a durable direct-delete intent and safely fall
                            // back to a no-follow background walk. A partial failure stays resumable.
                            if (Directory.Exists(Io(entry.Target)) || File.Exists(Io(entry.Target))) throw;
                            entry.State = "direct";
                            SaveManifest(plan);
                            try
                            {
                                DeleteTreeNoFollow(entry.Source);
                                entry.State = "removed";
                            }
                            catch (Exception deleteError)
                            {
                                throw new IOException(DescribeFailure(deleteError)
                                    + "；同卷快速移入待清理区也失败（" + moveError.Message + "）。该任务已保留恢复记录。", deleteError);
                            }
                        }
                    }
                    SaveManifest(plan);
                    completed++;
                    report("准备删除");
                }

                CommitMetadata(plan);
                plan.Committed = true;
                SaveManifest(plan);
                completed++;
                report("清理中");

                foreach (Entry entry in plan.Entries)
                {
                    ValidateEntry(plan, entry, Store.LoadSettings());
                    if (Directory.Exists(Io(entry.Target)) || File.Exists(Io(entry.Target)))
                        DeleteTreeNoFollow(entry.Target);
                    if (entry.State == "direct" && (Directory.Exists(Io(entry.Source)) || File.Exists(Io(entry.Source))))
                        DeleteTreeNoFollow(entry.Source);
                    entry.State = "cleaned";
                    SaveManifest(plan);
                    completed++;
                    report("清理中");
                }

                RemoveEmptyInstancesRoot(plan.GameDir);
                DeleteTreeNoFollow(plan.JobDirectory);
                plan.Durable = false;
                ReleaseDelete(plan.GameDir, plan.Id);
                Geode.Core.Log.Info("版本删除完成：" + plan.Id + "；已清理目录 " + plan.Entries.Count);
                return new Dictionary<string, object>
                {
                    { "removedVersionIds", plan.RemovedVersionIds.Cast<object>().ToList() },
                    { "bytes", 0L },
                };
            }
            catch (Exception ex)
            {
                if (!plan.Durable) ReleaseDelete(plan.GameDir, plan.Id);
                throw new IOException(DescribeFailure(ex), ex);
            }
        }

        private static void CommitMetadata(Plan plan)
        {
            // Only instance metadata and per-version settings are changed. Shared libraries,
            // assets and their download caches are intentionally never deletion candidates.
            Instances.Remove(plan.Id);
            foreach (string helperId in plan.HelperIds) LibraryFolders.RemoveVersion(helperId);
            var settings = Store.LoadSettings();
            settings.IndieOverride.Remove(plan.Id);
            if (string.Equals(settings.LastVersion, plan.Id, StringComparison.OrdinalIgnoreCase)) settings.LastVersion = "";
            Store.SaveSettings(settings);
        }

        private static void ValidateEntry(Plan plan, Entry entry, Settings settings)
        {
            if (!SafeId(entry.Id)) throw new IOException("恢复记录中的版本 ID 无效");
            string expected;
            if (entry.Kind == "profile")
            {
                expected = Path.GetFullPath(Path.Combine(Store.McDir, "instances", entry.Id));
                EnsureDirectChild(Path.Combine(Store.McDir, "instances"), expected, "实例数据目录");
            }
            else if (entry.Kind == "version" || entry.Kind == "helper")
            {
                if (string.IsNullOrWhiteSpace(entry.FolderId)) throw new IOException("恢复记录缺少游戏库分组");
                expected = VersionLifecycle.CheckedDirectory(settings, entry.Id, entry.FolderId);
                EnsureDirectChild(Path.GetDirectoryName(expected), expected, "版本目录");
            }
            else throw new IOException("恢复记录中含未知目录类型");

            if (!string.Equals(Path.GetFullPath(entry.Source), Path.GetFullPath(expected), StringComparison.OrdinalIgnoreCase))
                throw new IOException("恢复记录中的原始路径与版本目录不一致，拒绝触碰：" + entry.Source);
            string expectedTarget = Path.Combine(plan.JobDirectory, "data", entry.Index.ToString("D4"));
            if (!string.Equals(Path.GetFullPath(entry.Target), Path.GetFullPath(expectedTarget), StringComparison.OrdinalIgnoreCase))
                throw new IOException("恢复记录中的临时路径超出待清理任务目录");
        }

        private static void RemoveEmptyInstancesRoot(string gameDir)
        {
            string root = Path.Combine(NormalizeRoot(gameDir), "instances");
            FileAttributes attributes;
            if (!TryGetAttributes(root, out attributes) || (attributes & FileAttributes.Directory) == 0
                || (attributes & FileAttributes.ReparsePoint) != 0) return;
            if (!Directory.EnumerateFileSystemEntries(Io(root)).Any()) Directory.Delete(Io(root), false);
        }

        /// <summary>Iterative no-follow delete; Junctions/symlinks are removed as links, never traversed.</summary>
        internal static void DeleteTreeNoFollow(string path)
        {
            path = Path.GetFullPath(path);
            var pending = new Stack<Tuple<string, bool>>();
            pending.Push(Tuple.Create(path, false));
            while (pending.Count > 0)
            {
                var item = pending.Pop();
                FileAttributes attributes;
                if (!TryGetAttributes(item.Item1, out attributes)) continue;
                bool directory = (attributes & FileAttributes.Directory) != 0;
                bool reparse = (attributes & FileAttributes.ReparsePoint) != 0;
                if (!directory || reparse)
                {
                    DeletePathNoFollow(item.Item1, directory, attributes);
                    continue;
                }

                if (item.Item2)
                {
                    DeletePathNoFollow(item.Item1, true, attributes);
                    continue;
                }

                pending.Push(Tuple.Create(item.Item1, true));
                foreach (string child in Directory.EnumerateFileSystemEntries(Io(item.Item1)))
                    pending.Push(Tuple.Create(child, false));
            }
        }

        internal static void RunSelfChecks(string testRoot, List<string> lines)
        {
            string gameDir = Path.Combine(testRoot, "delete-performance", ".minecraft");
            Directory.CreateDirectory(gameDir);
            using (Store.UseGameDir(gameDir))
            {
                var settings = Store.LoadSettings();
                const string id = "delete-large-fixture";
                string versionDir = Store.VersionDir(settings, id);
                string mods = Path.Combine(versionDir, "mods");
                Directory.CreateDirectory(mods);
                File.WriteAllText(Path.Combine(versionDir, id + ".json"), Json.Stringify(new Dictionary<string, object>
                {
                    { "id", id }, { "type", "instance" }, { "mainClass", "fixture" },
                }), new UTF8Encoding(false));
                for (int i = 0; i < 80; i++)
                {
                    string subdir = Path.Combine(mods, "group-" + i.ToString("D2"));
                    Directory.CreateDirectory(subdir);
                    for (int j = 0; j < 100; j++)
                        File.WriteAllText(Path.Combine(subdir, "mod-" + j.ToString("D3") + ".jar"), "");
                }
                string profile = Path.Combine(gameDir, "instances", id, "config");
                Directory.CreateDirectory(profile);
                File.WriteAllText(Path.Combine(profile, "options.txt"), "fixture");

                string external = Path.Combine(gameDir, "outside-sentinel");
                Directory.CreateDirectory(external);
                string sentinel = Path.Combine(external, "keep.txt");
                File.WriteAllText(sentinel, "do not follow junctions");
                bool junctionCreated = false;
                try
                {
                    string junction = Path.Combine(versionDir, "external-link");
                    var start = new ProcessStartInfo
                    {
                        FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
                        Arguments = "/c mklink /J \"" + junction + "\" \"" + external + "\"",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                    };
                    using (var process = Process.Start(start))
                    {
                        if (process != null) { process.WaitForExit(5000); junctionCreated = process.ExitCode == 0 && Directory.Exists(junction); }
                    }
                }
                catch { junctionCreated = false; }

                string reason;
                if (!TryReserveDelete(gameDir, id, out reason)) throw new InvalidOperationException("删除性能自检无法保留版本：" + reason);
                var elapsed = Stopwatch.StartNew();
                var response = Stopwatch.StartNew();
                Task scheduled = Tasks.Run("delete", id, async tick =>
                {
                    var taskSettings = Store.LoadSettings();
                    var graph = VersionLifecycle.ReadAll(taskSettings);
                    var plan = BuildPlan(taskSettings, id, graph);
                    return await ExecuteAsync(plan, tick).ConfigureAwait(false);
                }, taskGameDir: gameDir);
                response.Stop();
                if (response.ElapsedMilliseconds > 1500) throw new InvalidOperationException("删除任务提交时同步阻塞过久：" + response.ElapsedMilliseconds + "ms");
                scheduled.GetAwaiter().GetResult();
                elapsed.Stop();
                if (Tasks.Current.State != "done") throw new InvalidOperationException("大型版本删除自检失败：" + Tasks.Current.Error);
                if (Directory.Exists(versionDir) || Directory.Exists(Path.Combine(gameDir, "instances", id)))
                    throw new InvalidOperationException("删除任务完成后仍残留版本或实例目录");
                if (junctionCreated && !File.Exists(sentinel)) throw new InvalidOperationException("清理版本时跟随 Junction 删除了外部哨兵文件");
                lines.Add("PASS 后台删除任务处理 8000 个测试文件；请求调度 " + response.ElapsedMilliseconds + "ms，总清理 " + elapsed.ElapsedMilliseconds
                    + "ms；" + (junctionCreated ? "Junction 未越界" : "系统未创建 Junction，已跳过链接边界检查"));

                const string recoveryId = "delete-recovery-fixture";
                string recoveryVersion = Store.VersionDir(settings, recoveryId);
                Directory.CreateDirectory(recoveryVersion);
                File.WriteAllText(Path.Combine(recoveryVersion, recoveryId + ".json"), Json.Stringify(new Dictionary<string, object>
                {
                    { "id", recoveryId }, { "type", "instance" }, { "mainClass", "fixture" },
                }), new UTF8Encoding(false));
                var recoveryGraph = VersionLifecycle.ReadAll(settings);
                if (!TryReserveDelete(gameDir, recoveryId, out reason)) throw new InvalidOperationException("恢复自检无法保留版本：" + reason);
                var recoveryPlan = BuildPlan(settings, recoveryId, recoveryGraph);
                EnsurePendingRoot(gameDir);
                Directory.CreateDirectory(Io(Path.Combine(recoveryPlan.JobDirectory, "data")));
                SaveManifest(recoveryPlan);
                recoveryPlan.Durable = true;
                Directory.Move(Io(recoveryPlan.Entries[0].Source), Io(recoveryPlan.Entries[0].Target));
                recoveryPlan.Entries[0].State = "staged";
                SaveManifest(recoveryPlan);
                var recoverySettings = Store.LoadSettings();
                if (!recoverySettings.GameDirs.Any(path => string.Equals(NormalizeRoot(path), NormalizeRoot(gameDir), StringComparison.OrdinalIgnoreCase)))
                {
                    recoverySettings.GameDirs.Add(gameDir);
                    Store.SaveSettings(recoverySettings);
                }
                var discovered = FindPendingJobs().Where(job => string.Equals(job.Id, recoveryId, StringComparison.OrdinalIgnoreCase)).ToList();
                if (discovered.Count != 1)
                {
                    var registered = Store.RegisteredGameDirs(Store.LoadSettings());
                    var expectedJob = new PendingJob { GameDir = NormalizeRoot(gameDir), JobDirectory = recoveryPlan.JobDirectory };
                    string diagnostic;
                    try { ReadPlan(expectedJob); diagnostic = "清单有效"; }
                    catch (Exception ex) { diagnostic = "清单错误=" + ex.Message; }
                    throw new InvalidOperationException("启动恢复扫描未能唯一定位中断任务；匹配数=" + discovered.Count
                        + "; 已注册目录=" + string.Join(" | ", registered)
                        + "; 待删除根存在=" + Directory.Exists(Io(PendingRoot(gameDir)))
                        + "; 标记存在=" + File.Exists(Io(Path.Combine(PendingRoot(gameDir), MarkerName)))
                        + "; " + diagnostic);
                }
                ResumePlan(ReadPlan(discovered[0]), null);
                if (Directory.Exists(recoveryVersion) || Directory.Exists(Io(recoveryPlan.JobDirectory))
                    || IsDeleting(gameDir, recoveryId))
                    throw new InvalidOperationException("删除中断恢复自检未能完成清理");
                lines.Add("PASS 模拟 PEL 关闭后的待删除清单可安全续清并解除版本锁");

                const string lockedId = "delete-locked-fixture";
                string lockedVersion = Store.VersionDir(settings, lockedId);
                Directory.CreateDirectory(Path.Combine(lockedVersion, "mods"));
                File.WriteAllText(Path.Combine(lockedVersion, lockedId + ".json"), Json.Stringify(new Dictionary<string, object>
                {
                    { "id", lockedId }, { "type", "instance" }, { "mainClass", "fixture" },
                }), new UTF8Encoding(false));
                string lockedFile = Path.Combine(lockedVersion, "mods", "locked.jar");
                File.WriteAllText(lockedFile, "locked fixture");

                IDisposable launchLease;
                if (!TryAcquireOperation(gameDir, lockedId, out launchLease, out reason))
                    throw new InvalidOperationException("活动操作协调自检无法取得版本锁：" + reason);
                using (launchLease)
                {
                    if (TryReserveDelete(gameDir, lockedId, out reason))
                    {
                        ReleaseDelete(gameDir, lockedId);
                        throw new InvalidOperationException("删除协调未拒绝正在进行的启动/安装操作");
                    }
                }

                if (!TryReserveDelete(gameDir, lockedId, out reason))
                    throw new InvalidOperationException("文件占用自检无法保留版本：" + reason);
                var lockedGraph = VersionLifecycle.ReadAll(settings);
                var lockedPlan = BuildPlan(settings, lockedId, lockedGraph);
                bool lockFailureObserved = false;
                string lockFailure = "none";
                using (var held = new FileStream(Io(lockedFile), FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    try { Execute(lockedPlan, _ => { }); }
                    catch (IOException ex) { lockFailureObserved = true; lockFailure = ex.Message; }
                }
                if (!lockFailureObserved || !lockedPlan.Durable || !IsDeleting(gameDir, lockedId))
                    throw new InvalidOperationException("文件占用未能安全失败并保留待恢复任务；failure=" + lockFailureObserved
                        + "; durable=" + lockedPlan.Durable + "; deleting=" + IsDeleting(gameDir, lockedId)
                        + "; versionExists=" + Directory.Exists(lockedVersion) + "; exception=" + lockFailure);
                var lockedJobs = FindPendingJobs().Where(job => string.Equals(job.Id, lockedId, StringComparison.OrdinalIgnoreCase)).ToList();
                if (lockedJobs.Count != 1) throw new InvalidOperationException("文件占用失败后未发现唯一的待恢复任务");
                ResumePlan(ReadPlan(lockedJobs[0]), null);
                if (Directory.Exists(lockedVersion) || IsDeleting(gameDir, lockedId))
                    throw new InvalidOperationException("解除文件占用后待删除任务未能恢复清理");
                lines.Add("PASS 文件占用时安全失败并保留恢复记录；释放占用后可完成清理");
            }
        }

        private static string DescribeFailure(Exception ex)
        {
            if (ex is PathTooLongException)
                return "路径过长，删除未完成；PEL 已保留待恢复记录。请将游戏目录移至较短路径后重试。";
            if (ex is UnauthorizedAccessException)
                return "权限不足或文件被安全软件占用，删除未完成；PEL 已保留待恢复记录。请关闭游戏及占用文件的程序后重启启动器重试。详情：" + ex.Message;
            int code = ex.HResult & 0xffff;
            if (code == 32 || code == 33)
                return "文件正在被游戏或其他程序使用，删除未完成；PEL 已保留待恢复记录。请关闭游戏后重启启动器重试。详情：" + ex.Message;
            if (code == 112 || code == 21)
                return "磁盘空间不足或磁盘不可用，删除未完成；PEL 已保留待恢复记录。请检查磁盘后重启启动器重试。详情：" + ex.Message;
            if (ex is IOException)
                return "删除未完成，可能是文件占用、权限或磁盘异常；PEL 已保留待恢复记录。请检查任务日志，处理占用后重启启动器。详情：" + ex.Message;
            return "删除未完成；PEL 已保留待恢复记录。详情：" + ex.Message;
        }

        private static Plan ReadPlan(PendingJob job)
        {
            EnsureNoReparseComponents(job.GameDir, job.JobDirectory);
            string manifestPath = Path.Combine(job.JobDirectory, "manifest.json");
            FileAttributes attributes;
            if (!TryGetAttributes(manifestPath, out attributes) || (attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("待删除恢复记录不存在或不安全");
            var data = Json.Obj(Json.Parse(File.ReadAllText(Io(manifestPath), Encoding.UTF8)));
            if (data == null || Json.Long(Json.Pick(data, "schema")) != SchemaVersion)
                throw new IOException("待删除恢复记录版本无效");
            string jobId = Json.Str(Json.Pick(data, "jobId"));
            string id = Json.Str(Json.Pick(data, "id"));
            string gameDir = Json.Str(Json.Pick(data, "gameDir"));
            if (!SafeId(id) || !string.Equals(jobId, Path.GetFileName(job.JobDirectory), StringComparison.OrdinalIgnoreCase)
                || !string.Equals(NormalizeRoot(gameDir), NormalizeRoot(job.GameDir), StringComparison.OrdinalIgnoreCase))
                throw new IOException("待删除恢复记录与当前游戏目录不匹配");

            var plan = new Plan
            {
                GameDir = NormalizeRoot(job.GameDir),
                Id = id,
                FolderId = Json.Str(Json.Pick(data, "folderId")),
                JobId = jobId,
                JobDirectory = job.JobDirectory,
                ManifestPath = manifestPath,
                Committed = Json.Bool(Json.Pick(data, "committed")),
                Durable = true,
            };
            plan.HelperIds.AddRange(Json.Arr(Json.Pick(data, "helperIds")).Select(value => Json.Str(value)).Where(SafeId));
            plan.RemovedVersionIds.AddRange(Json.Arr(Json.Pick(data, "removedVersionIds")).Select(value => Json.Str(value)).Where(SafeId));
            int index = 0;
            foreach (object raw in Json.Arr(Json.Pick(data, "entries")))
            {
                var row = Json.Obj(raw);
                if (row == null) throw new IOException("待删除恢复记录中的目录清单无效");
                var entry = new Entry
                {
                    Index = (int)Json.Long(Json.Pick(row, "index"), -1),
                    Kind = Json.Str(Json.Pick(row, "kind")),
                    Id = Json.Str(Json.Pick(row, "id")),
                    FolderId = Json.Str(Json.Pick(row, "folderId")),
                    Source = Json.Str(Json.Pick(row, "source")),
                    Target = Json.Str(Json.Pick(row, "target")),
                    State = Json.Str(Json.Pick(row, "state"), "pending"),
                };
                if (entry.Index != index++) throw new IOException("待删除恢复记录中的目录顺序无效");
                plan.Entries.Add(entry);
            }
            return plan;
        }

        private static void ResumePlan(Plan plan, Action<InstallProgress> tick)
        {
            var settings = Store.LoadSettings();
            foreach (Entry entry in plan.Entries)
            {
                ValidateEntry(plan, entry, settings);
                EnsureNoReparseComponents(plan.GameDir, entry.Source);
                EnsureNoReparseComponents(plan.GameDir, Path.GetDirectoryName(entry.Target));
                bool sourceExists = TryGetAttributes(entry.Source, out var sourceAttributes);
                bool targetExists = TryGetAttributes(entry.Target, out var targetAttributes);
                if (sourceExists && (sourceAttributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("待恢复的版本目录本身是符号链接或 Junction，已停止：" + entry.Source);
                if (sourceExists && targetExists)
                    throw new IOException("原始目录和待清理目录同时存在，已停止以避免误删：" + entry.Source);
                if (sourceExists)
                {
                    if (entry.State == "direct") DeleteTreeNoFollow(entry.Source);
                    else
                    {
                        try { Directory.Move(Io(entry.Source), Io(entry.Target)); }
                        catch (Exception moveError)
                        {
                            entry.State = "direct";
                            SaveManifest(plan);
                            try { DeleteTreeNoFollow(entry.Source); }
                            catch (Exception deleteError)
                            {
                                throw new IOException(DescribeFailure(deleteError) + "；恢复时移动目录也失败（" + moveError.Message + "）。", deleteError);
                            }
                        }
                    }
                }
                entry.State = "staged";
                SaveManifest(plan);
            }

            // The journal is an explicit user deletion intent. If PEL closed mid-operation,
            // finish the metadata commit before resuming physical cleanup.
            CommitMetadata(plan);
            plan.Committed = true;
            SaveManifest(plan);
            if (tick != null) tick(new InstallProgress { Phase = "清理中", Total = Math.Max(1, plan.Entries.Count), Done = 0, OverallPercent = 50 });
            foreach (Entry entry in plan.Entries)
            {
                ValidateEntry(plan, entry, Store.LoadSettings());
                if (Directory.Exists(Io(entry.Target)) || File.Exists(Io(entry.Target))) DeleteTreeNoFollow(entry.Target);
                if (entry.State == "direct" && (Directory.Exists(Io(entry.Source)) || File.Exists(Io(entry.Source)))) DeleteTreeNoFollow(entry.Source);
                entry.State = "cleaned";
                SaveManifest(plan);
            }
            RemoveEmptyInstancesRoot(plan.GameDir);
            DeleteTreeNoFollow(plan.JobDirectory);
            ReleaseDelete(plan.GameDir, plan.Id);
        }

        private static List<PendingJob> FindPendingJobs()
        {
            var jobs = new List<PendingJob>();
            Settings settings = Store.LoadSettings();
            foreach (string gameDir in Store.RegisteredGameDirs(settings).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    using (Store.UseGameDir(gameDir))
                    {
                        string root = PendingRoot(gameDir);
                        if (!Directory.Exists(Io(root))) continue;
                        EnsureNoReparseComponents(gameDir, root);
                        string marker = Path.Combine(root, MarkerName);
                        FileAttributes markerAttributes;
                        if (!TryGetAttributes(marker, out markerAttributes) || (markerAttributes & FileAttributes.ReparsePoint) != 0
                            || !string.Equals(File.ReadAllText(Io(marker), Encoding.UTF8), MarkerValue, StringComparison.Ordinal)) continue;
                        foreach (string dir in Directory.EnumerateDirectories(Io(root)))
                        {
                            FileAttributes dirAttributes;
                            if (!TryGetAttributes(dir, out dirAttributes) || (dirAttributes & FileAttributes.ReparsePoint) != 0) continue;
                            // Enumeration uses the extended path needed for long game roots.
                            // Reconstruct the canonical path from the already validated root
                            // and leaf name so later containment checks never compare a
                            // `\\?\` path with a normal path.
                            string jobDirectory = Path.Combine(root, Path.GetFileName(dir));
                            var job = new PendingJob { GameDir = NormalizeRoot(gameDir), JobDirectory = Path.GetFullPath(jobDirectory) };
                            try
                            {
                                var plan = ReadPlan(job);
                                job.Id = plan.Id;
                                string reason;
                                if (!TryReserveDelete(job.GameDir, job.Id, out reason))
                                {
                                    // The same process may already have registered the job.
                                    if (!IsDeleting(job.GameDir, job.Id)) continue;
                                }
                                jobs.Add(job);
                            }
                            catch (Exception ex) { Geode.Core.Log.Warn("跳过不安全或损坏的删除恢复记录：" + dir + "；" + ex.Message); }
                            if (jobs.Count >= 256) return jobs;
                        }
                    }
                }
                catch (Exception ex) { Geode.Core.Log.Warn("扫描待删除任务失败：" + gameDir + "；" + ex.Message); }
            }
            return jobs;
        }

        internal static void StartStartupRecovery()
        {
            List<PendingJob> jobs = FindPendingJobs();
            if (jobs.Count == 0) return;
            try
            {
                string defaultRoot = Store.McDir;
                Tasks.Run("delete", "恢复待删除文件", tick =>
                {
                    var errors = new List<string>();
                    int completed = 0;
                    tick(new InstallProgress { Phase = "准备恢复删除", Total = jobs.Count, Done = 0, OverallPercent = 0 });
                    foreach (PendingJob job in jobs)
                    {
                        try
                        {
                            using (Store.UseGameDir(job.GameDir)) ResumePlan(ReadPlan(job), tick);
                            Geode.Core.Log.Info("待删除任务恢复完成：" + job.Id + "；" + job.JobDirectory);
                        }
                        catch (Exception ex)
                        {
                            errors.Add(job.Id + "：" + DescribeFailure(ex));
                            Geode.Core.Log.Warn("待删除任务恢复失败：" + job.Id + "；" + ex.Message);
                        }
                        completed++;
                        tick(new InstallProgress { Phase = "准备恢复删除", Total = jobs.Count, Done = completed,
                            OverallPercent = completed * 90.0 / Math.Max(1, jobs.Count) });
                    }
                    if (errors.Count > 0) throw new IOException("仍有 " + errors.Count + " 个待删除目录未能清理：" + string.Join("；", errors));
                    return Task.FromResult(new Dictionary<string, object>());
                }, taskGameDir: defaultRoot);
            }
            catch (Exception ex) { Geode.Core.Log.Warn("无法启动待删除任务恢复：" + ex.Message); }
        }
    }
}
