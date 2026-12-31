using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Geode.Core;
using Microsoft.Win32;

namespace Pel
{
    /// <summary>
    /// 基岩版 Xbox 账号切换。
    /// XboxLive 的本机标识用于识别和保存已有账号，不是游戏登录凭据。
    /// 微软授权可以添加身份，但不能代替 Windows 登录或证明游戏会话已切换。
    /// </summary>
    internal static class BedrockAccounts
    {
        private const string XboxLiveSubKey = @"SOFTWARE\Microsoft\XboxLive";
        private static readonly object Gate = new object();

        private static string FilePath
        {
            get { return Path.Combine(Store.AppDir, "bedrock-accounts.json"); }
        }

        private static string BackupPath
        {
            get { return Path.Combine(Store.AppDir, "bedrock-accounts-backup.json"); }
        }

        public static object State()
        {
            lock (Gate)
            {
                List<Dictionary<string, object>> list;
                try { list = Load(); }
                catch (Exception ex)
                {
                    // 清单不可读时仍允许登录和刷新，禁止把损坏的清单当成空列表写回。
                    return BuildState(new List<Dictionary<string, object>>(), ex.Message);
                }
                return BuildState(list);
            }
        }

        public static object Login(Dictionary<string, object> body)
        {
            // 打开登录入口不依赖本地账号、XUID 或清单。用户返回后由前端另行查询。
            if (MinecraftRunning()) return Fail("请先关闭 Minecraft 基岩版，再切换 Xbox 账号。");
            try
            {
                bool? visible = BedrockGame.OpenXboxLogin(Str(body, "target"), Json.Bool(Json.Pick(body, "fallback")));
                return new Dictionary<string, object> { { "ok", true }, { "gameBarVisible", visible } };
            }
            catch (Exception ex) { return Fail(ex.Message); }
        }

        private static bool ValidIdentity(Account account) =>
            account != null && account.Type == AccountKind.Microsoft && MicrosoftAuth.IsValidXuid(account.Xuid);

        private static bool CanImport(Account account) =>
            ValidIdentity(account) && !account.NeedsReauth && !string.IsNullOrWhiteSpace(account.Id);

        private static object[] Importable(List<Dictionary<string, object>> list, List<Account> sources)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in list) seen.Add(Str(row, "xuid"));
            var result = new List<object>();
            foreach (var source in sources)
            {
                if (!CanImport(source) || !seen.Add(source.Xuid)) continue;
                result.Add(new Dictionary<string, object> { ["id"] = source.Id, ["name"] = source.Name });
            }
            return result.ToArray();
        }

        private static Account FindImport(Dictionary<string, object> body, List<Account> sources)
        {
            // 只接受 PEL 账号 ID；不按玩家名回退，不接受前端提供的身份信息。
            var id = Json.Pick(body, "id") as string;
            if (string.IsNullOrWhiteSpace(id) || body.Count != 1) return null;
            var source = sources.Find(a => a.Id == id);
            return CanImport(source) ? source : null;
        }

        internal static object Import(Dictionary<string, object> body)
        {
            try
            {
                var source = FindImport(body, Accounts.All);
                if (source == null) return Fail("该账号不可用，请重新登录微软账号后再添加。");
                return AddIdentity(source, fromXbox: false);
            }
            catch (Exception ex) { return Fail("导入微软账号失败：" + ex.Message); }
        }

        // 仅接收登录流程验证过的 XSTS 身份；此账号不带 Java 版登录凭据。
        internal static object AddAuthorized(Account account)
        {
            if (!ValidIdentity(account)) return Fail("未获取到有效的 Xbox 账号，请重新登录。");
            return AddIdentity(account, fromXbox: true);
        }

        private static object AddIdentity(Account account, bool fromXbox)
        {
            lock (Gate)
            {
                try
                {
                    var list = Load();
                    if (MergeIdentity(list, account, fromXbox, Snapshot())) SaveList(list);
                    var result = BuildState(list);
                    result["addedXuid"] = account.Xuid;
                    return result;
                }
                catch (Exception ex) { return Fail("添加 Xbox 账号失败：" + ex.Message); }
            }
        }

        private static bool MergeIdentity(List<Dictionary<string, object>> list, Account account,
            bool fromXbox, Dictionary<string, object> current)
        {
            var item = list.Find(row => Str(row, "xuid") == account.Xuid);
            // 不覆盖已有快照。只有本机 XUID 一致时，才可用真实的注册表数据补齐。
            if (item != null && Json.Obj(item["values"]).Count > 0) return false;
            if (MatchesSnapshot(account.Xuid, current))
            {
                SaveSnapshot(list, current, null);
                return true;
            }
            if (item != null) return false;
            string name = (account.Name ?? "").Trim();
            list.Insert(0, new Dictionary<string, object>
            {
                ["id"] = Guid.NewGuid().ToString("N"),
                ["xuid"] = account.Xuid,
                ["label"] = name.Length > 0 ? name : XuidLabel(account.Xuid),
                ["gamertag"] = fromXbox ? name : "",
                ["values"] = new Dictionary<string, object>(),
                ["savedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            });
            return true;
        }

        public static object SaveCurrent(Dictionary<string, object> body)
        {
            lock (Gate)
            {
                try
                {
                    var list = Load();
                    SaveSnapshot(list, Snapshot(), body);
                    SaveList(list);
                    return BuildState(list);
                }
                catch (Exception ex)
                {
                    return Fail("保存 Xbox 账号失败：" + ex.Message);
                }
            }
        }

        private static void SaveSnapshot(List<Dictionary<string, object>> list,
            Dictionary<string, object> snapshot, Dictionary<string, object> body)
        {
            string xuid = Str(snapshot, "Xuid");
            if (!MicrosoftAuth.IsValidXuid(xuid))
                throw new InvalidOperationException("未检测到 Xbox 账号，请登录后刷新。");
            string expected = Str(body, "xuid");
            if (expected.Length > 0 && expected != xuid)
                throw new InvalidOperationException("检测到账号已变化，请刷新并确认后再保存。");

            string label = Str(body, "label").Trim();
            var item = list.Find(row => Str(row, "xuid") == xuid);
            if (item == null)
            {
                item = new Dictionary<string, object>
                {
                    ["id"] = Guid.NewGuid().ToString("N"),
                    ["xuid"] = xuid,
                    ["label"] = DefaultLabel(snapshot),
                };
                list.Insert(0, item);
            }
            if (label.Length > 0) item["label"] = label;
            item["gamertag"] = Str(snapshot, "Gamertag");
            item["accountId"] = Str(snapshot, "AccountId");
            item["userName"] = Str(snapshot, "UserName");
            item["values"] = snapshot;
            item["savedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        public static object Switch(Dictionary<string, object> body)
        {
            lock (Gate)
            {
                try
                {
                    var id = body != null && body.ContainsKey("id") ? Json.Str(body["id"], "") : "";
                    if (id.Length == 0) return Fail("缺少要切换的账号。");
                    var list = Load();
                    Dictionary<string, object> target = null;
                    foreach (var item in list)
                    {
                        if (Str(item, "id") == id) { target = item; break; }
                    }
                    if (target == null) return Fail("找不到这个已保存的账号。");

                    if (MinecraftRunning())
                        return Fail("请先关闭 Minecraft 基岩版，再切换 Xbox 账号。");

                    var values = Geode.Core.Json.AsObject(target.ContainsKey("values") ? target["values"] : null);
                    if (values == null || values.Count == 0) return Fail("请先在本机登录该 Xbox 账号，再保存账号。");

                    var targetValues = ValidateSnapshot(values);
                    if (!MatchesSnapshot(Str(target, "xuid"), targetValues))
                        return Fail("账号快照与清单不一致，请重新保存账号。");
                    SwitchWithRollback(targetValues, Snapshot, Restore);
                    return BuildState(list);
                }
                catch (Exception ex)
                {
                    return Fail("切换 Xbox 账号失败：" + ex.Message);
                }
            }
        }

        public static object Remove(Dictionary<string, object> body)
        {
            lock (Gate)
            {
                try
                {
                    var id = body != null && body.ContainsKey("id") ? Json.Str(body["id"], "") : "";
                    var list = Load();
                    list.RemoveAll(item => Str(item, "id") == id);
                    SaveList(list);
                    return BuildState(list);
                }
                catch (Exception ex)
                {
                    return Fail("删除 Xbox 账号失败：" + ex.Message);
                }
            }
        }

        private static bool MatchesSnapshot(string xuid, Dictionary<string, object> values) =>
            MicrosoftAuth.IsValidXuid(xuid) && Str(values, "Xuid") == xuid;

        private static Dictionary<string, object> BuildState(List<Dictionary<string, object>> list, string readError = null)
        {
            Dictionary<string, object> current = null;
            try { current = Snapshot(); }
            catch (Exception ex) { readError = readError ?? ex.Message; }
            var currentXuid = Str(current, "Xuid");
            if (!MicrosoftAuth.IsValidXuid(currentXuid)) currentXuid = "";
            var importable = Array.Empty<object>();
            if (readError == null)
            {
                try { importable = Importable(list, Accounts.All); }
                catch (Exception) { /* PEL 账号不可读时，仍允许管理本机 Xbox 账号。 */ }
            }
            var accounts = new List<object>();
            foreach (var item in list)
            {
                var xuid = Str(item, "xuid");
                accounts.Add(new Dictionary<string, object>
                {
                    { "id", Str(item, "id") },
                    { "label", Str(item, "label") },
                    { "gamertag", Str(item, "gamertag") },
                    { "xuid", xuid },
                    { "accountId", Str(item, "accountId") },
                    { "userName", Str(item, "userName") },
                    { "savedAt", item.ContainsKey("savedAt") ? item["savedAt"] : 0 },
                    { "hasSnapshot", MatchesSnapshot(xuid, Json.Obj(item["values"])) },
                    { "active", xuid.Length > 0 && xuid == currentXuid },
                });
            }
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "readError", readError },
                { "loginTarget", BedrockGame.XboxLoginTarget() },
                { "current", new Dictionary<string, object>
                    {
                        { "gamertag", Str(current, "Gamertag") },
                        { "xuid", currentXuid },
                        { "accountId", Str(current, "AccountId") },
                        { "userName", Str(current, "UserName") },
                        { "signedIn", currentXuid.Length > 0 },
                    }
                },
                { "accounts", accounts.ToArray() },
                { "importable", importable },
                { "gameRunning", MinecraftRunning() },
            };
        }

        private static string DefaultLabel(Dictionary<string, object> snapshot)
        {
            var tag = Str(snapshot, "Gamertag");
            if (tag.Length > 0) return tag;
            var mail = Str(snapshot, "UserName");
            if (mail.Length > 0) return mail;
            return XuidLabel(Str(snapshot, "Xuid"));
        }

        private static string XuidLabel(string xuid)
        {
            return xuid.Length > 4 ? "Xbox " + xuid.Substring(xuid.Length - 4) : "Xbox 账号";
        }

        private static bool MinecraftRunning()
        {
            try
            {
                var processes = Process.GetProcessesByName("Minecraft.Windows");
                foreach (var process in processes) process.Dispose();
                return processes.Length > 0;
            }
            catch { return false; }
        }

        // 只处理切换所需的账号标识，不枚举或改动其他注册表值。
        private static readonly string[] AccountFields = { "AccountId", "Xuid", "Gamertag", "UserName" };

        private static Dictionary<string, object> Snapshot()
        {
            var values = new Dictionary<string, object>();
            using (var key = Registry.CurrentUser.OpenSubKey(XboxLiveSubKey))
            {
                if (key == null) return values;
                foreach (var name in AccountFields)
                {
                    var data = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                    if (data != null) values[name] = EncodeValue(key.GetValueKind(name), data);
                }
            }
            return values;
        }

        // 整数用十进制字符串，避免 JSON double 丢失 64 位精度。字符串不按前缀猜测二进制类型。
        private static Dictionary<string, object> EncodeValue(RegistryValueKind kind, object data)
        {
            string text;
            switch (kind)
            {
                case RegistryValueKind.DWord:
                case RegistryValueKind.QWord:
                case RegistryValueKind.String:
                case RegistryValueKind.ExpandString:
                    text = Convert.ToString(data, CultureInfo.InvariantCulture);
                    break;
                case RegistryValueKind.Binary:
                    text = Convert.ToBase64String((byte[])data);
                    break;
                default: throw new InvalidDataException("当前账号包含不支持的注册表类型，已停止切换。");
            }
            return new Dictionary<string, object> { ["kind"] = kind.ToString(), ["data"] = text };
        }

        private static object DecodeValue(Dictionary<string, object> item, out RegistryValueKind kind)
        {
            string text = Json.Pick(item, "data") as string;
            if (text == null) throw new InvalidDataException("账号快照缺少数据。");
            switch (Json.Pick(item, "kind") as string)
            {
                case "DWord": kind = RegistryValueKind.DWord; return int.Parse(text, CultureInfo.InvariantCulture);
                case "QWord": kind = RegistryValueKind.QWord; return long.Parse(text, CultureInfo.InvariantCulture);
                case "String": kind = RegistryValueKind.String; return text;
                case "ExpandString": kind = RegistryValueKind.ExpandString; return text;
                case "Binary": kind = RegistryValueKind.Binary; return Convert.FromBase64String(text);
                default: throw new InvalidDataException("账号快照类型不受支持。");
            }
        }

        private static Dictionary<string, object> ValidateSnapshot(Dictionary<string, object> values)
        {
            var result = new Dictionary<string, object>();
            foreach (string name in AccountFields)
            {
                if (!values.TryGetValue(name, out object raw)) continue;
                var field = Json.Obj(raw);
                if (field == null)
                {
                    // 旧版未保存类型。普通字符串仍兼容，数值或带二进制前缀的内容不能无损推断。
                    if (!(raw is string legacy) || legacy.StartsWith("base64:", StringComparison.Ordinal))
                        throw new InvalidDataException("旧版快照缺少类型信息，请先在游戏内登录目标账号，再回到 PEL 重新保存该账号。");
                    field = EncodeValue(RegistryValueKind.String, legacy);
                }
                try
                {
                    var data = DecodeValue(field, out var kind);
                    result[name] = EncodeValue(kind, data);
                }
                catch (Exception e) when (e is FormatException || e is OverflowException)
                { throw new InvalidDataException("账号快照数据无效，请在游戏内登录后重新保存。"); }
            }
            return result;
        }

        private static void Restore(Dictionary<string, object> values)
        {
            using (var key = Registry.CurrentUser.CreateSubKey(XboxLiveSubKey))
            {
                if (key == null) throw new InvalidOperationException("无法打开 Xbox 账号注册表项。");
                foreach (string name in AccountFields)
                {
                    if (!values.TryGetValue(name, out object raw)) { key.DeleteValue(name, false); continue; }
                    var value = DecodeValue(Json.Obj(raw), out var kind);
                    key.SetValue(name, value, kind);
                }
                key.Flush();
            }
        }

        private static void SwitchWithRollback(Dictionary<string, object> target,
            Func<Dictionary<string, object>> read, Action<Dictionary<string, object>> write)
        {
            var original = ValidateSnapshot(read());
            string before = Json.Stringify(original);
            // 备份必须已落盘、可解密并通过核对，才允许改动系统设置。
            SaveProtected(BackupPath, before);
            if (ReadProtected(BackupPath) != before)
                throw new IOException("未能校验当前账号备份，未切换账号。");
            try
            {
                write(target);
                if (Json.Stringify(ValidateSnapshot(read())) != Json.Stringify(target))
                    throw new IOException("账号切换回读校验失败。");
            }
            catch (Exception failed)
            {
                try
                {
                    write(original);
                    if (Json.Stringify(ValidateSnapshot(read())) != before)
                        throw new IOException("原账号回读校验失败。");
                }
                catch (Exception restore)
                {
                    throw new IOException("账号切换失败且自动恢复未完成，请保留账号备份：" + BackupPath, restore);
                }
                throw new IOException("账号切换失败，已恢复原账号。", failed);
            }
        }

        private static string Str(Dictionary<string, object> obj, string key)
        {
            if (obj == null) return "";
            object v;
            if (!obj.TryGetValue(key, out v) || v == null) return "";
            if (v is Dictionary<string, object> field) return Json.Pick(field, "data") as string ?? "";
            return Convert.ToString(v, CultureInfo.InvariantCulture) ?? "";
        }

        private static object Fail(string message)
        {
            return new Dictionary<string, object> { { "ok", false }, { "error", message } };
        }

        private static readonly byte[] Purpose = Encoding.UTF8.GetBytes("PEL/BedrockAccounts/v1");

        private static string Unprotect(string text)
        {
            var envelope = Json.Obj(Json.Parse(text));
            if (Json.Pick(envelope, "protected") as string != "dpapi-v1" ||
                !(Json.Pick(envelope, "data") is string data)) throw new InvalidDataException("账号文件格式无效。");
            byte[] plain = ProtectedData.Unprotect(Convert.FromBase64String(data), Purpose, DataProtectionScope.CurrentUser);
            try { return Encoding.UTF8.GetString(plain); }
            finally { Array.Clear(plain, 0, plain.Length); }
        }

        private static string ReadProtected(string path) => Unprotect(File.ReadAllText(path, Encoding.UTF8));

        private static void SaveProtected(string path, string payload)
        {
            byte[] plain = Encoding.UTF8.GetBytes(payload);
            byte[] cipher;
            try { cipher = ProtectedData.Protect(plain, Purpose, DataProtectionScope.CurrentUser); }
            finally { Array.Clear(plain, 0, plain.Length); }
            var envelope = new Dictionary<string, object> {
                ["protected"] = "dpapi-v1", ["data"] = Convert.ToBase64String(cipher)
            };
            Directory.CreateDirectory(Store.AppDir);
            string temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var bytes = Encoding.UTF8.GetBytes(Json.Stringify(envelope));
                    file.Write(bytes, 0, bytes.Length);
                    file.Flush(true);
                }
                if (ReadProtected(temp) != payload) throw new IOException("无法校验 Xbox 账号文件。");
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        private static List<Dictionary<string, object>> Load()
        {
            var list = new List<Dictionary<string, object>>();
            string text;
            try { text = File.ReadAllText(FilePath, Encoding.UTF8); }
            catch (FileNotFoundException) when (!File.Exists(FilePath + ".bak")) { return list; }
            catch (DirectoryNotFoundException) { return list; }
            bool legacy = text.TrimStart().StartsWith("[", StringComparison.Ordinal);
            try
            {
                var rows = Json.Parse(legacy ? text : Unprotect(text)) as object[];
                if (rows == null) throw new InvalidDataException();
                foreach (var raw in rows)
                {
                    var item = Json.Obj(raw);
                    if (item == null || Str(item, "id").Length == 0 || Str(item, "xuid").Length == 0 ||
                        Json.Obj(Json.Pick(item, "values")) == null) throw new InvalidDataException();
                    list.Add(item);
                }
            }
            catch (Exception e) when (e is CryptographicException || e is ArgumentException || e is InvalidOperationException ||
                e is InvalidDataException || e is FormatException)
            {
                throw new InvalidDataException("Xbox 账号文件损坏或无法由当前 Windows 用户解密，原文件已保留。请检查账号文件及 .bak 备份。");
            }
            if (legacy) SaveList(list); // 仅在完整读取旧清单后才迁移；绝不把明文复制进 .bak。
            return list;
        }

        private static void SaveList(List<Dictionary<string, object>> list)
        {
            string payload = Json.Stringify(list);
            string previous = payload;
            if (File.Exists(FilePath))
            {
                string text = File.ReadAllText(FilePath, Encoding.UTF8);
                if (!text.TrimStart().StartsWith("[", StringComparison.Ordinal)) previous = Unprotect(text);
            }
            SaveProtected(FilePath + ".bak", previous);
            SaveProtected(FilePath, payload);
        }
    }
}
