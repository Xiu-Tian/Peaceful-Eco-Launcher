using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace Pel
{
    // All archive content is extracted into a private staging directory before
    // any save is moved into place. Never overwrite an existing save.
    internal static class MapInstaller
    {
        private const long MaxBytes = 20L * 1024 * 1024 * 1024;
        private static readonly Regex Device = new Regex(@"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)", RegexOptions.IgnoreCase);
        // Extended paths avoid the legacy MAX_PATH limit in deeply nested datapacks.
        internal static string ExtendedPath(string path)
        {
            string full = Path.GetFullPath(path);
            if (full.StartsWith(@"\\?\", StringComparison.Ordinal)) return full;
            return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full.Substring(2) : @"\\?\" + full;
        }
        internal static string SafeRelative(string path)
        {
            path = (path ?? "").Replace('\\', '/');
            if (path.Length == 0 || path.StartsWith("/") || path.Length > 1024) throw new IOException("无效压缩包路径");
            string clean = path.TrimEnd('/');
            foreach (string part in clean.Split('/'))
                if (part.Length == 0 || part == "." || part == ".." || part.EndsWith(".") || part.EndsWith(" ") ||
                    part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || part.Contains(":") || Device.IsMatch(part))
                    throw new IOException("压缩包包含不安全路径");
            return clean;
        }

        internal static void ValidateWorld(string sub, int targetDataVersion, bool allowNewer)
        {
            string level = Path.Combine(sub, "level.dat");
            if (!File.Exists(level) || (File.GetAttributes(level) & FileAttributes.ReparsePoint) != 0 || new FileInfo(level).Length > PlayerNbtIdentity.Limit)
                throw new IOException("level.dat 无效");
            var nbt = new PlayerNbtIdentity(File.ReadAllBytes(level));
            if (!nbt.HasWorldData) throw new IOException("level.dat 缺少有效世界数据");
            if (targetDataVersion >= 0 && nbt.DataVersion > targetDataVersion && !allowNewer)
                throw new IOException("地图 DataVersion 高于目标版本。请确认风险后允许安装较新地图。");
        }

        internal static string[] Install(string archive, string saves, bool rename, CancellationToken ct, Action<string> phase = null,
            int targetDataVersion = -1, bool allowNewer = false, Action<long, long> progress = null)
        {
            AppContext.SetSwitch("Switch.System.IO.UseLegacyPathHandling", false);
            AppContext.SetSwitch("Switch.System.IO.BlockLongPaths", false);
            string ioSaves = ExtendedPath(saves);
            Directory.CreateDirectory(ioSaves);
            string stage = Path.Combine(ioSaves, ".pel-map-" + Guid.NewGuid().ToString("N"));
            var committed = new List<string>();
            Directory.CreateDirectory(stage);
            try
            {
                using (var zip = ZipFile.OpenRead(archive))
                {
                    if (zip.Entries.Count > 200000) throw new IOException("压缩包文件数量超出限制");
                    var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
                    long total = 0;
                    foreach (var entry in zip.Entries)
                    {
                        ct.ThrowIfCancellationRequested();
                        string path = SafeRelative(entry.FullName);
                        if ((entry.ExternalAttributes >> 16 & 0xF000) == 0xA000 ||
                            (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                            throw new IOException("压缩包包含符号链接");
                        if (entries.ContainsKey(path)) throw new IOException("压缩包包含重复路径");
                        entries.Add(path, entry);
                        if (entry.Length < 0 || entry.Length > MaxBytes - total) throw new IOException("解压大小超出限制");
                        total += entry.Length;
                        if (entry.Length > 1024 * 1024 && entry.CompressedLength > 0 &&
                            entry.Length / entry.CompressedLength > 1000) throw new IOException("压缩比异常");
                    }
                    var roots = entries.Where(e => e.Key.Equals("level.dat", StringComparison.OrdinalIgnoreCase) ||
                        e.Key.EndsWith("/level.dat", StringComparison.OrdinalIgnoreCase))
                        .Select(e => e.Key.Length == 9 ? "" : e.Key.Substring(0, e.Key.Length - 10)).OrderBy(s => s.Length).ToList();
                    if (roots.Count == 0) throw new IOException("未找到 level.dat，无法识别世界存档");
                    if (roots.Count > 100) throw new IOException("单次导入的地图数量不能超过 100");
                    for (int i = 0; i < roots.Count; i++)
                        for (int j = i + 1; j < roots.Count; j++)
                            if (roots[i].Length == 0 || roots[j].StartsWith(roots[i] + "/", StringComparison.OrdinalIgnoreCase))
                                throw new IOException("存档目录相互嵌套，无法安全识别");
                    phase?.Invoke("解压并校验地图");
                    long extracted = 0, reported = 0;
                    long extractTotal = entries.Where(e => roots.Any(root => root.Length == 0 ||
                        e.Key.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))).Sum(e => e.Value.Length);
                    var staged = new List<Tuple<string, string>>();
                    foreach (string root in roots)
                    {
                        ct.ThrowIfCancellationRequested();
                        string sub = Path.Combine(stage, Guid.NewGuid().ToString("N"));
                        Directory.CreateDirectory(sub);
                        string prefix = root.Length == 0 ? "" : root + "/";
                        foreach (var pair in entries)
                        {
                            if (!pair.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                            string relative = pair.Key.Substring(prefix.Length);
                            if (relative.Length == 0) continue;
                            // Every component has already passed SafeRelative.
                            string dest = Path.Combine(sub, relative.Replace('/', Path.DirectorySeparatorChar));
                            if (!dest.StartsWith(sub + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new IOException("路径越界");
                            bool directory = pair.Value.FullName.EndsWith("/") || pair.Value.FullName.EndsWith("\\");
                            if (directory) { Directory.CreateDirectory(dest); continue; }
                            Directory.CreateDirectory(Path.GetDirectoryName(dest));
                            using (var input = pair.Value.Open())
                            using (var output = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                            {
                                var buffer = new byte[81920]; int n; long written = 0;
                                while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
                                {
                                    ct.ThrowIfCancellationRequested(); written += n;
                                    if (written > pair.Value.Length) throw new IOException("压缩包长度异常");
                                    output.Write(buffer, 0, n);
                                    extracted += n;
                                    if (extracted - reported >= 1024 * 1024)
                                    { reported = extracted; progress?.Invoke(extracted, extractTotal); }
                                }
                                if (written != pair.Value.Length) throw new IOException("压缩包文件不完整");
                            }
                        }
                        ValidateWorld(sub, targetDataVersion, allowNewer);
                        string name = root.Length == 0 ? Path.GetFileNameWithoutExtension(archive) : root.Split('/').Last();
                        SafeRelative(name);
                        staged.Add(Tuple.Create(sub, name));
                    }
                    progress?.Invoke(extracted, extractTotal);
                    ct.ThrowIfCancellationRequested();
                    phase?.Invoke("提交地图到存档目录");
                    foreach (var item in staged)
                    {
                        ct.ThrowIfCancellationRequested();
                        string ioTarget = Path.Combine(ioSaves, item.Item2);
                        if (rename)
                        {
                            int suffix = 2;
                            while (Directory.Exists(ioTarget) || File.Exists(ioTarget))
                            {
                                string name = item.Item2 + " (" + suffix++ + ")";
                                ioTarget = Path.Combine(ioSaves, name);
                            }
                        }
                        if (Directory.Exists(ioTarget) || File.Exists(ioTarget)) throw new IOException("同名存档已存在，请选择重命名安装：" + item.Item2);
                        Directory.Move(item.Item1, ioTarget);
                        committed.Add(ioTarget);
                    }
                }
                return committed.Select(p => p.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)
                    ? @"\\" + p.Substring(8) : p.Substring(4)).ToArray();
            }
            catch
            {
                foreach (string path in committed) { try { Directory.Delete(path, true); } catch { } }
                throw;
            }
            finally { try { if (Directory.Exists(stage)) Directory.Delete(stage, true); } catch { } }
        }
    }
}
