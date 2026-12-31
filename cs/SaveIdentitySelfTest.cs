using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Geode.Core;
using static Pel.IdentitySelfTest;

namespace Pel
{
    internal static class SaveIdentitySelfTest
    {
        private static void Int(Stream s, int v)
        {
            foreach (int shift in new[] { 24, 16, 8, 0 }) s.WriteByte((byte)(v >> shift));
        }
        private static void Tag(Stream s, int type, string name)
        {
            var bytes = Encoding.ASCII.GetBytes(name);
            s.WriteByte((byte)type); s.WriteByte(0); s.WriteByte((byte)bytes.Length); s.Write(bytes, 0, bytes.Length);
        }
        private static void Str(Stream s, string name, string value)
        {
            Tag(s, 8, name);
            byte[] bytes = Encoding.ASCII.GetBytes(value);
            s.WriteByte(0); s.WriteByte((byte)bytes.Length); s.Write(bytes, 0, bytes.Length);
        }
        private static void Stack(Stream s, string id, int slot, int count, bool modern)
        {
            if (slot != 999) { Tag(s, 1, "Slot"); s.WriteByte(unchecked((byte)slot)); }
            Str(s, "id", id);
            if (modern) { Tag(s, 3, "count"); Int(s, count); }
            else { Tag(s, 1, "Count"); s.WriteByte((byte)count); }
            s.WriteByte(0);
        }
        private static byte[] Fixture(string uuid, int version, bool level)
        {
            string hex = uuid.Replace("-", "");
            var bytes = Enumerable.Range(0, 16).Select(i => Convert.ToByte(hex.Substring(2 * i, 2), 16)).ToArray();
            using (var buffer = new MemoryStream())
            {
                using (var gz = new GZipStream(buffer, CompressionMode.Compress, true))
                {
                    Tag(gz, 10, "");
                    if (level)
                    {
                        Tag(gz, 10, "Data"); Tag(gz, 3, "DataVersion"); Int(gz, version);
                        if (version < 4786) Tag(gz, 10, "Player");
                    }
                    if (version < 2566)
                    {
                        Tag(gz, 4, "UUIDMost"); gz.Write(bytes, 0, 8);
                        Tag(gz, 4, "UUIDLeast"); gz.Write(bytes, 8, 8);
                    }
                    else
                    {
                        Tag(gz, 11, level && version >= 4786 ? "singleplayer_uuid" : "UUID");
                        Int(gz, 4); gz.Write(bytes, 0, bytes.Length);
                    }
                    if (!level || version < 4786)
                    {
                        bool modern = version >= 4786;
                        Tag(gz, 3, "XpLevel"); Int(gz, 36);
                        Tag(gz, 3, "SelectedItemSlot"); Int(gz, 2);
                        Tag(gz, 5, "Health"); Int(gz, BitConverter.ToInt32(BitConverter.GetBytes(17.5f), 0));
                        if (version < 2566) { Tag(gz, 3, "Dimension"); Int(gz, -1); }
                        else Str(gz, "Dimension", "minecraft:the_nether");
                        Tag(gz, 9, "Pos"); gz.WriteByte(6); Int(gz, 3);
                        foreach (double pos in new[] { -12.5, 64, 10 })
                        { long bits = BitConverter.DoubleToInt64Bits(pos); Int(gz, (int)(bits >> 32)); Int(gz, (int)bits); }
                        Tag(gz, 9, "Inventory"); gz.WriteByte(10); Int(gz, modern ? 1 : 2);
                        Stack(gz, "minecraft:bread", 2, 4, modern);
                        if (modern) { Tag(gz, 10, "equipment"); Tag(gz, 10, "head"); Stack(gz, "minecraft:iron_helmet", 999, 1, true); gz.WriteByte(0); }
                        else Stack(gz, "minecraft:iron_helmet", 103, 1, false);
                        Tag(gz, 9, "EnderItems"); gz.WriteByte(10); Int(gz, 1);
                        Stack(gz, "minecraft:diamond", 0, 2, modern);
                    }
                    if (level && version < 4786) gz.WriteByte(0);
                    if (level) gz.WriteByte(0);
                    gz.WriteByte(0);
                }
                return buffer.ToArray();
            }
        }

        internal static void Run(string id, string gameRoot, Account old, Account offlineTarget)
        {
            string source = OfflineIdentity.LaunchUuid(old);
            var microsoftFixture = new Account {
                Kind = "microsoft", Name = "FixtureMsa", Uuid = "15113dd4f2204fb796064361c7d467da"
            };
            Accounts.Upsert(microsoftFixture);
            Reject(() => Rpc("accounts/offline/preview", new Dictionary<string, object> { ["id"] = microsoftFixture.Id }), "Microsoft identity edit");
            foreach (int version in new[] { 1343, 3953, 4790 })
            {
                var target = version == 3953 ? microsoftFixture : offlineTarget;
                string destination = OfflineIdentity.Normalize(target.Uuid);
                string name = "fixture-" + version;
                string world = Path.Combine(gameRoot, "saves", name);
                string playerDir = Path.Combine(world, version >= 4786 ? "players/data" : "playerdata");
                string statsDir = Path.Combine(world, version >= 4786 ? "players/stats" : "stats");
                string advancementsDir = Path.Combine(world, version >= 4786 ? "players/advancements" : "advancements");
                foreach (var dir in new[] { playerDir, statsDir, advancementsDir }) Directory.CreateDirectory(dir);
                var level = Fixture(source, version, true);
                var player = Fixture(source, version, false);
                string src = Path.Combine(playerDir, source + ".dat"), dst = Path.Combine(playerDir, destination + ".dat");
                string lockFile = Path.Combine(world, "session.lock");
                File.WriteAllBytes(lockFile, new byte[] { 1 });
                File.WriteAllBytes(Path.Combine(world, "level.dat"), level);
                File.WriteAllBytes(Path.Combine(world, "level.dat_old"), level);
                File.WriteAllBytes(src, player);
                File.WriteAllBytes(src + "_old", player);
                File.WriteAllText(Path.Combine(statsDir, source + ".json"), version == 1343
                    ? "{\"stat.playOneMinute\":2016000}" : "{\"stats\":{\"minecraft:custom\":{\"minecraft:play_time\":2016000}}}");
                File.WriteAllText(Path.Combine(advancementsDir, source + ".json"), "{}");
                var body = new Dictionary<string, object> { ["id"] = id, ["name"] = name, ["source"] = source, ["targetAccount"] = target.Id };
                string Route(string op) => "version/save-identity/" + op;
                var scan = Rpc(Route("scan"), body);
                Require(Json.Str(Json.Pick(scan, "host")) == source, "scan host");
                var profile = Json.Pick(Json.Arr(Json.Pick(scan, "players")).Single(), "profile");
                var info = Json.Pick(profile, "data");
                Require(Json.Long(Json.Pick(info, "level")) == 36 && Json.Num(Json.Pick(info, "health")) == 17.5 &&
                    Json.Long(Json.Pick(info, "backpackUsed")) == 1 && Json.Str(Json.Pick(info, "dimension")) == "minecraft:the_nether" &&
                    Json.Num(Json.Arr(Json.Pick(info, "position"))[0]) == -12.5 && Json.Long(Json.Pick(profile, "playTicks")) == 2016000,
                    "preview player stats");
                Require(Json.Str(Json.Pick(Json.Arr(Json.Pick(info, "backpack")).Single(), "id")) == "minecraft:bread" &&
                    Json.Arr(Json.Pick(info, "equipment")).Select(i => Json.Str(Json.Pick(i, "equipment"))).SequenceEqual(new[] { "head", "mainhand" }) &&
                    Json.Long(Json.Pick(Json.Arr(Json.Pick(info, "ender")).Single(), "count")) == 2,
                    "legacy and modern inventory preview");
                Require(Json.Long(Json.Pick(Rpc(Route("inspect"), body), "lastModified")) > 0, "read-only player details");
                var preview = Rpc(Route("preview"), body);
                Require(Json.Arr(Json.Pick(preview, "files")).Length == 6 && !Directory.Exists(Path.Combine(world, ".pel-player-identity")), "read-only preview");
                body["revision"] = Json.Pick(preview, "revision");
                Reject(() => Rpc(Route("commit"), body), "unconfirmed migration");
                body["confirmed"] = true;
                using (File.Open(lockFile, FileMode.Open, FileAccess.Read, FileShare.None))
                    Reject(() => Rpc(Route("commit"), body), "live lock");
                File.WriteAllText(dst, "conflict");
                Reject(() => Rpc(Route("commit"), body), "target collision");
                Require(File.ReadAllText(dst) == "conflict", "target collision preserved");
                File.Delete(dst);
                File.WriteAllText(Path.Combine(world, ".pel-player-identity"), "test backup failure");
                Reject(() => Rpc(Route("commit"), body), "backup creation failed");
                Require(File.ReadAllBytes(src).SequenceEqual(player) && !File.Exists(dst), "backup prerequisite");
                File.Delete(Path.Combine(world, ".pel-player-identity"));
                string stats = Path.Combine(statsDir, source + ".json");
                byte[] statsBefore = File.ReadAllBytes(stats);
                File.WriteAllText(stats, "{\"changed\":true}");
                Reject(() => Rpc(Route("commit"), body), "stale preview");
                File.WriteAllBytes(stats, statsBefore);
                // The source can be read and backed up, but deletion fails after
                // staging a destination. The transactional failure must remove it.
                using (File.Open(src, FileMode.Open, FileAccess.Read, FileShare.Read))
                    Reject(() => Rpc(Route("commit"), body), "partial migration failure");
                Require(File.ReadAllBytes(src).SequenceEqual(player) && !File.Exists(dst) &&
                    File.ReadAllBytes(Path.Combine(world, "level.dat")).SequenceEqual(level), "automatic failure recovery");
                var migrated = Rpc(Route("commit"), body);
                body["backup"] = Json.Pick(migrated, "backup");
                Require(!File.Exists(src) && File.Exists(dst + "_old") &&
                    new PlayerNbtIdentity(File.ReadAllBytes(dst)).Uuid("") == destination, "player sidecars moved");
                Require(Json.Str(Json.Pick(Rpc(Route("scan"), body), "host")) == destination, "host migrated");
                var output = File.ReadAllBytes(dst);
                File.WriteAllText(dst, "changed after migration");
                Reject(() => Rpc(Route("rollback"), body), "rollback protects new progress");
                Require(File.ReadAllText(dst) == "changed after migration", "progress preserved");
                File.WriteAllBytes(dst, output);
                Rpc(Route("rollback"), body);
                Require(!File.Exists(dst) && File.ReadAllBytes(src).SequenceEqual(player) &&
                    File.ReadAllBytes(Path.Combine(world, "level.dat")).SequenceEqual(level), "byte-exact rollback");
                Require(AccountStore.ReadCurrent() != null && Accounts.Find(target.Id).Uuid == target.Uuid, "migration does not edit account");
            }
        }
    }
}
