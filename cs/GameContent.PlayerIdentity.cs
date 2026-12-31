using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Geode.Core;

namespace Pel
{
    internal static partial class GameContent
    {
        internal static object PlayerIdentityRequest(string operation, Dictionary<string, object> body)
        {
            string id = Json.Str(Json.Pick(body, "id"), "");
            string name = Json.Str(Json.Pick(body, "name"), "");
            if (id == "" || name == "" || name == "." || name == ".." ||
                name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.TrimEnd(' ', '.') != name)
                throw new InvalidOperationException("请选择一个本地存档");
            var settings = Store.LoadSettings();
            if (Instances.Find(id) == null && !Store.ListInstalled(settings).Any(v => Json.Str(v["id"]) == id))
                throw new InvalidOperationException("所选实例不存在");
            string root = Path.GetFullPath(GameRoot(id));
            var drive = new DriveInfo(Path.GetPathRoot(root));
            if (root.StartsWith(@"\\", StringComparison.Ordinal) || drive.DriveType == DriveType.Network)
                throw new InvalidOperationException("只支持本地磁盘存档");
            string world = SavePlayerIdentity.CheckedPath(Path.Combine(root, "saves", name));
            if (!Directory.Exists(U.IoPath(world))) throw new DirectoryNotFoundException("所选存档不存在");
            if (operation == "scan") return SavePlayerIdentity.Scan(world);
            if (operation == "rollback")
            {
                if (!Json.Bool(Json.Pick(body, "confirmed"))) throw new InvalidOperationException("请确认回滚");
                return SavePlayerIdentity.Rollback(world, Json.Str(Json.Pick(body, "backup"), ""));
            }
            string source = OfflineIdentity.Normalize(Json.Str(Json.Pick(body, "source"), ""));
            if (operation == "inspect") return SavePlayerIdentity.Inspect(world, source);
            string targetId = Json.Str(Json.Pick(body, "targetAccount"), "");
            var account = Accounts.All.FirstOrDefault(a => a.Id == targetId);
            if (account == null || account.Type == AccountKind.Authlib)
                throw new InvalidOperationException("请选择已保存的离线或微软账号");
            string target = OfflineIdentity.Normalize(OfflineIdentity.LaunchUuid(account));
            if (operation == "preview") return SavePlayerIdentity.Preview(world, source, target);
            if (operation != "commit" || !Json.Bool(Json.Pick(body, "confirmed"))) throw new InvalidOperationException("请确认迁移");
            return SavePlayerIdentity.Commit(world, source, target, Json.Str(Json.Pick(body, "revision"), ""));
        }
    }
}
