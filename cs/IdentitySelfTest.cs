using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Geode.Core;

namespace Pel
{
    internal static class IdentitySelfTest
    {
        internal static void Require(bool result, string test)
        {
            if (!result) throw new InvalidOperationException(test);
        }

        internal static void Run()
        {
            string result;
            string root = Environment.GetEnvironmentVariable("PEL_DISTRIBUTION_ROOT") ?? AppDomain.CurrentDomain.BaseDirectory;
            try
            {
                var vectors = new Dictionary<string, string> {
                    ["Steve"] = "5627dd98-e6be-3c21-b8a8-e92344183641",
                    ["steve"] = "53909932-f794-33c0-9329-948045a4c1ce",
                    ["Notch"] = "b50ad385-829d-3141-a216-7e7d7539ba7f",
                    ["测试玩家"] = "74fa8980-f334-35d2-ad59-af30e3c2f0cb"
                };
                foreach (var v in vectors) Require(OfflineIdentity.Standard(v.Key) == v.Value, "Java vector: " + v.Key);
                var account = Accounts.CreateOffline("Steve");
                Require(account.Id != account.Uuid.Replace("-", ""), "internal ID");
                var reload = Account.FromJson(Json.Obj(Json.Parse(Json.Stringify(account.ToStorageJson()))));
                Require(reload.Id == account.Id && OfflineIdentity.LaunchUuid(reload) == vectors["Steve"], "reload invariance");
                Require(OfflineIdentity.LaunchUuid(reload) == OfflineIdentity.LaunchUuid(reload), "repeat launch");
                string historic = "F81D4FAE7DEC11D0A76500A0C91E6BF6";
                var old = Account.FromJson(new Dictionary<string, object> { ["name"] = "Steve", ["uuid"] = historic });
                Require(old.Uuid == historic && OfflineIdentity.LaunchUuid(old) == Guid.Parse(historic).ToString("D"), "legacy read");
                old.EnsureIdentity();
                var renamed = OfflineIdentity.Edit(old, "steve", "historical", "");
                Require(renamed.Id == old.Id && OfflineIdentity.LaunchUuid(renamed) == OfflineIdentity.LaunchUuid(old), "historical rename");
                var standard = OfflineIdentity.Edit(renamed, "steve", "standard", "");
                Require(standard.Uuid == vectors["steve"] && standard.HistoricalUuid == historic, "change mode");
                var broken = Account.FromJson(new Dictionary<string, object> { ["name"] = "Steve", ["uuid"] = new string('x', 32) });
                Require(OfflineIdentity.Issue(broken) != "", "broken account not silently recovered");
                var custom = OfflineIdentity.Edit(broken, "Steve", "custom", historic);
                Require(custom.Uuid == Guid.Parse(historic).ToString("D") && OfflineIdentity.Issue(custom) == "", "explicit recovery");
                string caseDir = Path.Combine(root, "uuid-fixtures-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(caseDir);
                string registry = @"Software\PEL-IdentitySelfTest-" + Guid.NewGuid().ToString("N");
                typeof(AccountStore).GetField("RegistryPathOverride", BindingFlags.NonPublic | BindingFlags.Static).SetValue(null, registry);
                try
                {
                    Environment.SetEnvironmentVariable("PEL_DISTRIBUTION_ROOT", caseDir);
                    Environment.SetEnvironmentVariable("PEL_APP_DIR", Path.Combine(caseDir, "Launcher"));
                    Environment.SetEnvironmentVariable("PEL_USER_DATA_ROOT", Path.Combine(caseDir, "UserData"));
                    Store.Init(caseDir);
                    Store.SaveSettings(new Settings { GameDir = Store.LauncherGameDir });
                    Paths.InitFromLauncher();
                    AccountStore.Save(new Dictionary<string, object> {
                        ["current"] = old.Id, ["accounts"] = new object[] { new Dictionary<string, object>
                            { ["name"] = old.Name, ["uuid"] = historic, ["id"] = old.Id } }
                    });
                    RunRpcChecks(caseDir, old, vectors["steve"]);
                }
                finally { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(registry, false); }
                result = "PASS: Java vectors, persisted historical identity, repeat launch arguments, case distinction, mode switch, recovery, RPC player stats and legacy/modern inventory previews, confirmation, 26.1 reference, backup, conflicts and rollback";
            }
            catch (Exception e) { result = "FAIL: " + e; Environment.ExitCode = 1; }
            File.WriteAllText(Path.Combine(root, "offline-identity-selftest.txt"), result);
        }

        internal static object Rpc(string suffix, Dictionary<string, object> body)
            => Json.Parse(Json.Stringify(Api.Dispatch("/api/" + suffix, body).GetAwaiter().GetResult()));

        internal static void Reject(Action action, string test)
        {
            try { action(); }
            catch (Exception e) when (e is IOException || e is InvalidOperationException) { return; }
            throw new InvalidOperationException("未拒绝：" + test);
        }

        private static void RunRpcChecks(string caseDir, Account old, string expectedStandard)
        {
            Rpc("accounts/offline", new Dictionary<string, object> { ["name"] = "steve" });
            var target = Accounts.Current;
            Require(Accounts.All.Count == 2 && target.Uuid == expectedStandard, "case-distinct RPC creation");
            const string id = "player-identity-fixture";
            var settings = Store.LoadSettings();
            string instance = Store.VersionDir(settings, id);
            Directory.CreateDirectory(instance);
            File.WriteAllBytes(Path.Combine(instance, id + ".jar"), new byte[] { 1 });
            var version = new Dictionary<string, object> {
                ["id"] = id, ["type"] = "instance", ["mainClass"] = "net.minecraft.client.main.Main",
                ["libraries"] = new object[0], ["minecraftArguments"] = "--username ${auth_player_name} --uuid ${auth_uuid}"
            };
            File.WriteAllText(Path.Combine(instance, id + ".json"), Json.Stringify(version), Encoding.UTF8);
            Instances.Add(new InstanceRecord { Id = id, Name = id, Mc = "1.20.1", Loader = "vanilla" });
            var legacy = Accounts.All.Single(a => a.Id == old.Id);
            Require(legacy.Uuid == old.Uuid && legacy.OfflineMode == "historical", "DPAPI legacy read");
            for (int i = 0; i < 2; i++)
            {
                var cmd = Launcher.BuildAsync(id, settings, OsCtx.Current(), OfflineIdentity.LaunchProfile(legacy)).GetAwaiter().GetResult();
                Require(cmd.Args[cmd.Args.IndexOf("--uuid") + 1] == OfflineIdentity.LaunchUuid(old), "actual launch argument");
            }
            var edit = new Dictionary<string, object> { ["id"] = old.Id, ["name"] = "Steve", ["mode"] = "standard" };
            Reject(() => Rpc("accounts/offline/commit", edit), "account commit without preview");
            edit["revision"] = Json.Pick(Rpc("accounts/offline/preview", edit), "revision");
            Rpc("accounts/offline/commit", edit);
            Require(Accounts.All.Single(a => a.Id == old.Id).HistoricalUuid == old.Uuid, "audit survives RPC edit");
            SaveIdentitySelfTest.Run(id, GameContent.GetGameRoot(id), legacy, target);
        }
    }
}
