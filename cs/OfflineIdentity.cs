using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace Geode.Core
{
    internal static class OfflineIdentity
    {
        internal static string Standard(string name)
        {
            using (var md5 = MD5.Create())
            {
                byte[] bytes = md5.ComputeHash(Encoding.UTF8.GetBytes("OfflinePlayer:" + name));
                bytes[6] = (byte)((bytes[6] & 15) | 48);
                bytes[8] = (byte)((bytes[8] & 63) | 128);
                // MD5 bytes are already in network order, unlike new Guid(byte[]).
                return HttpApi.DashUuid(BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant());
            }
        }

        internal static string Normalize(string uuid)
        {
            Guid value;
            return uuid != null && (uuid.Length == 32 || uuid.Length == 36) &&
                Guid.TryParseExact(uuid, uuid.Length == 32 ? "N" : "D", out value)
                && value != Guid.Empty ? value.ToString("D") : null;
        }

        internal static string Issue(Account a)
        {
            if (a.Type != AccountKind.Offline) return "";
            string uuid = Normalize(a.Uuid);
            if (uuid != null && (a.OfflineMode == "custom" ||
                (a.OfflineMode == "historical" && uuid == Normalize(a.HistoricalUuid)) ||
                (a.OfflineMode == "standard" && uuid == Standard(a.Name)))) return "";
            return "离线账号的历史 UUID 缺失、无效或模式不一致。请到「账户 → 编辑离线身份」恢复已知 UUID，或明确选择新的标准 UUID；存档不会自动迁移。";
        }

        internal static string LaunchUuid(Account a)
        {
            string issue = Issue(a);
            if (issue != "") throw new InvalidOperationException(issue);
            if (a.Type == AccountKind.Offline) return Normalize(a.Uuid);
            return a.Type == AccountKind.Authlib ? (a.Uuid ?? "").Replace("-", "") : HttpApi.DashUuid(a.Uuid);
        }

        internal static Dictionary<string, object> LaunchProfile(Account account)
        {
            bool authlib = account.Type == AccountKind.Authlib;
            return new Dictionary<string, object>
            {
                ["name"] = account.Name, ["uuid"] = LaunchUuid(account),
                ["accessToken"] = account.Type == AccountKind.Offline ? "0" : account.AccessToken,
                ["userType"] = authlib ? "mojang" : account.Type == AccountKind.Microsoft ? "msa" : "legacy",
                ["xuid"] = account.Xuid ?? "", ["authlib"] = authlib,
                ["authServer"] = authlib ? account.AuthServer : ""
            };
        }

        internal static Account Edit(Account old, string name, string mode, string uuid)
        {
            if (old.Type != AccountKind.Offline) throw new InvalidOperationException("只能编辑离线账号");
            string error = Accounts.ValidateName(name);
            if (error != null) throw new InvalidOperationException(error);
            name = name.Trim();
            var next = old.Clone();
            next.Name = next.DisplayName = name;
            next.OfflineMode = mode;
            switch (mode)
            {
                case "standard": next.Uuid = Standard(name); break;
                case "historical": next.Uuid = Normalize(old.HistoricalUuid); break;
                case "custom": next.Uuid = Normalize(uuid?.Trim()); break;
                default: throw new InvalidOperationException("不支持的 UUID 模式");
            }
            if (next.Uuid == null) throw new InvalidOperationException("没有有效 UUID；请从备份或存档确认原 UUID 后填入自定义项，或明确选择标准模式");
            return next;
        }
    }
}
