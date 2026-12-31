using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace Pel
{
    internal static partial class GameContent
    {
        private sealed class Scan
        {
            internal readonly CancellationTokenSource Stop = new CancellationTokenSource();
            internal Task<Dictionary<string, object>> Work;
            internal int Readers;
        }

        private sealed class ScanReader
        {
            internal Scan Scan;
            internal DateTime Expires;
        }

        private static readonly object ScanGate = new object();
        private static readonly SemaphoreSlim ScanSlots = new SemaphoreSlim(2);
        private static readonly Dictionary<string, Scan> RunningScans = new Dictionary<string, Scan>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, ScanReader> ScanReaders = new Dictionary<string, ScanReader>();

        private static bool HasShaderLoader(string id, CancellationToken cancellation)
        {
            var version = Store.ListInstalled(Store.LoadSettings()).FirstOrDefault(v =>
                string.Equals(Json.Str(v["id"]), id, StringComparison.OrdinalIgnoreCase));
            if (version == null) return false;
            string loader = Json.Str(version["loader"], "").ToLowerInvariant();
            if (loader == "optifine") return true;
            bool fabric = loader == "fabric" || loader == "quilt";
            bool forge = loader == "forge" || loader == "neoforge";
            if (!fabric && !forge) return false;
            if (forge && Instances.Find(id)?.Optifine == true) return true;

            string dir = Path.Combine(Json.Str(version["gameRoot"]), "mods");
            if (!Directory.Exists(dir)) return false;
            var files = Directory.GetFiles(dir).Where(path =>
                path.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith(".jar.pel", StringComparison.OrdinalIgnoreCase)).ToArray();
            var metadata = ScanModMetadata(dir, id, files, cancellation);
            var enabled = files.Where(path => path.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)).ToArray();
            var ids = new HashSet<string>(enabled.Where(metadata.ContainsKey)
                .Select(path => metadata[path].Meta?.Id), StringComparer.OrdinalIgnoreCase);
            if (ids.Contains("iris") || (forge && ids.Contains("oculus"))) return true;
            if (fabric && !ids.Contains("optifabric")) return false;
            if (ids.Contains("optifine")) return true;
            // OptiFine 安装包通常没有标准模组元数据，不能只看文件名。
            foreach (string path in enabled)
            {
                cancellation.ThrowIfCancellationRequested();
                if (Path.GetFileName(path).IndexOf("OptiFine", StringComparison.OrdinalIgnoreCase) < 0) continue;
                try
                {
                    using (var zip = System.IO.Compression.ZipFile.OpenRead(path))
                        if (zip.GetEntry("optifine/Installer.class")?.Length > 0) return true;
                }
                catch (InvalidDataException) { }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return false;
        }

        private static readonly SemaphoreSlim OptifineImportGate = new SemaphoreSlim(1, 1);

        internal static object ForgeShaderSetup(Dictionary<string, object> body)
        {
            if (!OptifineImportGate.Wait(0)) throw new InvalidOperationException("正在处理 OptiFine，请稍候");
            try
            {
                string id = Json.Str(Json.Pick(body, "id"), "");
                var version = Store.ListInstalled(Store.LoadSettings()).FirstOrDefault(v =>
                    Json.Str(v["id"]) == id && Json.Str(v["loader"]) == "forge");
                if (version == null) throw new InvalidOperationException("请选择有效的 Forge 实例");
                string mc = Json.Str(version["mc"]), forge = Json.Str(version["loaderVersion"]);
                string directory = Path.Combine(Json.Str(version["gameRoot"]), "mods");
                if (HasShaderLoader(id, CancellationToken.None))
                    throw new InvalidOperationException("已检测到光影加载器，请点击重新检测");
                string error;
                var builds = Geode.Core.OptifineInstaller.FetchBuilds(mc, null, out error);
                if (!string.IsNullOrEmpty(error)) throw new IOException(error);
                var pair = ModCart.FindOptifineForgePair(builds, new[] { forge }, forge);
                if (pair == null) throw new InvalidOperationException("未找到明确匹配 Minecraft " + mc + " / Forge " + forge + " 的 OptiFine，未安装");
                var build = pair.Item1;
                string file = Json.Str(Json.Pick(body, "file"), "");
                if (file.Length == 0) return new { file = build.FileName, name = build.Display, mc, forge, directory };
                if (file != build.FileName || directory != Json.Str(Json.Pick(body, "directory"))
                    || forge != Json.Str(Json.Pick(body, "forge")) || mc != Json.Str(Json.Pick(body, "mc")))
                    throw new InvalidOperationException("实例或匹配版本已变化，请重新确认");
                string jar = Geode.Core.OptifineInstaller.EnsureInstallerJar(build, null);
                if (Path.Combine(GameRoot(id), "mods") != directory || HasShaderLoader(id, CancellationToken.None))
                    throw new InvalidOperationException("实例目录或光影加载器已变化，请重新检测");
                return ImportLocal(id, "mods", new[] { jar });
            }
            finally { OptifineImportGate.Release(); }
        }

        internal static async Task<object> BeginScan(Dictionary<string, object> body)
        {
            string id = Json.Str(Json.Pick(body, "id"), "");
            string kind = Json.Str(Json.Pick(body, "kind"), "");
            if (id.Length == 0 || !new[] { "mods", "shaderpacks", "resourcepacks", "saves", "screenshots" }.Contains(kind))
                throw new ArgumentException("无效的内容扫描请求");
            string key = Store.McDir + "\n" + id + "\n" + kind;
            // A refresh requested after a write must not reuse a snapshot that
            // might already have enumerated the directory before that write.
            if (Json.Bool(Json.Pick(body, "fresh")))
            {
                Scan prior;
                lock (ScanGate) RunningScans.TryGetValue(key, out prior);
                if (prior != null)
                {
                    try { await prior.Work.ConfigureAwait(false); }
                    catch (OperationCanceledException) { }
                }
            }
            lock (ScanGate)
            {
                DateTime now = DateTime.UtcNow;
                foreach (var stale in ScanReaders.Where(p => p.Value.Expires < now).Select(p => p.Key).ToArray())
                    ReleaseScanLocked(stale, false);
                if (ScanReaders.Count >= 32) throw new InvalidOperationException("内容扫描请求过多，请稍后重试");
                if (!RunningScans.TryGetValue(key, out Scan scan) || scan.Work.IsCompleted || scan.Stop.IsCancellationRequested)
                {
                    scan = new Scan();
                    var work = scan;
                    RunningScans[key] = work;
                    work.Work = Task.Run(async () =>
                    {
                        try
                        {
                            await ScanSlots.WaitAsync(work.Stop.Token).ConfigureAwait(false);
                            try
                            {
                                if (kind == "shaderpacks" && !HasShaderLoader(id, work.Stop.Token))
                                    return new Dictionary<string, object> {
                                        { "missingShaderLoader", true }, { "items", new List<object>() }
                                    };
                                return List(id, kind, work.Stop.Token);
                            }
                            finally { ScanSlots.Release(); }
                        }
                        finally
                        {
                            lock (ScanGate)
                            {
                                if (RunningScans.TryGetValue(key, out var current) && current == work) RunningScans.Remove(key);
                            }
                        }
                    });
                }
                string token = Guid.NewGuid().ToString("N");
                scan.Readers++;
                ScanReaders.Add(token, new ScanReader { Scan = scan, Expires = now.AddMinutes(10) });
                return new { token };
            }
        }

        internal static async Task<object> ScanPage(Dictionary<string, object> body)
        {
            string token = Json.Str(Json.Pick(body, "token"), "");
            int offset = (int)Math.Min(int.MaxValue, Math.Max(0, Json.Long(Json.Pick(body, "offset"))));
            Scan scan;
            lock (ScanGate)
            {
                if (!ScanReaders.TryGetValue(token, out var reader)) return new { cancelled = true };
                reader.Expires = DateTime.UtcNow.AddMinutes(10);
                scan = reader.Scan;
            }
            Dictionary<string, object> result;
            try { result = await scan.Work.ConfigureAwait(false); }
            catch (OperationCanceledException) { return new { cancelled = true }; }
            lock (ScanGate)
                if (!ScanReaders.ContainsKey(token)) return new { cancelled = true };
            var items = (List<object>)result["items"];
            var reply = new Dictionary<string, object>(result);
            var batch = new List<object>();
            int payload = 0;
            for (int i = offset; i < items.Count && batch.Count < 48; i++)
            {
                var item = (Dictionary<string, object>)items[i];
                int size = item.Values.OfType<string>().Sum(value => value.Length);
                if (batch.Count > 0 && payload + size > 320 * 1024) break;
                batch.Add(item);
                payload += size;
            }
            reply["items"] = batch;
            reply["totalItems"] = items.Count;
            reply["nextOffset"] = (long)offset + batch.Count;
            return reply;
        }

        internal static object ReleaseScan(Dictionary<string, object> body)
        {
            lock (ScanGate) ReleaseScanLocked(Json.Str(Json.Pick(body, "token"), ""), Json.Bool(Json.Pick(body, "cancel")));
            return new { ok = true };
        }

        private static void ReleaseScanLocked(string token, bool cancel)
        {
            if (!ScanReaders.TryGetValue(token, out var reader)) return;
            ScanReaders.Remove(token);
            if (--reader.Scan.Readers == 0 && cancel && !reader.Scan.Work.IsCompleted)
                reader.Scan.Stop.Cancel();
        }

        private sealed class ModMetaEntry
        {
            internal long Size;
            internal long Modified;
            internal string Revision;
            internal LocalMeta Meta;
        }

        // FileBasicInfo.ChangeTime changes even if a copy restores LastWriteTime.
        // FileIdInfo distinguishes atomic replacements on the same volume.
        [StructLayout(LayoutKind.Sequential)]
        private struct ModBasicInfo
        {
            internal long Created, Accessed, Written, Changed;
            internal uint Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ModFileId
        {
            internal ulong Volume, Low, High;
        }

        [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
        private static extern bool GetModBasicInfo(SafeFileHandle file, int infoClass, out ModBasicInfo info, int size);

        [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
        private static extern bool GetModFileId(SafeFileHandle file, int infoClass, out ModFileId info, int size);

        private static string ModRevision(FileStream stream, out long modified, out long changed)
        {
            modified = changed = 0;
            if (Environment.OSVersion.Platform != PlatformID.Win32NT) return null;
            var handle = stream.SafeFileHandle;
            if (!GetModBasicInfo(handle, 0 /* FileBasicInfo */, out var basic, Marshal.SizeOf(typeof(ModBasicInfo)))
                || basic.Changed <= 0 || basic.Written < 0
                || !GetModFileId(handle, 18 /* FileIdInfo */, out var id, Marshal.SizeOf(typeof(ModFileId)))
                || (id.High == 0 && id.Low == 0)) return null;
            modified = DateTime.FromFileTimeUtc(basic.Written).Ticks;
            changed = basic.Changed;
            return id.Volume.ToString("X16") + id.High.ToString("X16") + id.Low.ToString("X16") + changed.ToString("X16");
        }

        private static readonly object MetaGate = new object();
        private static readonly SemaphoreSlim JarSlots = new SemaphoreSlim(2);
        // A directory can contain hundreds of Base64 icons. Limit the retained
        // UTF-16 icon payload as well as the directory count, oldest scan first.
        private const long ModIconCharBudget = 8L * 1024 * 1024;
        private sealed class ModMetaSnapshot
        {
            internal string Path;
            internal Dictionary<string, ModMetaEntry> Entries;
            internal long IconChars;
        }
        private static readonly List<ModMetaSnapshot> ModMetaMemory = new List<ModMetaSnapshot>(6);

        private static void RememberModMetadata(string path, Dictionary<string, ModMetaEntry> entries)
        {
            long chars = entries.Values.Sum(entry => (long)(entry.Meta?.Icon?.Length ?? 0));
            lock (MetaGate)
            {
                ModMetaMemory.RemoveAll(s => StringComparer.OrdinalIgnoreCase.Equals(s.Path, path));
                // Oversized snapshots still participate in normal disk caching.
                if (chars > ModIconCharBudget) return;
                long total = chars + ModMetaMemory.Sum(s => s.IconChars);
                while (ModMetaMemory.Count >= 6 || total > ModIconCharBudget)
                {
                    total -= ModMetaMemory[0].IconChars;
                    ModMetaMemory.RemoveAt(0);
                }
                ModMetaMemory.Add(new ModMetaSnapshot { Path = path, Entries = entries, IconChars = chars });
            }
        }

        private static Dictionary<string, ModMetaEntry> ScanModMetadata(string dir, string id, string[] paths, CancellationToken cancellation)
        {
            var started = Stopwatch.StartNew();
            string identity = Path.GetFullPath(Store.McDir).ToUpperInvariant() + "\n"
                + id.ToUpperInvariant() + "\n" + Path.GetFullPath(dir).ToUpperInvariant();
            string cacheFile;
            using (var sha = System.Security.Cryptography.SHA256.Create())
                cacheFile = Path.Combine(Store.AppDir, "mod-metadata-v2",
                    BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(identity))).Replace("-", "") + ".json");
            Dictionary<string, ModMetaEntry> previous;
            lock (MetaGate)
                previous = ModMetaMemory.Find(s => StringComparer.OrdinalIgnoreCase.Equals(s.Path, cacheFile))?.Entries;
            bool fromMemory = previous != null;
            if (previous == null) previous = LoadModMetadata(cacheFile);
            int parsed = 0, reused = 0;
            var rows = new ModMetaEntry[paths.Length];
            Parallel.For(0, paths.Length, new ParallelOptions { CancellationToken = cancellation, MaxDegreeOfParallelism = 2 }, i =>
            {
                string path = paths[i];
                try
                {
                    if (!File.Exists(path)) return;
                    JarSlots.Wait(cancellation);
                    try
                    {
                        // Pin one read-only handle for both the identity check and ZIP read.
                        // No full-file hash or ZIP parsing is needed on a stable hit.
                        using (var file = File.OpenRead(path))
                        {
                            long size = file.Length;
                            string revision = ModRevision(file, out var modified, out var changed);
                            if (revision != null && previous.TryGetValue(Path.GetFileName(path), out var old)
                                && old.Size == size && old.Modified == modified && old.Revision == revision)
                            {
                                rows[i] = old;
                                Interlocked.Increment(ref reused);
                                return;
                            }
                            Interlocked.Increment(ref parsed);
                            var meta = ReadModArchive(() => new ZipArchive(file, ZipArchiveMode.Read, true), true);
                            // Keep the snapshot complete, but mark a just-written entry
                            // provisional. Another in-place write could share its Windows
                            // clock tick, so only a subsequent stable scan may promote it.
                            if (meta.ParseFailed) revision = null;
                            else if (revision != null && changed > DateTime.UtcNow.ToFileTimeUtc() - 16 * TimeSpan.TicksPerMillisecond)
                                revision = "pending:" + revision;
                            rows[i] = new ModMetaEntry { Size = size, Modified = modified, Revision = revision, Meta = meta };
                        }
                    }
                    finally { JarSlots.Release(); }
                }
                catch (IOException) { rows[i] = null; }
                catch (UnauthorizedAccessException) { rows[i] = null; }
                catch (FormatException) { rows[i] = null; }
                catch (ArgumentException) { rows[i] = null; }
            });
            var next = new Dictionary<string, ModMetaEntry>(StringComparer.OrdinalIgnoreCase);
            var result = new Dictionary<string, ModMetaEntry>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < paths.Length; i++)
            {
                if (rows[i] == null) continue;
                result[paths[i]] = rows[i];
                if (rows[i].Revision != null) next[Path.GetFileName(paths[i])] = rows[i];
            }
            cancellation.ThrowIfCancellationRequested();
            RememberModMetadata(cacheFile, next);
            if (next.Count != previous.Count || next.Any(p => !previous.TryGetValue(p.Key, out var old) || !ReferenceEquals(old, p.Value)))
                SaveModMetadata(cacheFile, next);
            Geode.Core.Log.Info("[mod-content-scan] id=" + id + " files=" + paths.Length + " parsed=" + parsed
                + " reused=" + reused
                + " source=" + (fromMemory ? "memory" : previous.Count > 0 ? "disk" : "cold")
                + " elapsedMs=" + started.ElapsedMilliseconds);
            return result;
        }

        private static Dictionary<string, ModMetaEntry> LoadModMetadata(string path)
        {
            var result = new Dictionary<string, ModMetaEntry>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length > 96L * 1024 * 1024) return result;
                foreach (var pair in Json.Obj(Json.Parse(File.ReadAllText(path))))
                {
                    var item = Json.Obj(pair.Value);
                    if (item == null || !long.TryParse(Json.Str(Json.Pick(item, "stamp")), out var stamp)) continue;
                    string revision = Json.Str(Json.Pick(item, "revision"));
                    if (string.IsNullOrEmpty(revision)) continue; // Legacy size/mtime-only entry.
                    result[pair.Key] = new ModMetaEntry
                    {
                        Size = Json.Long(Json.Pick(item, "size"), -1), Modified = stamp, Revision = revision,
                        Meta = new LocalMeta { Id = Json.Str(Json.Pick(item, "id")), Name = Json.Str(Json.Pick(item, "name")),
                            Version = Json.Str(Json.Pick(item, "version")), Icon = Json.Str(Json.Pick(item, "icon")) },
                    };
                }
            }
            catch { result.Clear(); }
            return result;
        }

        private static void SaveModMetadata(string path, Dictionary<string, ModMetaEntry> entries)
        {
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(temp, Json.Stringify(entries.ToDictionary(p => p.Key, p => (object)new Dictionary<string, object>
                {
                    { "stamp", p.Value.Modified.ToString() }, { "revision", p.Value.Revision },
                    { "size", p.Value.Size }, { "id", p.Value.Meta.Id },
                    { "name", p.Value.Meta.Name }, { "version", p.Value.Meta.Version }, { "icon", p.Value.Meta.Icon },
                })), new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            catch { }
            finally { try { File.Delete(temp); } catch { } }
        }
    }
}
