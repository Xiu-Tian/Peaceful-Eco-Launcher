using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace Geode.Core
{
    public enum AccountKind { Offline, Authlib, Microsoft }

    public sealed class MinecraftProfileMissingException : Exception
    {
        public MinecraftProfileMissingException() : base("这个账号还没有 Java 版游戏档案。请先到 Minecraft 官网创建档案，再回到 PEL 登录。") { }
    }

    public sealed class MinecraftNoJavaEntitlementException : Exception
    {
        public MinecraftNoJavaEntitlementException() : base("没查到这个账号的 Minecraft Java 版购买记录。请换用已购买的账号，或购买后再登录。") { }
    }

    internal sealed class MicrosoftReauthException : Exception
    {
        internal MicrosoftReauthException(string message) : base(message) { }
    }

    public class Account
    {
        public string Id = "";
        public string Kind = "offline";
        public string Name = "";
        public string DisplayName = "";
        public string Uuid = "";
        internal string OfflineMode = "", HistoricalUuid = "";
        public string AccessToken = "";
        public string RefreshToken = "";
        public string AuthServer = "";      // 外置登录 authlib 地址（含 /authserver）
        public string SkinModel = "";       // 微软账号的皮肤模型
        internal string MinecraftSkinUrl = "";
        public string Xuid = "";
        public long ExpiresAtUnix;
        public long LastLoginUnix;

        public AccountKind Type
        {
            get
            {
                if (string.Equals(Kind, "microsoft", StringComparison.OrdinalIgnoreCase)) return AccountKind.Microsoft;
                if (string.Equals(Kind, "authlib", StringComparison.OrdinalIgnoreCase)) return AccountKind.Authlib;
                return AccountKind.Offline;
            }
        }

        public string KindName
        {
            get
            {
                switch (Type)
                {
                    case AccountKind.Microsoft: return "微软账号";
                    case AccountKind.Authlib: return "外置登录";
                    default: return "离线登录";
                }
            }
        }

        public string ShortUuid
        {
            get
            {
                string u = Uuid.Replace("-", "");
                return u.Length >= 8 ? u.Substring(0, 8) : u;
            }
        }

        public Account Clone()
        {
            return (Account)MemberwiseClone();
        }

        /// <summary>公开账号信息，绝不包含访问令牌或刷新令牌。</summary>
        public Dictionary<string, object> ToJson()
        {
            return new Dictionary<string, object>
            {
                { "id", Id },
                { "kind", Kind },
                { "type", KindName },
                { "displayType", Type == AccountKind.Microsoft ? "正版账号" : (Type == AccountKind.Authlib ? "第三方账号" : "离线账号") },
                { "name", Name },
                { "displayName", DisplayName },
                { "uuid", Uuid },
                { "uuidMode", OfflineMode },
                { "historicalUuid", HistoricalUuid },
                { "identityIssue", OfflineIdentity.Issue(this) },
                { "authServer", AuthServer },
                { "skinModel", SkinModel },
                { "xuid", Xuid },
                { "expiresAt", (double)ExpiresAtUnix },
                { "lastLogin", (double)LastLoginUnix },
                { "needsReauth", NeedsReauth },
                { "credentialStatus", CredentialStatus }
            };
        }

        /// <summary>仅用于 DPAPI 加密存储，不传给 UI。</summary>
        internal Dictionary<string, object> ToStorageJson()
        {
            var value = ToJson();
            value["accessToken"] = AccessToken;
            value["refreshToken"] = RefreshToken;
            if (Type == AccountKind.Microsoft) value["minecraftSkinUrl"] = MinecraftSkinUrl;
            return value;
        }

        public bool NeedsReauth
        {
            get
            {
                if (Type == AccountKind.Offline) return false;
                return string.IsNullOrEmpty(AccessToken) ||
                       (ExpiresAtUnix > 0 && ExpiresAtUnix <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 120);
            }
        }

        // Cached access tokens and the ability to refresh them are separate.
        // Keep NeedsReauth unchanged for existing launch/refresh callers.
        internal string CredentialStatus
        {
            get
            {
                if (Type == AccountKind.Microsoft && (NeedsReauth || ExpiresAtUnix <= 0))
                    return string.IsNullOrEmpty(RefreshToken) ? "reauth-required" : "refreshable";
                return NeedsReauth ? "reauth-required" : "ready";
            }
        }

        public static Account FromJson(Dictionary<string, object> d)
        {
            if (d == null) return null;
            var account = new Account
            {
                Id = Json.Str(d, "id", ""),
                Kind = Json.Str(d, "kind", "offline"),
                Name = Json.Str(d, "name", ""),
                DisplayName = Json.Str(d, "displayName", ""),
                Uuid = Json.Str(d, "uuid", ""),
                OfflineMode = Json.Str(d, "uuidMode", ""),
                HistoricalUuid = Json.Str(d, "historicalUuid", ""),
                AccessToken = Json.Str(d, "accessToken", ""),
                RefreshToken = Json.Str(d, "refreshToken", ""),
                AuthServer = Json.Str(d, "authServer", ""),
                SkinModel = Json.Str(d, "skinModel", ""),
                MinecraftSkinUrl = MicrosoftAuth.NormalizeSkinUrl(Json.Str(d, "minecraftSkinUrl", "")),
                Xuid = Json.Str(d, "xuid", ""),
                ExpiresAtUnix = Json.Long(d, "expiresAt", 0),
                LastLoginUnix = Json.Long(d, "lastLogin", 0)
            };
            if (account.Type == AccountKind.Offline && account.OfflineMode == "")
            {
                account.OfflineMode = "historical";
                account.HistoricalUuid = account.Uuid;
            }
            return account;
        }

        public void EnsureIdentity()
        {
            if (!string.IsNullOrEmpty(Id)) return;
            // Preserve the legacy key derivation for ID-less imported records only.
            // New offline accounts receive an independent random ID at creation.
            string material = (Kind ?? "offline").ToLowerInvariant() + "|" +
                              (Name ?? "").ToLowerInvariant() + "|" +
                              (AuthServer ?? "").ToLowerInvariant() + "|" +
                              (Uuid ?? "").ToLowerInvariant();
            using (var sha = SHA1.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(material));
                var sb = new StringBuilder(32);
                for (int i = 0; i < 16; i++) sb.Append(hash[i].ToString("x2"));
                Id = sb.ToString();
            }
        }

    }

    /// <summary>账号管理器：多账号保存、当前账号、离线 / 外置 / 微软。</summary>
    public static class Accounts
    {
        private static readonly object Sync = new object();
        private static List<Account> _list;
        private static string _current;
        private static bool _canSave;

        public static List<Account> All
        {
            get
            {
                EnsureLoaded();
                lock (Sync) return new List<Account>(_list.Select(a => a.Clone()).ToList());
            }
        }

        public static List<Dictionary<string, object>> PublicList()
        {
            return All.Select(a => a.ToJson()).ToList();
        }

        public static Account Current
        {
            get
            {
                EnsureLoaded();
                lock (Sync)
                {
                    if (_list.Count == 0 || string.IsNullOrEmpty(_current)) return null;
                    foreach (Account a in _list) if (a.Id == _current) return a;
                    // 兼容旧版 accounts.json 中 current 保存的是玩家名。
                    foreach (Account a in _list) if (a.Name == _current) return a;
                    foreach (Account a in _list) if (string.Equals(a.Name, _current, StringComparison.OrdinalIgnoreCase)) return a;
                    return null;
                }
            }
        }

        public static Account Find(string idOrName)
        {
            EnsureLoaded();
            lock (Sync)
            {
                if (_list.Count == 0 || string.IsNullOrEmpty(idOrName)) return null;
                foreach (Account a in _list) if (a.Id == idOrName) return a;
                foreach (Account a in _list) if (a.Name == idOrName) return a;
                foreach (Account a in _list) if (string.Equals(a.Name, idOrName, StringComparison.OrdinalIgnoreCase)) return a;
                return null;
            }
        }

        private static void EnsureLoaded()
        {
            lock (Sync)
            {
                if (_list != null) return;
                _list = new List<Account>();
                bool legacy = false;
                try
                {
                    var stored = AccountStore.ReadCurrent();
                    legacy = stored == null;
                    var root = stored ?? AccountStore.ReadLegacyMetadata();
                    if (root != null)
                    {
                        _current = Json.Str(root, "current", "");
                        foreach (object o in AccountStore.ReadEntries(root))
                        {
                            Account a = Account.FromJson(Json.AsObject(o));
                            if (a == null || string.IsNullOrEmpty(a.Name))
                                throw new InvalidDataException("无效的账号条目");
                            a.EnsureIdentity();
                            if (string.IsNullOrEmpty(a.DisplayName)) a.DisplayName = a.Name;
                            if (a.Type == AccountKind.Offline && string.IsNullOrEmpty(a.SkinModel))
                                a.SkinModel = RandomOfflineSkinModel();
                            _list.Add(a);
                        }
                    }
                    if (legacy)
                    {
                        bool foundLegacyCredentials = AccountStore.MergeLegacyCredentials(_list);
                        if (foundLegacyCredentials && (root == null || _list.Count == 0))
                            throw new InvalidDataException("旧账号清单缺失，无法还原凭证");
                    }
                    // 更早版本的 current 保存的是玩家名。
                    if (!string.IsNullOrEmpty(_current) && !_list.Any(a => a.Id == _current))
                    {
                        Account old = _list.FirstOrDefault(a => a.Name == _current)
                            ?? _list.FirstOrDefault(a => string.Equals(a.Name, _current, StringComparison.OrdinalIgnoreCase));
                        _current = old == null ? "" : old.Id;
                    }
                    _canSave = true;
                    if (!legacy) AccountStore.CleanupLegacy();
                    else if (root != null) Save();
                }
                catch (Exception ex)
                {
                    // 未完整读出旧数据时禁止写入，避免部分迁移覆盖仍可恢复的账号。
                    _canSave = false;
                    Log.Warn("账号数据加载失败，保留原有存储：" + ex.GetType().Name);
                }
            }
        }

        public static void Save()
        {
            EnsureLoaded();
            lock (Sync)
            {
                PersistLocked();
                AccountStore.CleanupLegacy();
            }
        }

        // 仅在加密存储写入并回读校验通过后才发布新账号列表或新选择。
        private static void PersistLocked() => CommitLocked(_list, _current);

        private static void CommitLocked(List<Account> records, string current)
        {
            if (!_canSave) throw new IOException("账号存储未完整读取，暂时无法保存。请检查当前 Windows 用户的访问权限后重启 PEL。");
            foreach (Account a in records) a.EnsureIdentity();
            AccountStore.Save(new Dictionary<string, object>
            {
                ["current"] = current ?? "",
                ["accounts"] = records.Select(a => (object)a.ToStorageJson()).ToList()
            });
            _list = records;
            _current = current;
        }

        public static Account Upsert(Account account)
        {
            EnsureLoaded();
            if (account == null || string.IsNullOrEmpty(account.Name)) return null;
            account.EnsureIdentity();
            if (string.IsNullOrEmpty(account.DisplayName)) account.DisplayName = account.Name;
            lock (Sync)
            {
                int idx = _list.FindIndex(a =>
                    a.Id == account.Id ||
                    (string.Equals(a.Name, account.Name, account.Type == AccountKind.Offline ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase) &&
                     string.Equals(a.Kind, account.Kind, StringComparison.OrdinalIgnoreCase) &&
                     string.Equals(a.AuthServer, account.AuthServer, StringComparison.OrdinalIgnoreCase)));
                var records = new List<Account>(_list);
                if (idx >= 0)
                {
                    if (account.Type == AccountKind.Offline && _list[idx].Id != account.Id)
                        throw new InvalidOperationException("这个离线账号已经存在");
                    account.Id = _list[idx].Id;
                    if (account.Type == AccountKind.Offline)
                    {
                        var current = _list[idx].Clone();
                        current.LastLoginUnix = account.LastLoginUnix;
                        account = current;
                    }
                    records[idx] = account;
                }
                else records.Add(account);
                CommitLocked(records, account.Id);
                return account;
            }
        }

        internal static object EditOffline(Dictionary<string, object> body, bool commit)
        {
            EnsureLoaded();
            lock (Sync)
            {
                int i = _list.FindIndex(a => a.Id == Json.Str(body, "id", ""));
                if (i < 0 || _list[i].Type != AccountKind.Offline)
                    throw new InvalidOperationException("只能编辑离线账号");
                var old = _list[i];
                var next = OfflineIdentity.Edit(old, Json.Str(body, "name", ""), Json.Str(body, "mode", ""), Json.Str(body, "uuid", ""));
                if (_list.Any(a => a.Id != old.Id && a.Type == AccountKind.Offline && a.Name == next.Name))
                    throw new InvalidOperationException("这个离线账号已经存在");
                string revision = U.Sha1Hex(Json.Stringify(new[] { old.Id, old.Name, old.OfflineMode, old.Uuid, old.HistoricalUuid, next.Name, next.OfflineMode, next.Uuid }));
                if (!commit) return new Dictionary<string, object> { ["before"] = old.ToJson(), ["after"] = next.ToJson(), ["revision"] = revision };
                if (Json.Str(body, "revision", "") != revision) throw new InvalidOperationException("身份预览已失效，请重新预览");
                var records = new List<Account>(_list) { [i] = next };
                CommitLocked(records, _current);
                return next.ToJson();
            }
        }

        public static bool Remove(string idOrName)
        {
            EnsureLoaded();

            lock (Sync)
            {
                int i = _list.FindIndex(a => a.Id == idOrName);
                if (i < 0) i = _list.FindIndex(a => a.Name == idOrName);
                if (i < 0) i = _list.FindIndex(a => string.Equals(a.Name, idOrName, StringComparison.OrdinalIgnoreCase));
                if (i < 0) return false;
                var records = new List<Account>(_list);
                Account removed = records[i];
                records.RemoveAt(i);
                bool clearCurrent = _current == removed.Id || records.Count == 0 ||
                    string.Equals(_current, removed.Name, StringComparison.OrdinalIgnoreCase);
                CommitLocked(records, clearCurrent ? null : _current);
                return true;
            }
        }

        public static bool SetCurrent(string idOrName)
        {
            lock (Sync)
            {
                Account a = Find(idOrName);
                if (a == null) return false;
                CommitLocked(_list, a.Id);
                return true;
            }
        }

        private static string RandomOfflineSkinModel()
        {
            return (Guid.NewGuid().ToByteArray()[0] & 1) == 0 ? "classic" : "slim";
        }

        public static Account CreateOffline(string name)
        {
            // 离线账号没有真实皮肤，随机分配经典/纤细默认头像，保证每个账号都有稳定且不同的脸部。
            var a = new Account { Id = Guid.NewGuid().ToString("N"), Kind = "offline", Name = name.Trim(), DisplayName = name.Trim(),
                SkinModel = RandomOfflineSkinModel() };
            a.OfflineMode = "standard";
            a.Uuid = OfflineIdentity.Standard(a.Name);
            a.EnsureIdentity();
            return a;
        }

        /// <summary>切换到需要认证的账号前刷新凭据；刷新失败时保留账号但不把它标成已认证。</summary>
        public static void RefreshIfNeeded(Account account, Job job)
        {
            if (account == null || account.Type == AccountKind.Offline) return;
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (!account.NeedsReauth && account.ExpiresAtUnix > now + 120) return;
            if (job != null) job.Phase = account.Type == AccountKind.Microsoft ? "刷新微软登录凭据" : "刷新第三方登录凭据";
            if (account.Type == AccountKind.Microsoft)
            {
                if (string.IsNullOrEmpty(account.RefreshToken)) throw new MicrosoftReauthException("Microsoft 登录已失效，请重新登录并完成授权。");
                MicrosoftAuth.Refresh(account);
            }
            else if (account.Type == AccountKind.Authlib)
            {
                if (string.IsNullOrEmpty(account.AccessToken)) throw new Exception("第三方账号凭据已失效，请重新登录");
                AuthlibAuth.Refresh(account);
            }
            Upsert(account);
        }

        /// <summary>校验离线账号名是否合法。</summary>
        public static string ValidateName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "玩家名不能为空";
            name = name.Trim();
            if (name.Length < 3 || name.Length > 16) return "玩家名长度需在 3~16 个字符之间";
            foreach (char c in name)
            {
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_';
                if (!ok) return "玩家名只能包含字母、数字和下划线";
            }
            return null;
        }
    }

    /// <summary>账号清单、选中状态和凭证统一保存在当前 Windows 用户共享的 HKCU DPAPI 密文中。</summary>
    internal static class AccountStore
    {
        private const string RegistryPath = @"Software\PeacefulEcoLauncher\Accounts";
        private const string SharedValueName = "Accounts-Shared-v1";
        // 只供隔离测试使用；正式运行始终使用 RegistryPath。
        private static string RegistryPathOverride;
        private static string EffectiveRegistryPath => string.IsNullOrWhiteSpace(RegistryPathOverride) ? RegistryPath : RegistryPathOverride;
        // 旧版本按数据目录生成的值名，仅用于首次迁移。
        private static string DataId => DataIdForRoot(Paths.DataRoot);
        private static string DataIdForRoot(string root) => U.Sha1Hex(
            Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToUpperInvariant());
        private static string ValueName => SharedValueName;
        // Pre-shared accounts were keyed by the absolute data path. The registry
        // keys don't move when the portable Launcher directory becomes PEL.
        private static string PreviousDataId
        {
            get
            {
                var directory = new DirectoryInfo(Paths.DataRoot);
                return directory.Parent != null && directory.Name.Equals("PEL", StringComparison.OrdinalIgnoreCase)
                    ? DataIdForRoot(Path.Combine(directory.Parent.FullName, "Launcher")) : null;
            }
        }
        private static string LegacyMicrosoftValueName => "Microsoft-" + DataId;
        private static string LegacyMetadataPath => Path.Combine(Paths.DataRoot, "accounts.json");
        private static string LegacySecretsPath => Path.Combine(Paths.DataRoot, "account-secrets.dat");

        private static byte[] ReadRegistry(string name)
        {
            using (var key = Registry.CurrentUser.OpenSubKey(EffectiveRegistryPath))
            {
                object value = key?.GetValue(name);
                if (value == null) return null;
                return value as byte[] ?? throw new InvalidDataException("无效的账号注册表值");
            }
        }

        private static List<string> LegacySnapshotValueNames()
        {
            var names = new List<string>();
            using (var key = Registry.CurrentUser.OpenSubKey(EffectiveRegistryPath))
            {
                if (key == null) return names;
                foreach (string name in key.GetValueNames())
                {
                    if (System.Text.RegularExpressions.Regex.IsMatch(name ?? "", @"\AAccounts-[0-9a-fA-F]{40}\z"))
                        names.Add(name);
                }
            }
            names.Sort(StringComparer.OrdinalIgnoreCase);
            string currentName = "Accounts-" + DataId;
            int currentIndex = names.FindIndex(name => string.Equals(name, currentName, StringComparison.OrdinalIgnoreCase));
            if (currentIndex < 0 && PreviousDataId is string previousId)
                currentIndex = names.FindIndex(name => string.Equals(name, "Accounts-" + previousId, StringComparison.OrdinalIgnoreCase));
            if (currentIndex > 0)
            {
                string current = names[currentIndex];
                names.RemoveAt(currentIndex);
                names.Insert(0, current);
            }
            return names;
        }

        private static void WriteRegistrySnapshot(string name, byte[] encrypted)
        {
            using (var key = Registry.CurrentUser.CreateSubKey(EffectiveRegistryPath))
            {
                if (key == null) throw new IOException("无法打开 PEL 账号存储");
                key.SetValue(name, encrypted, RegistryValueKind.Binary);
                key.Flush();
            }
            byte[] written = ReadRegistry(name);
            if (written == null || !encrypted.SequenceEqual(written))
                throw new IOException("PEL 账号存储校验失败");
        }

        private static void RemoveRegistryValue(string name)
        {
            using (var key = Registry.CurrentUser.OpenSubKey(EffectiveRegistryPath, true))
                key?.DeleteValue(name, false);
        }

        private static Dictionary<string, object> Decrypt(byte[] encrypted)
        {
            byte[] plain = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
            try { return Json.AsObject(Json.Parse(Encoding.UTF8.GetString(plain))); }
            finally { Array.Clear(plain, 0, plain.Length); }
        }

        public static List<object> ReadEntries(Dictionary<string, object> root)
        {
            return Json.AsArray(Json.Get(root, "accounts")) ?? throw new InvalidDataException("缺少账号清单");
        }

        public static Dictionary<string, object> ReadCurrent()
        {
            byte[] encrypted = ReadRegistry(ValueName);
            if (encrypted != null)
            {
                Dictionary<string, object> shared = Decrypt(encrypted) ?? throw new InvalidDataException("无效的账号存储");
                ParseSnapshotAccounts(shared); // 不清理任何旧副本，除非共享快照本身可完整读取。
                return shared;
            }

            List<string> oldValueNames = LegacySnapshotValueNames();
            if (oldValueNames.Count == 0) return null;

            var mergedAccounts = new List<Account>();
            string mergedCurrent = "";
            var removableMicrosoftValues = new List<string>();
            foreach (string oldValueName in oldValueNames)
            {
                encrypted = ReadRegistry(oldValueName);
                if (encrypted == null) continue;
                Dictionary<string, object> oldSnapshot = Decrypt(encrypted)
                    ?? throw new InvalidDataException("无效的旧账号存储");
                List<Account> oldAccounts = ParseSnapshotAccounts(oldSnapshot);
                string oldDataId = oldValueName.Substring("Accounts-".Length);
                string oldMicrosoftName = "Microsoft-" + oldDataId;
                byte[] oldMicrosoft = ReadRegistry(oldMicrosoftName);
                bool hasOrphanedMicrosoftCredentials = false;
                if (oldMicrosoft != null)
                {
                    bool matched;
                    MergeCredentials(oldMicrosoft, oldAccounts, true, true, out matched);
                    hasOrphanedMicrosoftCredentials = !matched;
                }

                foreach (Account account in oldAccounts) MergeAccount(mergedAccounts, account);
                if (string.IsNullOrEmpty(mergedCurrent))
                    mergedCurrent = NormalizeCurrent(Json.Str(oldSnapshot, "current", ""), oldAccounts);
                if (!hasOrphanedMicrosoftCredentials) removableMicrosoftValues.Add(oldMicrosoftName);
            }

            if (mergedAccounts.Count == 0) return null;
            var migrated = new Dictionary<string, object>
            {
                { "current", NormalizeCurrent(mergedCurrent, mergedAccounts) },
                { "accounts", mergedAccounts.Select(account => (object)account.ToStorageJson()).ToList() }
            };

            // 先写入并验证与安装目录无关的共享值。所有旧快照仅在验证成功后删除。
            Save(migrated);
            Dictionary<string, object> verified = Decrypt(ReadRegistry(ValueName))
                ?? throw new InvalidDataException("共享账号存储校验失败");
            ParseSnapshotAccounts(verified);
            foreach (string oldValueName in oldValueNames) RemoveRegistryValue(oldValueName);
            foreach (string oldMicrosoftName in removableMicrosoftValues) RemoveRegistryValue(oldMicrosoftName);
            return verified;
        }

        private static List<Account> ParseSnapshotAccounts(Dictionary<string, object> snapshot)
        {
            var accounts = new List<Account>();
            foreach (object raw in ReadEntries(snapshot))
            {
                Dictionary<string, object> data = Json.AsObject(raw) ?? throw new InvalidDataException("无效的账号条目");
                Account account = Account.FromJson(data);
                if (account == null || string.IsNullOrWhiteSpace(account.Name))
                    throw new InvalidDataException("无效的账号条目");
                account.EnsureIdentity();
                if (string.IsNullOrEmpty(account.DisplayName)) account.DisplayName = account.Name;
                MergeAccount(accounts, account);
            }
            return accounts;
        }

        private static string NormalizeCurrent(string current, List<Account> accounts)
        {
            if (string.IsNullOrEmpty(current) || accounts == null) return "";
            Account account = accounts.FirstOrDefault(item => item.Id == current)
                ?? accounts.FirstOrDefault(item => item.Name == current)
                ?? accounts.FirstOrDefault(item => string.Equals(item.Name, current, StringComparison.OrdinalIgnoreCase));
            return account == null ? "" : account.Id;
        }

        private static void MergeAccount(List<Account> accounts, Account incoming)
        {
            Account existing = accounts.FirstOrDefault(item => string.Equals(item.Id, incoming.Id, StringComparison.OrdinalIgnoreCase));
            if (existing == null)
            {
                accounts.Add(incoming.Clone());
                return;
            }

            bool newer = incoming.LastLoginUnix > existing.LastLoginUnix
                || (incoming.LastLoginUnix == existing.LastLoginUnix && incoming.ExpiresAtUnix > existing.ExpiresAtUnix);
            if (newer)
            {
                if (!string.IsNullOrEmpty(incoming.Kind)) existing.Kind = incoming.Kind;
                if (!string.IsNullOrEmpty(incoming.Name)) existing.Name = incoming.Name;
                if (!string.IsNullOrEmpty(incoming.DisplayName)) existing.DisplayName = incoming.DisplayName;
                if (existing.Type == AccountKind.Offline)
                {
                    existing.Uuid = incoming.Uuid;
                    existing.OfflineMode = incoming.OfflineMode;
                    if (!string.IsNullOrEmpty(incoming.HistoricalUuid)) existing.HistoricalUuid = incoming.HistoricalUuid;
                }
                else if (!string.IsNullOrEmpty(incoming.Uuid)) existing.Uuid = incoming.Uuid;
                if (!string.IsNullOrEmpty(incoming.AuthServer)) existing.AuthServer = incoming.AuthServer;
                if (!string.IsNullOrEmpty(incoming.SkinModel)) existing.SkinModel = incoming.SkinModel;
                if (!string.IsNullOrEmpty(incoming.MinecraftSkinUrl)) existing.MinecraftSkinUrl = incoming.MinecraftSkinUrl;
                if (!string.IsNullOrEmpty(incoming.Xuid)) existing.Xuid = incoming.Xuid;
            }
            else
            {
                if (string.IsNullOrEmpty(existing.DisplayName)) existing.DisplayName = incoming.DisplayName;
                if (existing.Type != AccountKind.Offline && string.IsNullOrEmpty(existing.Uuid)) existing.Uuid = incoming.Uuid;
                if (string.IsNullOrEmpty(existing.AuthServer)) existing.AuthServer = incoming.AuthServer;
                if (string.IsNullOrEmpty(existing.SkinModel)) existing.SkinModel = incoming.SkinModel;
                if (string.IsNullOrEmpty(existing.MinecraftSkinUrl)) existing.MinecraftSkinUrl = incoming.MinecraftSkinUrl;
                if (string.IsNullOrEmpty(existing.Xuid)) existing.Xuid = incoming.Xuid;
            }

            bool betterCredentials = (!string.IsNullOrEmpty(incoming.RefreshToken) && string.IsNullOrEmpty(existing.RefreshToken))
                || (!string.IsNullOrEmpty(incoming.AccessToken) && string.IsNullOrEmpty(existing.AccessToken))
                || incoming.LastLoginUnix > existing.LastLoginUnix
                || incoming.ExpiresAtUnix > existing.ExpiresAtUnix;
            if (!string.IsNullOrEmpty(incoming.AccessToken)
                && (string.IsNullOrEmpty(existing.AccessToken) || incoming.ExpiresAtUnix > existing.ExpiresAtUnix
                    || (incoming.ExpiresAtUnix == existing.ExpiresAtUnix && incoming.LastLoginUnix > existing.LastLoginUnix)))
            {
                existing.AccessToken = incoming.AccessToken;
                existing.ExpiresAtUnix = incoming.ExpiresAtUnix;
            }
            if (!string.IsNullOrEmpty(incoming.RefreshToken) && (string.IsNullOrEmpty(existing.RefreshToken) || betterCredentials))
                existing.RefreshToken = incoming.RefreshToken;
            existing.LastLoginUnix = Math.Max(existing.LastLoginUnix, incoming.LastLoginUnix);
        }

        public static Dictionary<string, object> ReadLegacyMetadata()
        {
            try
            {
                return Json.AsObject(Json.Parse(File.ReadAllText(LegacyMetadataPath, Encoding.UTF8)))
                    ?? throw new InvalidDataException("无效的旧账号文件");
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        private static byte[] ReadLegacySecrets()
        {
            try { return File.ReadAllBytes(LegacySecretsPath); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        private static bool MergeCredentials(byte[] encrypted, List<Account> accounts, bool microsoftOnly)
        {
            bool matched;
            return MergeCredentials(encrypted, accounts, microsoftOnly, false, out matched);
        }

        private static bool MergeCredentials(byte[] encrypted, List<Account> accounts, bool microsoftOnly,
            bool onlyFillMissing, out bool matchedAny)
        {
            matchedAny = false;
            if (encrypted == null) return false;
            var entries = ReadEntries(Decrypt(encrypted));
            foreach (object raw in entries)
            {
                var d = Json.AsObject(raw) ?? throw new InvalidDataException("无效的旧账号凭证条目");
                string id = Json.Str(d, "id", "");
                Account account = accounts.FirstOrDefault(a => a.Id == id);
                // 旧格式只在确实没有 ID 且名称唯一时按名称匹配。
                if (account == null && id.Length == 0 && !microsoftOnly)
                {
                    var candidates = accounts.Where(a => string.Equals(a.Name, Json.Str(d, "name", ""), StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
                    if (candidates.Length == 1) account = candidates[0];
                    else if (candidates.Length > 1) throw new InvalidDataException("旧凭证匹配到多个账号");
                }
                if (account == null || (microsoftOnly && account.Type != AccountKind.Microsoft)) continue;
                matchedAny = true;
                string accessToken = Json.Str(d, "accessToken", "");
                string refreshToken = Json.Str(d, "refreshToken", "");
                if (!onlyFillMissing || string.IsNullOrEmpty(account.AccessToken)) account.AccessToken = accessToken;
                if (!onlyFillMissing || string.IsNullOrEmpty(account.RefreshToken)) account.RefreshToken = refreshToken;
            }
            return entries.Count > 0;
        }

        public static bool MergeLegacyCredentials(List<Account> accounts)
        {
            bool file = MergeCredentials(ReadLegacySecrets(), accounts, false);
            byte[] microsoft = ReadRegistry(LegacyMicrosoftValueName);
            if (microsoft == null && accounts.Any(a => a.Type == AccountKind.Microsoft) && PreviousDataId is string previousId)
                microsoft = ReadRegistry("Microsoft-" + previousId);
            bool registry = MergeCredentials(microsoft, accounts, true);
            return file || registry;
        }

        public static void Save(Dictionary<string, object> value)
        {
            string valueName = ValueName;
            byte[] plain = Encoding.UTF8.GetBytes(Json.Stringify(value, false));
            byte[] encrypted;
            try { encrypted = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser); }
            finally { Array.Clear(plain, 0, plain.Length); }
            WriteRegistrySnapshot(valueName, encrypted);
        }

        private static void Cleanup(Action action)
        {
            try { action(); }
            catch (DirectoryNotFoundException) { }
            catch (Exception ex) { Log.Warn("旧账号副本未能删除，下次加载时重试：" + ex.GetType().Name); }
        }

        public static void CleanupLegacy()
        {
            // 仅在新存储已成功写入校验或读取之后清理，不动数据目录内的其他文件。
            Cleanup(() => File.Delete(LegacyMetadataPath));
            Cleanup(() => File.Delete(LegacySecretsPath));
            Cleanup(() =>
            {
                using (var key = Registry.CurrentUser.OpenSubKey(EffectiveRegistryPath, true))
                    key?.DeleteValue(LegacyMicrosoftValueName, false);
            });
        }
    }

    /// <summary>微软账号登录（设备码流程）。</summary>
    public static class MicrosoftAuth
    {
        // PEL 自有的 Azure 公共客户端；申请、兑换及刷新必须始终使用同一 ID。
        public const string ClientId = "7dfb8eda-0ae5-488e-8e0b-9e5a2b57ec22";
        public const string Scope = "XboxLive.SignIn offline_access";
        private const string DeviceCodeUrl = "https://login.microsoftonline.com/consumers/oauth2/v2.0/devicecode";
        private const string TokenUrl = "https://login.microsoftonline.com/consumers/oauth2/v2.0/token";
        private const string XblUrl = "https://user.auth.xboxlive.com/user/authenticate";
        private const string XstsUrl = "https://xsts.auth.xboxlive.com/xsts/authorize";
        private const string McLoginUrl = "https://api.minecraftservices.com/launcher/login";
        private const string ProfileUrl = "https://api.minecraftservices.com/minecraft/profile";
        private const string EntitlementsUrl = "https://api.minecraftservices.com/entitlements/license";

        public class DeviceCode
        {
            public DeviceCode() { }
            internal DeviceCode(bool xboxOnly) { XboxOnly = xboxOnly; }
            internal readonly bool XboxOnly;
            public string Code;
            public string UserCode;
            public string VerificationUri;
            public int Interval = 5;
            public int ExpiresIn = 900;
            internal int PollInProgress;
            internal int PollSequence;
            internal int Exchanged;
            internal bool UseSystemProxy;
            internal string PollOutcome = "exchange_unconfirmed";
            internal readonly string DiagnosticId = Guid.NewGuid().ToString("N");
            // Start this clock immediately before the device-code request. Microsoft starts
            // the device-code lifetime when the request is sent, not when the response arrives.
            internal readonly Stopwatch Clock = new Stopwatch();
            internal bool DeadlineKnown;
            internal long RemainingMilliseconds => Math.Max(0L, ExpiresIn * 1000L - Clock.ElapsedMilliseconds);
        }

        internal static bool RequiresInteraction(string code)
        {
            return code == "interaction_required" || code == "login_required"
                || code == "consent_required" || code == "invalid_grant";
        }

        private static HttpApi.Response Request(string stage, Func<HttpApi.Response> send, Func<string> context = null)
        {
            try { return send(); }
            catch (IOException ex)
            {
                string category = ex.InnerException is TimeoutException || ex.InnerException is OperationCanceledException
                    ? "timeout" : "transport_error";
                Log.Warn("微软登录失败；阶段=" + stage + "；HTTP=无响应；错误码=" + category + context?.Invoke());
                throw new IOException(stage + (category == "timeout"
                    ? "：连接认证服务超时，请检查网络或系统代理后重试。"
                    : "：无法连接认证服务，请检查网络或系统代理后重试。"));
            }
        }

        internal static bool ResolveSystemProxyPreference(bool hasPreference, bool preference, bool systemProxyConfigured)
        {
            return hasPreference ? preference : systemProxyConfigured;
        }

        private static bool UseSystemProxyForMicrosoftAuth()
        {
            object preference = Config.Current.Get("useSystemProxy", null);
            return ResolveSystemProxyPreference(preference != null, Downloader.UseSystemProxy, Downloader.ProxyConfigured());
        }

        private static string NetworkRoute(bool useSystemProxy)
        {
            return useSystemProxy ? "系统代理" : "直连";
        }

        private static string SafeOAuthCode(string code)
        {
            switch (code)
            {
                case "interaction_required": case "login_required": case "consent_required": case "invalid_grant":
                case "invalid_client": case "unauthorized_client": case "invalid_scope": case "invalid_request":
                case "access_denied": case "authorization_declined": case "expired_token": case "bad_verification_code":
                case "temporarily_unavailable": case "server_error": case "authorization_pending": case "slow_down":
                case "unsupported_grant_type": case "invalid_resource": return code;
                default: return string.IsNullOrEmpty(code) ? "无" : "未识别";
            }
        }

        private static string SanitizeOAuthDescription(string description, params string[] sensitiveValues)
        {
            if (string.IsNullOrWhiteSpace(description)) return "";
            string safe = System.Text.RegularExpressions.Regex.Replace(description, @"[\r\n\t]+", " ").Trim();
            if (sensitiveValues != null)
            {
                foreach (string value in sensitiveValues.Where(value => !string.IsNullOrEmpty(value) && value.Length >= 4))
                {
                    safe = safe.Replace(value, "[已脱敏]");
                    string encoded = Uri.EscapeDataString(value);
                    if (!string.Equals(encoded, value, StringComparison.Ordinal)) safe = safe.Replace(encoded, "[已脱敏]");
                }
            }
            safe = System.Text.RegularExpressions.Regex.Replace(safe,
                @"(?i)\b(device[_-]?code|user[_-]?code|access[_-]?token|refresh[_-]?token|id[_-]?token|client[_-]?secret|password|authorization)\b\s*[:=]\s*[^\s,;&]+",
                "$1=[已脱敏]");
            safe = System.Text.RegularExpressions.Regex.Replace(safe, @"(?i)\bBearer\s+[^\s,;]+", "Bearer [已脱敏]");
            safe = System.Text.RegularExpressions.Regex.Replace(safe,
                @"\b[A-Za-z0-9._~+/=-]{48,}\b", "[长凭据已脱敏]");
            safe = System.Text.RegularExpressions.Regex.Replace(safe,
                @"\b[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}\b", "[邮箱已脱敏]",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            safe = System.Text.RegularExpressions.Regex.Replace(safe,
                @"(?i)(https?://[^\s?]+)\?[^\s]+", "$1?[参数已脱敏]");
            return safe.Length > 600 ? safe.Substring(0, 600) : safe;
        }

        private static string OAuthDetails(HttpApi.Response response, params string[] sensitiveValues)
        {
            var json = response.Json;
            var result = new StringBuilder();
            string errorDescription = Json.Str(json, "error_description", "");
            var aad = System.Text.RegularExpressions.Regex.Match(errorDescription,
                @"^AADSTS[0-9]{4,9}(?=[:\s]|$)");
            if (aad.Success) result.Append("；诊断码=").Append(aad.Value);
            string safeDescription = SanitizeOAuthDescription(errorDescription, sensitiveValues);
            if (!string.IsNullOrEmpty(safeDescription)) result.Append("；微软说明=").Append(safeDescription);
            var numbers = Json.Arr(json, "error_codes").Select(value =>
            {
                if (!(value is string || value is double || value is int || value is long)) return null;
                string number = Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
                return System.Text.RegularExpressions.Regex.IsMatch(number ?? "", @"\A[0-9]{1,9}\z") ? number : null;
            }).Where(value => value != null).Distinct().Take(6).ToArray();
            if (numbers.Length != 0) result.Append("；数字错误码=").Append(string.Join(",", numbers));
            string suberror = Json.Str(json, "suberror", "");
            switch (suberror)
            {
                case "basic_action": case "additional_action": case "message_only": case "consent_required":
                case "user_password_expired": case "bad_token": case "token_expired": case "protection_policy_required":
                case "client_mismatch": case "device_authentication_failed": case "web_redirect_required":
                    result.Append("；子错误=").Append(suberror); break;
                default: if (!string.IsNullOrEmpty(suberror)) result.Append("；子错误=未识别"); break;
            }
            Guid id;
            if (Guid.TryParseExact(Json.Str(json, "correlation_id"), "D", out id) || Guid.TryParseExact(response.CorrelationId, "D", out id))
                result.Append("；关联ID=").Append(id.ToString("D"));
            if (Guid.TryParseExact(Json.Str(json, "trace_id"), "D", out id) || Guid.TryParseExact(response.TraceId, "D", out id))
                result.Append("；跟踪ID=").Append(id.ToString("D"));
            if (Guid.TryParseExact(response.RequestId, "D", out id) || Guid.TryParseExact(Json.Str(json, "request_id"), "D", out id))
                result.Append("；请求ID=").Append(id.ToString("D"));
            return result.ToString();
        }

        private static bool HasOAuthDiagnostic(HttpApi.Response response, string number)
        {
            string description = Json.Str(response.Json, "error_description", "");
            string prefix = "AADSTS" + number;
            if (description.StartsWith(prefix, StringComparison.Ordinal)
                && (description.Length == prefix.Length || description[prefix.Length] == ':' || char.IsWhiteSpace(description[prefix.Length])))
                return true;
            return Json.Arr(response.Json, "error_codes").Any(value =>
                (value is int || value is long || value is double || value is string)
                && string.Equals(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture), number, StringComparison.Ordinal));
        }

        private static Exception Failure(string stage, HttpApi.Response response, string description, bool oauth = false,
            string context = "", bool deviceExchange = false, string[] sensitiveValues = null)
        {
            string code = Json.Str(response.Json, "error");
            string safeCode = SafeOAuthCode(code);
            if (deviceExchange && (code == "expired_token" || (code == "invalid_grant" && HasOAuthDiagnostic(response, "70019"))))
                description = "Microsoft 报告本次设备码已过期";
            else if (deviceExchange && (code == "bad_verification_code" || (code == "invalid_grant" && HasOAuthDiagnostic(response, "70018"))))
                description = "Microsoft 未能识别本次设备码";
            else if (oauth && code == "invalid_grant")
                description = "微软未接受本次授权凭据（invalid_grant），具体原因未确定";
            else if (oauth && RequiresInteraction(code))
                description = "需要用户重新登录或同意授权";
            else if (oauth && code == "invalid_scope") description = "请求的授权范围无效";
            else if (oauth && (code == "invalid_client" || code == "unauthorized_client")) description = "客户端未获授权";
            Log.Warn("微软登录失败；阶段=" + stage + "；HTTP=" + response.Status + "；错误码=" + safeCode
                + "；描述=" + description + context + (oauth ? OAuthDetails(response, sensitiveValues) : ""));
            string hint = stage + "（HTTP " + response.Status + "）：" + description + "。";
            if (deviceExchange && (code == "invalid_grant" || code == "expired_token" || code == "bad_verification_code"))
            {
                hint += "请关闭旧授权页，使用重新登录生成的新设备码。";
                if (code == "invalid_grant" && !HasOAuthDiagnostic(response, "70019") && !HasOAuthDiagnostic(response, "70018"))
                    hint += "如果微软网页提供「其他登录方式 → 使用密码」，可用已有密码重新授权，无需修改账号安全设置。";
                return new MicrosoftReauthException(hint);
            }
            return oauth && RequiresInteraction(code)
                ? (Exception)new MicrosoftReauthException(hint + "请重新登录 Microsoft 账号并完成授权。")
                : new InvalidOperationException(hint);
        }

        public static DeviceCode Start() => StartLogin(false);

        /// <summary>只识别 Xbox 账号，不申请离线访问，也不登录 Minecraft Java。</summary>
        public static DeviceCode StartXbox() => StartLogin(true);

        private static DeviceCode StartLogin(bool xboxOnly)
        {
            var device = new DeviceCode(xboxOnly) { UseSystemProxy = UseSystemProxyForMicrosoftAuth() };
            try { return StartDevice(device); }
            catch { LogTerminal(device, "start_failed"); throw; }
        }

        internal static void LogTerminal(DeviceCode device, string outcome)
        {
            Log.Info("微软登录会话；终态=" + outcome + OAuthContext(device));
        }

        private static string OAuthContext(DeviceCode device, long? requestMs = null)
        {
            return "；诊断编号=" + device.DiagnosticId + "；轮询序号=" + device.PollSequence
                + "；会话毫秒=" + device.Clock.ElapsedMilliseconds + "；间隔秒=" + device.Interval
                + (requestMs.HasValue ? "；请求耗时毫秒=" + requestMs.Value : "")
                + (device.DeadlineKnown ? "；设备码剩余毫秒=" + device.RemainingMilliseconds : "")
                + "；网络通道=" + NetworkRoute(device.UseSystemProxy);
        }

        private static DeviceCode StartDevice(DeviceCode device)
        {
            var form = new Dictionary<string, string>
            {
                { "client_id", ClientId },
                { "scope", device.XboxOnly ? "XboxLive.SignIn" : Scope },
            };
            const string stage = "Microsoft 设备码申请";
            device.Clock.Restart();
            var requestClock = Stopwatch.StartNew();
            var resp = Request(stage, () => HttpApi.PostForm(DeviceCodeUrl, form, device.UseSystemProxy),
                () => OAuthContext(device, requestClock.ElapsedMilliseconds));
            requestClock.Stop();
            if (!resp.Ok || resp.Json == null || !string.IsNullOrEmpty(Json.Str(resp.Json, "error")))
                throw Failure(stage, resp, "未能获取设备码", true, OAuthContext(device, requestClock.ElapsedMilliseconds));
            device.Code = Json.Str(resp.Json, "device_code");
            device.UserCode = Json.Str(resp.Json, "user_code");
            device.VerificationUri = Json.Str(resp.Json, "verification_uri", "https://microsoft.com/link");
            device.Interval = Math.Max(1, Json.Int(resp.Json, "interval", 5));
            device.ExpiresIn = Math.Max(1, Math.Min(3600, Json.Int(resp.Json, "expires_in", 900)));
            device.DeadlineKnown = true;
            Uri verification;
            if (string.IsNullOrWhiteSpace(device.Code) || string.IsNullOrWhiteSpace(device.UserCode)
                || !Uri.TryCreate(device.VerificationUri, UriKind.Absolute, out verification)
                || verification.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(verification.UserInfo)
                || !new[] { "microsoft.com", "www.microsoft.com", "login.live.com", "login.microsoftonline.com" }.Contains(verification.Host, StringComparer.OrdinalIgnoreCase))
                throw Failure(stage, resp, "设备码响应缺少必要字段或验证地址不受信任", true,
                    OAuthContext(device, requestClock.ElapsedMilliseconds));
            Log.Info("微软登录；阶段=" + stage + "；HTTP=" + resp.Status + OAuthContext(device, requestClock.ElapsedMilliseconds)
                + "；有效期秒=" + device.ExpiresIn + OAuthDetails(resp, device.Code, device.UserCode));
            return device;
        }

        /// <summary>轮询设备授权；仅在授权待处理或要求降频时返回 null。</summary>
        public static Account Poll(DeviceCode code) => Poll(code, null);

        internal static Account Poll(DeviceCode code, Func<bool> canContinue)
        {
            if (Volatile.Read(ref code.Exchanged) != 0)
                throw new InvalidOperationException("本次设备码已兑换，不会再次提交。");
            if (canContinue != null && !canContinue()) throw new OperationCanceledException("登录会话已结束，请重新开始。");
            if (code.DeadlineKnown && code.RemainingMilliseconds == 0)
            {
                code.PollOutcome = "expired";
                throw new InvalidOperationException("设备码已过期，请重新开始登录。");
            }
            Interlocked.Increment(ref code.PollSequence);
            code.PollOutcome = "exchange_unconfirmed";
            var form = new Dictionary<string, string>
            {
                { "client_id", ClientId },
                { "grant_type", "urn:ietf:params:oauth:grant-type:device_code" },
                { "device_code", code.Code }
            };
            const string stage = "Microsoft 设备码换令牌";
            var requestClock = Stopwatch.StartNew();
            var resp = Request(stage, () => HttpApi.PostForm(TokenUrl, form, code.UseSystemProxy),
                () => OAuthContext(code, requestClock.ElapsedMilliseconds));
            requestClock.Stop();
            return CompleteDeviceResponse(code, resp, (token, refresh) =>
            {
                if (canContinue != null && !canContinue()) throw new OperationCanceledException("登录会话已结束，请重新开始。");
                return CompleteLogin(token, null, refresh, code.UseSystemProxy, code.XboxOnly);
            }, requestClock.ElapsedMilliseconds);
        }

        internal static Account CompleteDeviceResponse(DeviceCode code, HttpApi.Response resp,
            Func<Dictionary<string, object>, string, Account> complete, long? requestMs = null)
        {
            const string stage = "Microsoft 设备码换令牌";
            string error = Json.Str(resp.Json, "error");
            if (resp.Status == 400 || resp.Ok)
            {
                if (error == "authorization_pending" || error == "slow_down")
                {
                    if (error == "slow_down") code.Interval = (int)Math.Min(int.MaxValue, (long)code.Interval + 5);
                    Log.Info("微软登录；阶段=" + stage + "；HTTP=" + resp.Status + "；错误码=" + error + OAuthContext(code, requestMs)
                        + OAuthDetails(resp, code.Code, code.UserCode));
                    return null;
                }
            }
            string access = Json.Str(resp.Json, "access_token");
            string refresh = Json.Str(resp.Json, "refresh_token");
            if (!resp.Ok || resp.Json == null || !string.IsNullOrEmpty(error)
                || string.IsNullOrWhiteSpace(access) || (!code.XboxOnly && string.IsNullOrWhiteSpace(refresh)))
            {
                code.PollOutcome = error == "expired_token" ? "expired" : error == "invalid_grant" ? "invalid_grant"
                    : resp.Ok ? "exchange_unconfirmed" : "exchange_failed";
                throw Failure(stage, resp, error == "expired_token" ? "设备码已过期，请重新开始登录"
                    : error == "authorization_declined" || error == "access_denied" ? "用户拒绝了授权"
                    : "授权未完成或响应缺少令牌，请重新开始登录", true, OAuthContext(code, requestMs), deviceExchange: true,
                    sensitiveValues: new[] { code.Code, code.UserCode, access, refresh });
            }
            Volatile.Write(ref code.Exchanged, 1);
            Log.Info("微软登录；阶段=" + stage + "；HTTP=" + resp.Status + "；结果=已兑换" + OAuthContext(code, requestMs)
                + OAuthDetails(resp, code.Code, code.UserCode, access, refresh));
            return complete(resp.Json, code.XboxOnly ? null : refresh);
        }

        /// <summary>用 refresh_token 换取新的访问令牌并完成 Xbox/Minecraft 认证。</summary>
        public static Account Refresh(Account account)
        {
            string diagnosticId = Guid.NewGuid().ToString("N");
            var clock = Stopwatch.StartNew();
            bool useSystemProxy = UseSystemProxyForMicrosoftAuth();
            string Context() => "；诊断编号=" + diagnosticId + "；会话毫秒=" + clock.ElapsedMilliseconds
                + "；网络通道=" + NetworkRoute(useSystemProxy);
            bool exchanged = false;
            try
            {
                var result = RefreshAccount(account, Context, () => exchanged = true, useSystemProxy);
                Log.Info("微软凭据刷新；终态=completed" + Context());
                return result;
            }
            catch
            {
                Log.Info("微软凭据刷新；终态=" + (exchanged ? "post_exchange_failed" : "exchange_failed") + Context());
                throw;
            }
        }

        private static Account RefreshAccount(Account account, Func<string> context, Action exchanged, bool useSystemProxy)
        {
            var form = new Dictionary<string, string>
            {
                { "client_id", ClientId },
                { "grant_type", "refresh_token" },
                { "refresh_token", account.RefreshToken },
                { "scope", Scope }
            };
            const string stage = "Microsoft 缓存凭据刷新";
            var resp = Request(stage, () => HttpApi.PostForm(TokenUrl, form, useSystemProxy), context);
            string error = Json.Str(resp.Json, "error");
            if (!resp.Ok || resp.Json == null || !string.IsNullOrEmpty(error) || string.IsNullOrWhiteSpace(Json.Str(resp.Json, "access_token")))
                throw Failure(stage, resp, "未能刷新登录凭据", true, context(), sensitiveValues: new[] { account.RefreshToken });
            string refresh = Json.Str(resp.Json, "refresh_token");
            exchanged();
            Log.Info("微软登录；阶段=" + stage + "；HTTP=" + resp.Status + "；结果=已兑换" + context());
            return CompleteLogin(resp.Json, account, string.IsNullOrWhiteSpace(refresh) ? account.RefreshToken : refresh, useSystemProxy);
        }

        internal static bool IsValidXuid(string xuid)
        {
            return ulong.TryParse(xuid, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                && id != 0 && xuid == id.ToString(CultureInfo.InvariantCulture);
        }

        private static Account CompleteLogin(Dictionary<string, object> tokenJson, Account existing, string refreshToken,
            bool useSystemProxy, bool xboxOnly = false)
        {
            string accessToken = Json.Str(tokenJson, "access_token");

            // 1) Xbox Live
            var xblProps = new Dictionary<string, object>
            {
                { "AuthMethod", "RPS" },
                { "SiteName", "user.auth.xboxlive.com" },
                { "RpsTicket", "d=" + accessToken }
            };
            var xbl = Request("Xbox Live 令牌交换", () => HttpApi.PostJsonWithHeaders(XblUrl, new Dictionary<string, object>
            {
                { "Properties", xblProps },
                { "RelyingParty", "http://auth.xboxlive.com" },
                { "TokenType", "JWT" }
            }, null, "application/json", XboxContractHeaders(), useSystemProxy));
            if (!xbl.Ok || xbl.Json == null)
                throw Failure("Xbox Live 令牌交换", xbl, "认证请求未成功");
            string xblToken = Json.Str(xbl.Json, "Token");
            var xui = Json.Obj(xbl.Json, "DisplayClaims");
            var xuiList = Json.Arr(xui, "xui");
            string userHash = xuiList.Count > 0 ? Json.Str(Json.AsObject(xuiList[0]), "uhs") : null;
            if (string.IsNullOrWhiteSpace(xblToken) || string.IsNullOrWhiteSpace(userHash))
                throw Failure("Xbox Live 令牌交换", xbl, "响应缺少 Xbox 令牌或用户哈希");

            // 2) XSTS
            var xsts = Request("Xbox XSTS 令牌交换", () => HttpApi.PostJsonWithHeaders(XstsUrl, new Dictionary<string, object>
                {
                    { "Properties", new Dictionary<string, object> { { "SandboxId", "RETAIL" }, { "UserTokens", new List<object> { xblToken } } } },
                    { "RelyingParty", xboxOnly ? "http://xboxlive.com" : "rp://api.minecraftservices.com/" },
                    { "TokenType", "JWT" }
                }, null, "application/json", XboxContractHeaders(), useSystemProxy));
            string xuid;
            string xstsToken = RequireXstsToken(xsts, out xuid);
            var xstsClaims = Json.Arr(Json.Obj(xsts.Json, "DisplayClaims"), "xui");
            var identity = xstsClaims.Count > 0 ? Json.AsObject(xstsClaims[0]) : null;
            string xstsUserHash = Json.Str(identity, "uhs");
            if (!string.IsNullOrWhiteSpace(xstsUserHash) && !string.Equals(userHash, xstsUserHash, StringComparison.Ordinal))
                throw Failure("Xbox XSTS 令牌交换", xsts, "Xbox 用户哈希不一致");

            if (xboxOnly)
            {
                // XUID 必须来自 XSTS 的字符串声明，不能用用户哈希或可能丢失精度的 JSON 数字代替。
                if (!(Json.Get(identity, "xid") is string) || !IsValidXuid(xuid))
                    throw Failure("Xbox XSTS 令牌交换", xsts, "未获取到有效的 Xbox 用户 ID（XUID），请确认该账号已创建 Xbox 个人资料");
                var gamertag = Json.Get(identity, "gtg") as string;
                return new Account { Kind = "microsoft", Xuid = xuid, Name = gamertag?.Trim() ?? "" };
            }

            // 3) Minecraft 服务
            string xToken = "XBL3.0 x=" + userHash + ";" + xstsToken;
            var mc = Request("Minecraft Services 启动器令牌兑换", () => HttpApi.PostJson(McLoginUrl,
                new Dictionary<string, object> { { "xtoken", xToken }, { "platform", "PC_LAUNCHER" } },
                null, "application/json", useSystemProxy));
            string mcToken = Json.Str(mc.Json, "access_token");
            long expiresIn = Json.Long(mc.Json, "expires_in", 0);
            if (!mc.Ok || string.IsNullOrWhiteSpace(mcToken) || expiresIn <= 0 || expiresIn > int.MaxValue)
                throw Failure("Minecraft Services 启动器令牌兑换", mc, "响应未成功或缺少有效令牌及有效期", context: "；响应体不记录");
            long expiresAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + expiresIn;

            // Ownership is checked before profile lookup. Unknown/empty items never imply ownership.
            var entitlement = Request("Minecraft Java 资格验证", () => HttpApi.Get(
                EntitlementsUrl + "?requestId=" + Guid.NewGuid().ToString("D"), mcToken, useSystemProxy));
            string entitlementKind = ClassifyJavaEntitlement(entitlement);
            Log.Info("微软登录；阶段=Minecraft Java 资格验证；HTTP=" + entitlement.Status + "；结果=" + entitlementKind);
            if (entitlementKind == "unavailable")
                throw Failure("Minecraft Java 资格验证", entitlement, "资格服务暂时无法验证；账号未更改");
            if (entitlementKind == "no_java") throw new MinecraftNoJavaEntitlementException();

            // 4) 档案
            var profile = Request("Minecraft 档案", () => HttpApi.Get(ProfileUrl, mcToken, useSystemProxy));
            if (IsProfileMissing(profile))
            {
                Failure("Minecraft 档案", profile, "未找到 Java 版档案");
                throw new MinecraftProfileMissingException();
            }
            if (profile.Json == null || !profile.Ok)
                throw Failure("Minecraft 档案", profile, "无法读取档案，请检查账号购买资格或网络后重试");
            string name = Json.Str(profile.Json, "name");
            string uuid = Json.Str(profile.Json, "id");
            if (string.IsNullOrWhiteSpace(name) || !Guid.TryParse(uuid, out _))
                throw Failure("Minecraft 档案", profile, "响应缺少有效的玩家名或 UUID");
            if (existing != null && !string.Equals((existing.Uuid ?? "").Replace("-", ""), uuid.Replace("-", ""), StringComparison.OrdinalIgnoreCase))
                throw Failure("Minecraft 档案", profile, "刷新的账号与现有账号不一致");
            var account = existing ?? new Account();
            account.Kind = "microsoft";
            account.Name = name;
            account.Uuid = uuid;
            account.AccessToken = mcToken;
            account.RefreshToken = refreshToken;
            UpdateSkinFromProfile(account, profile.Json);
            account.Xuid = xuid;
            account.ExpiresAtUnix = expiresAt;
            Log.Info("微软登录成功；阶段=Minecraft 档案；HTTP=" + profile.Status);
            return account;
        }

        internal static string ClassifyJavaEntitlement(HttpApi.Response response)
        {
            if (response == null || !response.Ok || response.Json == null) return "unavailable";
            // A missing or unreadable list is not evidence of an empty purchase history.
            var items = Json.Get(response.Json, "items") as List<object>;
            if (items == null) return "unavailable";
            bool permanent = false, playable = false, subscriptionCandidate = false, incomplete = false;
            foreach (object item in items)
            {
                string name = Json.Get(Json.AsObject(item), "name") as string;
                if (string.IsNullOrWhiteSpace(name)) incomplete = true;
                else if (name == "product_minecraft") permanent = true;
                else if (name == "game_minecraft") playable = true;
                else if (name == "product_game_pass_pc" || name == "product_game_pass_ultimate") subscriptionCandidate = true;
            }
            return permanent ? "permanent_java" : playable ? "playable_ownership_unclassified"
                : subscriptionCandidate ? "subscription_candidate_unverified" : incomplete ? "unavailable" : "no_java";
        }

        internal static string NormalizeSkinUrl(string value)
        {
            Uri uri;
            if (!Uri.TryCreate(value, UriKind.Absolute, out uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0
                || !string.Equals(uri.Host, "textures.minecraft.net", StringComparison.OrdinalIgnoreCase)
                || !System.Text.RegularExpressions.Regex.IsMatch(uri.AbsolutePath, @"^/texture/[0-9a-fA-F]{32,64}$"))
                return "";
            return "https://textures.minecraft.net" + uri.AbsolutePath;
        }

        internal static void UpdateSkinFromProfile(Account account, Dictionary<string, object> profile)
        {
            account.MinecraftSkinUrl = "";
            account.SkinModel = "";
            foreach (object item in Json.Arr(profile, "skins"))
            {
                var skin = Json.AsObject(item);
                if (!string.Equals(Json.Str(skin, "state"), "ACTIVE", StringComparison.OrdinalIgnoreCase)) continue;
                var url = NormalizeSkinUrl(Json.Str(skin, "url"));
                if (url.Length == 0) continue;
                account.MinecraftSkinUrl = url;
                account.SkinModel = Json.Str(skin, "variant", "");
                break;
            }
        }

        internal static bool TryFetchSkinProfile(Account account, out Dictionary<string, object> profile)
        {
            profile = null;
            if (account.NeedsReauth) return false;
            try
            {
                var resp = HttpApi.Get(ProfileUrl, account.AccessToken);
                Guid expected, received;
                if (!resp.Ok || !Guid.TryParse(account.Uuid, out expected)
                    || !Guid.TryParse(Json.Str(resp.Json, "id"), out received) || expected != received) return false;
                profile = resp.Json;
                return true;
            }
            catch (IOException) { return false; }
        }

        private static Dictionary<string, string> XboxContractHeaders()
        {
            // Xbox Live / XSTS REST API 要求声明协议版本；缺失时服务可能以
            // 非成功状态返回 XErr，而旧逻辑会把错误响应误报为“XSTS 返回数据异常”。
            return new Dictionary<string, string> { { "x-xbl-contract-version", "1" } };
        }

        /// <summary>验证 XSTS 响应并返回 XSTS token；日志仅包含响应结构和错误码，不记录令牌值。</summary>
        internal static string RequireXstsToken(HttpApi.Response response, out string xuid)
        {
            xuid = "";
            if (response == null) throw new Exception("XSTS 请求未收到响应，请检查网络后重试。");

            long xerr = ReadXstsErrorCode(response.Json);
            Log.Info("微软登录；阶段=Xbox XSTS 令牌交换；HTTP=" + response.Status
                + "；XErr=" + (xerr == 0 ? "无" : xerr.ToString()));

            if (xerr != 0)
            {
                string mapped = XstsErrorMessage(xerr);
                Log.Warn("微软登录失败；阶段=Xbox XSTS 令牌交换；HTTP=" + response.Status + "；XErr=" + xerr
                    + "；描述=" + (mapped ?? "Xbox 拒绝认证"));
                if (!string.IsNullOrEmpty(mapped)) throw new Exception(mapped);
                throw new Exception("Xbox XSTS 拒绝了此账号的认证（HTTP " + response.Status + "，Xbox 错误码 "
                    + xerr + "）。请检查 Xbox 账号状态，或稍后重试。");
            }

            if (!response.Ok)
            {
                Failure("Xbox XSTS 令牌交换", response, "Xbox 认证响应未成功");
                if (response.Status == 408 || response.Status == 429)
                    throw new Exception("Xbox XSTS 服务暂时无法处理请求（HTTP " + response.Status + "），请稍后重试。");
                if (response.Status >= 500)
                    throw new Exception("Xbox XSTS 服务端暂时异常（HTTP " + response.Status + "），请稍后重试。");
                if (response.Status == 401 || response.Status == 403)
                    throw new Exception("Xbox XSTS 拒绝了认证请求（HTTP " + response.Status
                        + "，响应中没有可识别的 Xbox 错误码）。请重新登录微软账号并检查 Xbox 账号状态。");
                throw new Exception("Xbox XSTS 认证请求失败（HTTP " + response.Status
                    + "，响应中没有可识别的 Xbox 错误码），请检查网络或稍后重试。");
            }

            if (response.Json == null)
            {
                string kind = string.IsNullOrWhiteSpace(response.Body) ? "空响应" : "非有效 JSON 响应";
                throw Failure("Xbox XSTS 令牌交换", response, "Xbox 返回了" + kind);
            }

            string token = Json.Str(response.Json, "Token");
            if (string.IsNullOrWhiteSpace(token))
                throw Failure("Xbox XSTS 令牌交换", response, "Xbox 返回的 JSON 结构不完整，缺少令牌");

            var claims = Json.Obj(response.Json, "DisplayClaims");
            var xui = Json.Arr(claims, "xui");
            if (xui.Count > 0) xuid = Json.Str(Json.AsObject(xui[0]), "xid", "");
            return token;
        }

        private static long ReadXstsErrorCode(Dictionary<string, object> json)
        {
            if (json == null) return 0;
            foreach (KeyValuePair<string, object> item in json)
            {
                if (string.Equals(item.Key, "XErr", StringComparison.OrdinalIgnoreCase))
                    return Json.Long(new Dictionary<string, object> { { "code", item.Value } }, "code", 0);
            }
            return 0;
        }

        private static string XstsErrorMessage(long code)
        {
            switch (code)
            {
                case 2148916233:
                    return "此 Microsoft 账号尚未创建 Xbox 个人资料。请先登录 Xbox 官网完成个人资料设置，再返回 PEL 重试。";
                case 2148916235:
                    return "Xbox Live 在此账号所属地区不可用或受到限制。请检查 Microsoft/Xbox 账号地区与服务可用性。";
                case 2148916236:
                    return "此 Xbox 账号需要完成成人身份验证。请前往 Xbox 官网完成验证后重试。";
                case 2148916237:
                    return "此 Xbox 账号需要完成年龄验证。请前往 Xbox 官网完成验证后重试。";
                case 2148916238:
                    return "此账号被识别为未成年账号，需要由成年人将其加入 Microsoft 家庭组并完成监护人同意后再登录。";
                default:
                    return null;
            }
        }

        internal static bool IsProfileMissing(HttpApi.Response response)
        {
            if (response == null) return false;
            if (response.Status == 404) return true;
            if (response.Ok || response.Status == 401 || response.Status == 403) return false;
            var error = response.Json == null ? "" : Json.Str(response.Json, "error");
            var message = response.Json == null ? "" : Json.Str(response.Json, "errorMessage");
            var cause = response.Json == null ? "" : Json.Str(response.Json, "cause");
            string text = (error + " " + message + " " + cause).ToLowerInvariant();
            return text.Contains("minecraft profile not found")
                || text.Contains("minecraft profile does not exist")
                || text.Contains("java profile not found");
        }
    }

    internal sealed class AuthlibProfile
    {
        public string Id = "";
        public string Name = "";

        public Dictionary<string, object> ToJson()
        {
            return new Dictionary<string, object> { { "id", Id }, { "name", Name } };
        }
    }

    internal sealed class AuthlibLoginResult
    {
        public Account Account;
        public string Session;
        public List<AuthlibProfile> Profiles = new List<AuthlibProfile>();
    }

    /// <summary>外置登录（Authlib-Injector 兼容服务器）。</summary>
    public static class AuthlibAuth
    {
        private sealed class PendingLogin
        {
            public string Server;
            public string AccessToken;
            public string ClientToken;
            public DateTime ExpiresAtUtc;
            public List<AuthlibProfile> Profiles;
        }

        private static readonly object PendingGate = new object();
        private static readonly Dictionary<string, PendingLogin> Pending = new Dictionary<string, PendingLogin>();

        /// <summary>规范化 Authlib-Injector 兼容的 Yggdrasil API 地址。</summary>
        public static string Normalize(string input)
        {
            if (string.IsNullOrWhiteSpace(input)) throw new Exception("请输入验证服务器地址");
            string url = input.Trim();
            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                url = "https://" + url;
            Uri parsed;
            if (!Uri.TryCreate(url, UriKind.Absolute, out parsed)
                || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
                || !string.IsNullOrEmpty(parsed.UserInfo) || !string.IsNullOrEmpty(parsed.Query) || !string.IsNullOrEmpty(parsed.Fragment))
                throw new Exception("服务器地址无效。请输入 Yggdrasil API 基础地址，例如 https://example.com/api/yggdrasil");

            var builder = new UriBuilder(parsed);
            string path = builder.Path.TrimEnd('/');
            if (!path.EndsWith("/authserver", StringComparison.OrdinalIgnoreCase))
            {
                if (path.EndsWith("/api/yggdrasil", StringComparison.OrdinalIgnoreCase)) path += "/authserver";
            }
            builder.Path = path;
            return builder.Uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        }

        public static string RootOf(string authServer)
        {
            string s = authServer.TrimEnd('/');
            if (s.EndsWith("/authserver", StringComparison.OrdinalIgnoreCase)) return s.Substring(0, s.Length - "/authserver".Length);
            return s;
        }

        internal static AuthlibLoginResult Login(string authServer, string email, string password)
        {
            string server = Normalize(authServer);
            string clientToken = HttpApi.RandomToken();
            var resp = HttpApi.PostJson(server + "/authenticate", new Dictionary<string, object>
            {
                { "agent", new Dictionary<string, object> { { "name", "Minecraft" }, { "version", 1 } } },
                { "username", email },
                { "password", password },
                { "clientToken", clientToken },
                { "requestUser", true }
            }, null, "application/json");
            if (!resp.Ok || resp.Json == null)
            {
                string msg = resp.Json != null ? Json.Str(resp.Json, "errorMessage") : null;
                if (string.IsNullOrEmpty(msg)) msg = "HTTP " + resp.Status;
                throw new Exception("外置登录失败：" + TranslateAuthError(msg));
            }
            string token = Json.Str(resp.Json, "accessToken");
            if (string.IsNullOrWhiteSpace(token))
                throw new Exception("认证服务器未返回访问令牌，请检查 Yggdrasil 服务是否兼容。");

            var profiles = ParseProfiles(Json.Arr(resp.Json, "availableProfiles"));
            var selected = ParseProfile(Json.Obj(resp.Json, "selectedProfile"));
            if (selected != null)
            {
                var canonical = profiles.FirstOrDefault(profile => SameProfile(profile, selected));
                if (canonical != null) selected = canonical;
                return new AuthlibLoginResult { Account = MakeAccount(server, token, selected) };
            }

            if (profiles.Count == 0)
                throw new Exception("认证成功，但该账号没有可用的 Minecraft 游戏角色。请先在皮肤站创建或绑定角色。");
            if (profiles.Count == 1)
                return new AuthlibLoginResult { Account = BindProfile(server, token, clientToken, profiles[0]) };

            // Yggdrasil 在账号有多个角色时允许 authenticate 不返回 selectedProfile；
            // 暂存短期令牌，只把角色列表和随机会话 ID 交给本地 UI。
            var session = HttpApi.RandomToken();
            lock (PendingGate)
            {
                PrunePending();
                while (Pending.Count >= 12) Pending.Remove(Pending.OrderBy(pair => pair.Value.ExpiresAtUtc).First().Key);
                Pending[session] = new PendingLogin
                {
                    Server = server, AccessToken = token, ClientToken = clientToken,
                    ExpiresAtUtc = DateTime.UtcNow.AddMinutes(5), Profiles = profiles
                };
            }
            return new AuthlibLoginResult { Session = session, Profiles = profiles };
        }

        internal static Account SelectProfile(string session, string profileId)
        {
            PendingLogin pending;
            AuthlibProfile profile;
            lock (PendingGate)
            {
                PrunePending();
                if (string.IsNullOrWhiteSpace(session) || !Pending.TryGetValue(session, out pending))
                    throw new InvalidOperationException("角色选择已过期，请重新登录外置账号。");
                profile = pending.Profiles.FirstOrDefault(item => string.Equals(item.Id, profileId, StringComparison.OrdinalIgnoreCase));
                if (profile == null) throw new InvalidOperationException("请选择本次登录返回的游戏角色。");
            }

            var account = BindProfile(pending.Server, pending.AccessToken, pending.ClientToken, profile);
            lock (PendingGate) Pending.Remove(session);
            return account;
        }

        internal static bool CancelLogin(string session)
        {
            lock (PendingGate) return !string.IsNullOrWhiteSpace(session) && Pending.Remove(session);
        }

        private static void PrunePending()
        {
            foreach (string key in Pending.Where(pair => pair.Value.ExpiresAtUtc <= DateTime.UtcNow).Select(pair => pair.Key).ToArray())
                Pending.Remove(key);
        }

        private static List<AuthlibProfile> ParseProfiles(IEnumerable<object> rawProfiles)
        {
            var profiles = new List<AuthlibProfile>();
            foreach (object raw in rawProfiles ?? Enumerable.Empty<object>())
            {
                var profile = ParseProfile(raw as Dictionary<string, object>);
                if (profile == null || profiles.Any(item => SameProfile(item, profile))) continue;
                profiles.Add(profile);
            }
            return profiles;
        }

        private static AuthlibProfile ParseProfile(Dictionary<string, object> value)
        {
            if (value == null) return null;
            string name = Json.Str(value, "name", "").Trim();
            string id = Json.Str(value, "id", "").Trim();
            return string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(id)
                ? null : new AuthlibProfile { Name = name, Id = id };
        }

        private static bool SameProfile(AuthlibProfile left, AuthlibProfile right)
        {
            if (left == null || right == null) return false;
            return string.Equals(left.Id.Replace("-", ""), right.Id.Replace("-", ""), StringComparison.OrdinalIgnoreCase);
        }

        private static Account BindProfile(string server, string token, string clientToken, AuthlibProfile profile)
        {
            var resp = HttpApi.PostJson(server + "/refresh", new Dictionary<string, object>
            {
                { "accessToken", token }, { "clientToken", clientToken }, { "requestUser", true },
                { "selectedProfile", new Dictionary<string, object> { { "id", profile.Id }, { "name", profile.Name } } }
            }, null, "application/json");
            if (!resp.Ok || resp.Json == null)
            {
                string msg = resp.Json != null ? Json.Str(resp.Json, "errorMessage") : null;
                if (string.IsNullOrEmpty(msg)) msg = "HTTP " + resp.Status;
                throw new Exception("选择外置账号角色失败：" + TranslateAuthError(msg));
            }
            string refreshedToken = Json.Str(resp.Json, "accessToken");
            if (string.IsNullOrWhiteSpace(refreshedToken))
                throw new Exception("认证服务器未返回角色绑定后的访问令牌，请重新登录。");
            var returnedProfile = ParseProfile(Json.Obj(resp.Json, "selectedProfile"));
            if (returnedProfile != null && !SameProfile(profile, returnedProfile))
                throw new Exception("认证服务器返回的游戏角色与所选角色不一致，请重试。");
            return MakeAccount(server, refreshedToken, returnedProfile ?? profile);
        }

        private static Account MakeAccount(string server, string token, AuthlibProfile profile)
        {
            return new Account
            {
                Kind = "authlib", Name = profile.Name, Uuid = profile.Id, AccessToken = token,
                AuthServer = RootOf(server), ExpiresAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600
            };
        }

        public static Account Refresh(Account account)
        {
            if (account.Type != AccountKind.Authlib || string.IsNullOrEmpty(account.AccessToken)) throw new Exception("没有可用的登录凭据");
            string server = Normalize(account.AuthServer);
            var resp = HttpApi.PostJson(server + "/refresh", new Dictionary<string, object>
            {
                { "accessToken", account.AccessToken },
                { "requestUser", true }
            }, null, "application/json");
            if (!resp.Ok || resp.Json == null) throw new Exception("外置登录凭据已失效，请重新登录");
            string token = Json.Str(resp.Json, "accessToken");
            if (string.IsNullOrEmpty(token)) throw new Exception("外置登录返回数据异常");
            account.AccessToken = token;
            account.ExpiresAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600;
            return account;
        }

        public static string TranslateAuthError(string message)
        {
            if (string.IsNullOrEmpty(message)) return "未知错误";
            string m = message.ToLowerInvariant();
            if ((m.Contains("email") && (m.Contains("not verified") || m.Contains("verify your email") || m.Contains("verify email")))
                || (message.Contains("邮箱") && (message.Contains("未验证") || message.Contains("验证邮箱"))))
                return "邮箱尚未验证。请先登录该皮肤站官网完成邮箱验证，再回到启动器重试。";
            if (m.Contains("invalid credentials") || m.Contains("invalid_credentials")) return "账号或密码错误";
            if (m.Contains("user_not_found")) return "账号不存在";
            if (m.Contains("invalid token") || m.Contains("invalidtoken")) return "凭据已失效，请重新登录";
            return message;
        }
    }
}
