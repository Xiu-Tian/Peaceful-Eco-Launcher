using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace Pel
{
    // Index only the vanilla identity and preview paths; skip unrelated
    // payloads without decoding/re-encoding (including modified UTF-8 strings).
    internal sealed class PlayerNbtIdentity
    {
        internal const int Limit = 16 * 1024 * 1024;
        private readonly byte[] data;
        private int position, budget = 2000000;
        private readonly Dictionary<string, Tag> tags = new Dictionary<string, Tag>(StringComparer.Ordinal);
        private sealed class Tag { internal int Type, Start; }
        private static readonly HashSet<string> PlayerFields = new HashSet<string>(StringComparer.Ordinal) {
            "DataVersion", "UUID", "UUIDMost", "UUIDLeast", "Inventory", "EnderItems", "equipment",
            "XpLevel", "Health", "Dimension", "Pos", "SelectedItemSlot"
        };
        private static readonly string[] EquipmentSlots = { "head", "chest", "legs", "feet", "offhand" };
        private static InvalidDataException Bad() => new InvalidDataException("NBT 损坏、过大或玩家身份结构不受支持");

        internal PlayerNbtIdentity(byte[] compressed)
        {
            using (var input = new MemoryStream(compressed))
            using (var gz = new GZipStream(input, CompressionMode.Decompress))
            using (var output = new MemoryStream())
            {
                var buffer = new byte[8192];
                int n;
                while ((n = gz.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (output.Length + n > Limit) throw Bad();
                    output.Write(buffer, 0, n);
                }
                data = output.ToArray();
            }
            if (Byte() != 10) throw Bad();
            Skip(Short());
            Read(10, "", 0);
            if (position != data.Length) throw Bad();
        }

        private int Byte() { int i = position; Skip(1); return data[i]; }
        private int Short() => (Byte() << 8) | Byte();
        private int Int() => (Byte() << 24) | (Byte() << 16) | (Byte() << 8) | Byte();
        private void Skip(long n) { if (n < 0 || n > data.Length - position) throw Bad(); position += (int)n; }
        private void Read(int type, string path, int depth)
        {
            if (depth > 64 || --budget < 0) throw Bad();
            if (path != null && path != "")
            {
                if (tags.ContainsKey(path)) throw Bad();
                tags.Add(path, new Tag { Type = type, Start = position });
            }
            switch (type)
            {
                case 1: Skip(1); break;
                case 2: Skip(2); break;
                case 3: case 5: Skip(4); break;
                case 4: case 6: Skip(8); break;
                case 7: Skip(Int()); break;
                case 8: Skip(Short()); break;
                case 9:
                    int element = Byte(), count = Int();
                    if (count < 0 || count > budget || element > 12 || (element == 0 && count != 0)) throw Bad();
                    bool items = element == 10 && (path == "Inventory" || path == "EnderItems" ||
                        path == "Data/Player/Inventory" || path == "Data/Player/EnderItems");
                    for (int i = 0; i < count; i++) Read(element, items && i < 128 ? path + "/" + i : null, depth + 1);
                    break;
                case 10:
                    int child;
                    while ((child = Byte()) != 0)
                    {
                        int length = Short(), start = position;
                        Skip(length);
                        string childPath = null;
                        if (path != null)
                        {
                            string key = Encoding.ASCII.GetString(data, start, length);
                            string playerPath = path.StartsWith("Data/Player/", StringComparison.Ordinal) ? path.Substring(12) : path;
                            if ((path == "" && key == "Data") ||
                                (path == "Data" && (key == "Player" || key == "DataVersion" || key == "singleplayer_uuid")) ||
                                ((path == "" || path == "Data/Player") && PlayerFields.Contains(key)) ||
                                (playerPath == "equipment" && EquipmentSlots.Contains(key)) ||
                                ((playerPath.StartsWith("Inventory/", StringComparison.Ordinal) ||
                                  playerPath.StartsWith("EnderItems/", StringComparison.Ordinal) ||
                                  playerPath.StartsWith("equipment/", StringComparison.Ordinal)) &&
                                 playerPath.Count(c => c == '/') == 1 && (key == "id" || key == "Slot" || key == "Count" || key == "count")))
                                childPath = path == "" ? key : path + "/" + key;
                        }
                        Read(child, childPath, depth + 1);
                    }
                    break;
                case 11: Skip(4L * Int()); break;
                case 12: Skip(8L * Int()); break;
                default: throw Bad();
            }
        }

        private int GetInt(int at) => (data[at] << 24) | (data[at + 1] << 16) | (data[at + 2] << 8) | data[at + 3];
        internal bool HasWorldData => tags.TryGetValue("Data", out var dataTag) && dataTag.Type == 10;
        internal int DataVersion => tags.TryGetValue("Data/DataVersion", out var t) && t.Type == 3 ? GetInt(t.Start) : -1;
        internal bool Has(string key) => tags.ContainsKey(key);
        internal int? Slots(string key)
            => tags.TryGetValue(key, out var t) && t.Type == 9 ? (int?)GetInt(t.Start + 1) : null;

        private long GetLong(int at) => ((long)GetInt(at) << 32) | (uint)GetInt(at + 4);
        private double? Number(string key)
        {
            if (!tags.TryGetValue(key, out var t)) return null;
            int p = t.Start;
            double n;
            switch (t.Type)
            {
                case 1: n = (sbyte)data[p]; break;
                case 2: n = (short)((data[p] << 8) | data[p + 1]); break;
                case 3: n = GetInt(p); break;
                case 5: n = BitConverter.ToSingle(BitConverter.GetBytes(GetInt(p)), 0); break;
                case 6: n = BitConverter.Int64BitsToDouble(GetLong(p)); break;
                default: return null;
            }
            return double.IsInfinity(n) || double.IsNaN(n) ? (double?)null : n;
        }
        private string StringId(string key)
        {
            if (!tags.TryGetValue(key, out var t) || t.Type != 8) return null;
            int length = (data[t.Start] << 8) | data[t.Start + 1];
            if (length == 0 || length > 160) return null;
            string value = Encoding.ASCII.GetString(data, t.Start + 2, length);
            return value.All(c => (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_' || c == '/' || c == '.' || c == '-' || c == ':')
                ? value : null;
        }
        private double[] Position(string key)
        {
            if (!tags.TryGetValue(key, out var t) || t.Type != 9 || data[t.Start] != 6 || GetInt(t.Start + 1) != 3) return null;
            var xyz = Enumerable.Range(0, 3).Select(i => BitConverter.Int64BitsToDouble(GetLong(t.Start + 5 + i * 8))).ToArray();
            return xyz.Any(v => double.IsNaN(v) || double.IsInfinity(v)) ? null : xyz;
        }
        private sealed class Item
        {
            public string id { get; set; }
            public int? count { get; set; }
            public int? slot { get; set; }
            public string equipment { get; set; }
        }
        private Item ReadItem(string key, string equipment = null)
        {
            var count = Number(key + "/count") ?? Number(key + "/Count");
            if (!Has(key) || count == 0) return null;
            string id = StringId(key + "/id");
            var legacy = Number(key + "/id");
            if (id == null && legacy.HasValue) id = "#" + legacy.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (id == "minecraft:air" || id == "air" || id == "#0") return null;
            return new Item { id = id, count = count > 0 && count <= int.MaxValue ? (int?)count.Value : null,
                slot = (int?)Number(key + "/Slot"), equipment = equipment };
        }
        private List<Item> Items(string key)
        {
            int? slots = Slots(key);
            if (!slots.HasValue || slots > 128 || (slots > 0 && data[tags[key].Start] != 10)) return null;
            return Enumerable.Range(0, slots.Value).Select(i => ReadItem(key + "/" + i)).Where(i => i != null).ToList();
        }
        internal object Preview(string prefix)
        {
            var inventory = Items(prefix + "Inventory");
            var ender = Items(prefix + "EnderItems");
            var backpack = inventory?.Where(i => i.slot >= 0 && i.slot < 36).OrderBy(i => i.slot).ToArray();
            var equipment = EquipmentSlots.Select(slot => ReadItem(prefix + "equipment/" + slot, slot)).Where(i => i != null).ToList();
            string LegacySlot(int? s) => s == 103 ? "head" : s == 102 ? "chest" : s == 101 ? "legs" : s == 100 ? "feet" : s == -106 || s == 150 ? "offhand" : null;
            foreach (var i in inventory ?? new List<Item>())
            {
                i.equipment = LegacySlot(i.slot);
                if (i.equipment != null && !equipment.Any(existing => existing.equipment == i.equipment)) equipment.Add(i);
            }
            var selectedSlot = Number(prefix + "SelectedItemSlot");
            if (selectedSlot >= 0 && selectedSlot < 9 && backpack != null)
            {
                var held = backpack.FirstOrDefault(i => i.slot == selectedSlot);
                if (held != null) equipment.Add(new Item { id = held.id, count = held.count, slot = held.slot, equipment = "mainhand" });
            }
            string dimension = StringId(prefix + "Dimension");
            if (dimension == null)
            {
                var dim = Number(prefix + "Dimension");
                dimension = dim == 0 ? "minecraft:overworld" : dim == -1 ? "minecraft:the_nether" : dim == 1 ? "minecraft:the_end" : null;
            }
            return new {
                level = Number(prefix + "XpLevel"), health = Number(prefix + "Health"),
                dimension, position = Position(prefix + "Pos"),
                backpackUsed = backpack?.Select(i => i.slot).Distinct().Count(),
                backpack, equipment = inventory != null || Has(prefix + "equipment") ? equipment : null,
                ender = ender?.OrderBy(i => i.slot).ToArray()
            };
        }

        private int[] Offsets(string prefix, bool reference)
        {
            if (prefix != "" && !reference && tags.TryGetValue("Data/Player", out var player) && player.Type != 10) throw Bad();
            tags.TryGetValue(prefix + (reference ? "singleplayer_uuid" : "UUID"), out var array);
            Tag most = null, least = null;
            if (!reference)
            {
                tags.TryGetValue(prefix + "UUIDMost", out most);
                tags.TryGetValue(prefix + "UUIDLeast", out least);
            }
            if (array != null)
            {
                if (most != null || least != null || array.Type != 11 || GetInt(array.Start) != 4) throw Bad();
                return Enumerable.Range(array.Start + 4, 16).ToArray();
            }
            if (most == null && least == null) return null;
            if (most?.Type != 4 || least?.Type != 4) throw Bad();
            return Enumerable.Range(most.Start, 8).Concat(Enumerable.Range(least.Start, 8)).ToArray();
        }

        internal string Uuid(string prefix, bool reference = false)
        {
            var offsets = Offsets(prefix, reference);
            if (offsets == null) return null;
            string uuid = Geode.Core.OfflineIdentity.Normalize(BitConverter.ToString(offsets.Select(i => data[i]).ToArray()).Replace("-", ""));
            if (uuid == null) throw Bad();
            return uuid;
        }

        internal byte[] WithUuid(string prefix, bool reference, string uuid)
        {
            byte[] copy = (byte[])data.Clone();
            var offsets = Offsets(prefix, reference);
            string hex = uuid.Replace("-", "");
            for (int i = 0; i < 16; i++) copy[offsets[i]] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
            using (var output = new MemoryStream())
            {
                using (var gz = new GZipStream(output, CompressionMode.Compress, true)) gz.Write(copy, 0, copy.Length);
                return output.ToArray();
            }
        }
    }
}
