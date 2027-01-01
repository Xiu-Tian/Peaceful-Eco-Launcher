using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Geode.Core;

namespace Pel
{
    // Only these fields cross the room boundary. Never serialize a ConfigurationTarget,
    // a filename, account data or a download URL into a peer message.
    internal sealed class RoomMod
    {
        public string id, version, hash;
        // Optional provider hints stay outside the original SHA-512 inventory revision.
        // Old peers can still verify and compare the manifest without knowing these fields.
        internal string Sha1;
        internal string LocalName; // Local scan only; not serialized or populated from the network.
        internal uint Fingerprint;
        internal long Size;

        internal void ReadCurseHints(object item)
        {
            string sha1 = Json.Pick(item, "sha1") as string;
            long fingerprint = Json.Long(Json.Pick(item, "fingerprint"), -1);
            long size = Json.Long(Json.Pick(item, "size"), -1);
            if (sha1 == null || sha1.Length != 40 || !sha1.All(Uri.IsHexDigit)
                || fingerprint < 0 || fingerprint > uint.MaxValue || size <= 0 || size > 512L * 1024 * 1024) return;
            Sha1 = sha1.ToLowerInvariant();
            Fingerprint = (uint)fingerprint;
            Size = size;
        }
    }

    internal sealed class RoomInventory
    {
        public string mc, loader, loaderVersion;
        public RoomMod[] mods;
        internal const int Limit = 1500;

        internal object Wire()
        {
            var extended = new { mc, loader, loaderVersion, mods = mods.Select(m => new {
                m.id, m.version, m.hash, sha1 = m.Sha1, fingerprint = m.Fingerprint, size = m.Size
            }).ToArray() };
            if (Encoding.UTF8.GetByteCount(Json.Stringify(extended)) > 760 * 1024) return this;
            return extended;
        }

        internal string Revision()
        {
            byte[] bytes = Encoding.UTF8.GetBytes(Json.Stringify(this));
            if (bytes.Length > 760 * 1024) throw new InvalidDataException("模组清单过大，无法共享。");
            using var sha = SHA256.Create();
            return U.Hex(sha.ComputeHash(bytes));
        }

        internal static string Label(string value)
        {
            if (value == null || value.Length > 96 || value.Any(c => char.IsControl(c)
                || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format)) return "";
            return value.Trim();
        }

        internal static string ModId(string value)
        {
            value = Label(value);
            return value.All(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '.') ? value.ToLowerInvariant() : "";
        }

        internal static RoomInventory Parse(object raw)
        {
            string Field(object v, string key) => Label(Json.Pick(v, key) as string);
            if (!(Json.Pick(raw, "mods") is object[] items) || items.Length > Limit) throw new InvalidDataException();
            var mods = new List<RoomMod>();
            foreach (object item in items)
            {
                string id = Field(item, "id"), hash = Json.Pick(item, "hash") as string;
                if (ModId(id) != id || hash == null || hash.Length != 128 || !hash.All(Uri.IsHexDigit))
                    throw new InvalidDataException();
                var mod = new RoomMod { id = id, version = Field(item, "version"), hash = hash.ToLowerInvariant() };
                mod.ReadCurseHints(item);
                mods.Add(mod);
            }
            return new RoomInventory { mc = Field(raw, "mc"), loader = Field(raw, "loader"),
                loaderVersion = Field(raw, "loaderVersion"), mods = mods.ToArray() };
        }
    }

    internal sealed class RoomScan
    {
        internal ConfigurationTarget Target;
        internal RoomInventory Data;
        internal string Revision;
        internal readonly HashSet<string> Disabled = new HashSet<string>();
        internal bool Running;

        internal sealed class Cached
        {
            internal long Size, Time;
            internal RoomMod Mod;
        }

        internal static RoomScan Read(ConfigurationTarget target, Dictionary<string, Cached> cache, Func<bool> cancelled, bool includeCurse = true)
        {
            var data = new RoomInventory { mc = RoomInventory.Label(target.McVersion), loader = RoomInventory.Label(target.Loader),
                loaderVersion = RoomInventory.Label(target.LoaderVersion) };
            var scan = new RoomScan { Target = target, Data = data, Running = ConfigurationTargets.IsRunning(target) };
            string root = Path.Combine(target.GameDir, "mods");
            var mods = new List<RoomMod>();
            var next = new Dictionary<string, Cached>(StringComparer.OrdinalIgnoreCase);
            if (data.loader != "vanilla" && Directory.Exists(root))
            {
                ModUpdates.EnsureDirectory(root);
                foreach (var file in new DirectoryInfo(root).EnumerateFiles().OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
                {
                    if (cancelled()) throw new OperationCanceledException();
                    bool active = file.Name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase);
                    if (!active && !file.Name.EndsWith(".jar.pel", StringComparison.OrdinalIgnoreCase)
                        && !file.Name.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase)) continue;
                    if ((file.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("模组目录包含链接文件");
                    if (next.Count >= RoomInventory.Limit) throw new IOException("模组数量超过检测上限");
                    if (!cache.TryGetValue(file.FullName, out var entry) || entry.Time != file.LastWriteTimeUtc.Ticks || entry.Size != file.Length)
                    {
                        var mod = new RoomMod { id = "", version = "", hash = "", LocalName = file.Name };
                        using (var stream = file.OpenRead())
                        {
                            try
                            {
                                mod.id = RoomInventory.ModId(GameContent.ModIdentity(file.FullName, out string version));
                                mod.version = RoomInventory.Label(version);
                            }
                            catch (Exception) { /* Unknown jars compare by content, never by a guessed ID. */ }
                            using var sha = SHA512.Create();
                            if (active) mod.hash = U.Hex(sha.ComputeHash(stream)).ToLowerInvariant();
                            if (includeCurse && active && mod.id != "" && file.Length > 0 && file.Length <= 512L * 1024 * 1024)
                            {
                                if (cancelled()) throw new OperationCanceledException();
                                stream.Position = 0;
                                using var sha1 = SHA1.Create();
                                mod.Sha1 = U.Hex(sha1.ComputeHash(stream));
                                stream.Position = 0;
                                mod.Fingerprint = GameContent.CurseFingerprint(stream, System.Threading.CancellationToken.None);
                                mod.Size = stream.Length;
                            }
                        }
                        entry = new Cached { Time = file.LastWriteTimeUtc.Ticks, Size = file.Length, Mod = mod };
                    }
                    next.Add(file.FullName, entry);
                    if (active) mods.Add(entry.Mod);
                    else scan.Disabled.Add(entry.Mod.id);
                }
            }
            cache.Clear();
            foreach (var pair in next) cache.Add(pair.Key, pair.Value);
            data.mods = mods.OrderBy(m => m.id, StringComparer.Ordinal).ThenBy(m => m.hash, StringComparer.Ordinal).ToArray();
            scan.Revision = data.Revision();
            return scan;
        }
    }

    internal sealed class RoomDifference
    {
        public readonly List<RoomMod> missing = new List<RoomMod>(), extra = new List<RoomMod>(),
            disabled = new List<RoomMod>(), same = new List<RoomMod>(), ambiguous = new List<RoomMod>();
        public readonly List<object> changed = new List<object>();
        public readonly List<string> warnings = new List<string>();
        public readonly string blocked;

        internal RoomDifference(RoomScan scan, RoomInventory remote)
        {
            var local = scan.Data;
            if (local.mc != remote.mc || local.mc == "") warnings.Add("Minecraft 版本不一致或未知");
            if (local.loader != remote.loader || !new[] { "forge", "fabric", "quilt", "neoforge", "vanilla" }.Contains(local.loader))
                warnings.Add("加载器不同或未知");
            if (local.loaderVersion != remote.loaderVersion) warnings.Add("加载器版本不同");
            var remaining = local.mods.ToList();
            var counts = remote.mods.GroupBy(m => m.id).ToDictionary(g => g.Key, g => g.Count());
            foreach (var mod in remote.mods)
            {
                var exact = remaining.FirstOrDefault(m => m.hash == mod.hash);
                if (exact != null) { same.Add(exact); remaining.Remove(exact); continue; }
                if (mod.id == "" || counts[mod.id] != 1) { ambiguous.Add(mod); continue; }
                var other = remaining.FirstOrDefault(m => m.id == mod.id);
                if (other != null) { changed.Add(new { local = other, remote = mod }); remaining.Remove(other); }
                else if (scan.Disabled.Contains(mod.id)) disabled.Add(mod);
                else missing.Add(mod);
            }
            extra.AddRange(remaining);
            if (warnings.Count > 0) blocked = "请先统一游戏和加载器版本";
            else if (local.loader == "vanilla") blocked = "原版实例不能安装模组";
            else if (scan.Running) blocked = "退出本机游戏后再补齐，无需退出联机房间";
            else if (local.mods.Any(m => m.id == "") || scan.Disabled.Contains(""))
                blocked = "本机存在无法识别的 JAR，请先核对以免重复安装";
        }
    }
}
