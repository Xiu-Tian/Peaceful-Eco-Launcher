using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

namespace Pel
{
    /// <summary>
    /// 启动时处理上一次异常退出留下的 .installing 目录。
    /// 如果文件已经完整，就恢复为可启动实例；如果只是半个安装且没有用户数据，
    /// 就清掉，避免它永远占着同名目录并让游戏列表显示 0 个实例。
    /// </summary>
    internal static class InstallationRecovery
    {
        public static string LastNotice = "";
        private static bool recoveryComplete;

        public static void RecoverAll(Settings settings)
        {
            var notices = new List<string>();
            foreach (string root in Store.RegisteredGameDirs(settings))
            {
                using (Store.UseGameDir(root))
                {
                    try { notices.AddRange(VersionTransfer.RecoverTransfers(Store.VersionsDir(settings))); }
                    catch (Exception ex) { Geode.Core.Log.Warn("检查版本转移备份失败：" + ex.Message); }
                    Recover(settings);
                }
                if (!string.IsNullOrWhiteSpace(LastNotice)) notices.Add(LastNotice);
            }
            LastNotice = string.Join("\n", notices.Distinct(StringComparer.OrdinalIgnoreCase));
        }

        public static void Recover(Settings settings)
        {
            LastNotice = "";
            recoveryComplete = true;
            try
            {
                string root = Store.VersionsDir(settings);
                if (!Directory.Exists(root)) return;
                string stamp = StartupVersions.Fingerprint(settings);
                bool pending = Store.VersionDirectories(settings).Any(d => File.Exists(Path.Combine(d, ".installing")));
                string cachePath = "startup/recovery-" + RootToken(Store.McDir) + ".json";
                if (!pending && Json.Str(Cache.Read(cachePath, 0)) == stamp) return;

                foreach (string dir in Store.VersionDirectories(settings))
                {
                    try
                    {
                        RecoverOne(settings, root, dir);
                    }
                    catch (Exception ex)
                    {
                        recoveryComplete = false;
                        Geode.Core.Log.Warn("恢复未完成安装失败：" + Path.GetFileName(dir) + "；" + ex.Message);
                    }
                }

                RepairCorruptChains(settings);
                if (recoveryComplete && !Store.VersionDirectories(settings).Any(d => File.Exists(Path.Combine(d, ".installing"))))
                    Cache.Write(cachePath, Json.Stringify(StartupVersions.Fingerprint(settings)));
            }
            catch (Exception ex)
            {
                Geode.Core.Log.Warn("扫描未完成安装失败：" + ex.Message);
            }
        }

        private static string RootToken(string root)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(Path.GetFullPath(root))))
                    .Replace("-", "").Substring(0, 16).ToLowerInvariant();
        }

        internal static void RemoveRootCache(string root)
        {
            try { File.Delete(Path.Combine(Cache.Dir, "startup", "recovery-" + RootToken(Store.NormalizeMcDir(root)) + ".json")); } catch { }
        }

        private static void RecoverOne(Settings settings, string root, string dir)
        {
            string marker = Path.Combine(dir, ".installing");
            if (!File.Exists(marker)) return;

            string id = Path.GetFileName(dir);
            if (IsLiveMarker(marker)) return;

            string json = Path.Combine(dir, id + ".json");
            string jar = Path.Combine(dir, id + ".jar");
            bool jsonOk = File.Exists(json) && new FileInfo(json).Length > 2;
            bool jarOk = File.Exists(jar) && new FileInfo(jar).Length > 0;

            if (jsonOk && jarOk)
            {
                // 客户端和其它文件已经写到磁盘，只是进程在最后一步退出了。
                File.Delete(marker);
                EnsureInstanceRecord(id, json);
                LastNotice = "已恢复上次未完成的安装：" + id;
                Geode.Core.Log.Info(LastNotice);
                return;
            }

            if (OnlyInstallArtifacts(id, dir))
            {
                // 没有存档、模组或配置等用户数据，可以安全清理到一半的目录。
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) == 0)
                {
                    Directory.Delete(Geode.Core.ModpackInstaller.ExtendedArchiveIoPath(dir), true);
                    LibraryFolders.RemoveVersion(id);
                }
                LastNotice = "已清理上次未完成的安装：" + id;
                Geode.Core.Log.Warn(LastNotice);
                return;
            }

            // 目录里有用户数据，绝不删除；保留标记，等待用户手动处理。
            Geode.Core.Log.Warn("发现未完成安装且含用户数据，已保留：" + id);
        }

        /// <summary>
        /// 兼容旧版本启动器留下的自继承版本（id == inheritsFrom）。
        /// 这种 JSON 会让 McVersion 无限递归，直接 StackOverflow，连异常弹窗都抓不到。
        /// </summary>
        private static void RepairCorruptChains(Settings settings)
        {
            foreach (string dir in Store.VersionDirectories(settings))
            {
                try
                {
                    string id = Path.GetFileName(dir);
                    string jsonPath = Path.Combine(dir, id + ".json");
                    if (!File.Exists(jsonPath)) continue;
                    var data = Json.Obj(Json.Parse(File.ReadAllText(jsonPath, Encoding.UTF8)));
                    if (data == null) continue;
                    string inherits = Json.Str(data.ContainsKey("inheritsFrom") ? data["inheritsFrom"] : null);
                    if (!string.Equals(inherits, id, StringComparison.OrdinalIgnoreCase)) continue;

                    if (TryRestoreOfficialJson(id, jsonPath))
                    {
                        LastNotice = "已修复损坏的基础版本：" + id;
                        Geode.Core.Log.Warn(LastNotice);
                        continue;
                    }

                    recoveryComplete = false; // Retry failed restoration on a later run.
                    // 不是官方版本，且没有任何用户数据：清掉，避免它继续污染列表。
                    if (OnlyInstallArtifacts(id, dir) && !ReferencedByOther(settings, id))
                    {
                        if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) == 0)
                            Directory.Delete(Geode.Core.ModpackInstaller.ExtendedArchiveIoPath(dir), true);
                        LibraryFolders.RemoveVersion(id);
                        LastNotice = "已清理损坏的自继承版本：" + id;
                        Geode.Core.Log.Warn(LastNotice);
                    }
                    else
                    {
                        Geode.Core.Log.Warn("版本继承链损坏，已保留用户数据：" + id);
                    }
                }
                catch (Exception ex)
                {
                    recoveryComplete = false;
                    Geode.Core.Log.Warn("检查版本继承链失败：" + Path.GetFileName(dir) + "；" + ex.Message);
                }
            }
        }

        private static bool TryRestoreOfficialJson(string id, string jsonPath)
        {
            string backup = jsonPath + ".corrupt";
            try
            {
                File.Move(jsonPath, backup);
                var official = McVersion.ResolveAsync(id).GetAwaiter().GetResult();
                if (official == null || official.Raw == null || Json.Str(official.Raw["id"]) != id)
                    throw new IOException("官方清单没有该版本");
                File.WriteAllText(jsonPath, Json.Stringify(official.Raw), new UTF8Encoding(false));
                try { File.Delete(backup); } catch { }
                return true;
            }
            catch
            {
                try
                {
                    if (File.Exists(backup) && !File.Exists(jsonPath))
                        File.Move(backup, jsonPath);
                }
                catch { }
                return false;
            }
        }

        private static bool ReferencedByOther(Settings settings, string id)
        {
            try
            {
                foreach (string dir in Store.VersionDirectories(settings))
                {
                    string other = Path.GetFileName(dir);
                    if (string.Equals(other, id, StringComparison.OrdinalIgnoreCase)) continue;
                    string json = Path.Combine(dir, other + ".json");
                    if (!File.Exists(json)) continue;
                    var data = Json.Obj(Json.Parse(File.ReadAllText(json, Encoding.UTF8)));
                    if (data != null
                        && string.Equals(Json.Str(data.ContainsKey("inheritsFrom") ? data["inheritsFrom"] : null),
                            id, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            catch { }
            return false;
        }

        private static bool IsLiveMarker(string marker)
        {
            try
            {
                string text = File.ReadAllText(marker, Encoding.UTF8).Trim();
                int separator = text.IndexOf(':');
                if (separator >= 0)
                {
                    Guid token;
                    if (!Guid.TryParseExact(text.Substring(separator + 1), "N", out token)) return false;
                    text = text.Substring(0, separator);
                }
                int pid;
                if (!int.TryParse(text, out pid) || pid <= 0) return false;
                using (Process process = Process.GetProcessById(pid)) return !process.HasExited;
            }
            catch
            {
                return false;
            }
        }

        private static void EnsureInstanceRecord(string id, string jsonPath)
        {
            if (Instances.Find(id) != null) return;
            try
            {
                var data = Json.Obj(Json.Parse(File.ReadAllText(jsonPath, Encoding.UTF8)));
                if (data == null) return;
                string type = Json.Str(data.ContainsKey("type") ? data["type"] : null);
                if (!string.Equals(type, "instance", StringComparison.OrdinalIgnoreCase)) return;
                string declaredParent = Json.Str(data.ContainsKey("inheritsFrom") ? data["inheritsFrom"] : null);
                if (string.Equals(declaredParent, id, StringComparison.OrdinalIgnoreCase)) return;

                string mc = Json.Str(Pel.VersionBranding.Read(data, Pel.VersionBranding.Minecraft));
                if (string.IsNullOrEmpty(mc))
                    mc = Json.Str(data.ContainsKey("inheritsFrom") ? data["inheritsFrom"] : null);
                if (string.IsNullOrEmpty(mc))
                    mc = id;

                string loader = Json.Str(Pel.VersionBranding.Read(data, Pel.VersionBranding.Loader), "vanilla");
                string loaderVer = Json.Str(Pel.VersionBranding.Read(data, Pel.VersionBranding.LoaderVersion));

                Instances.Add(new InstanceRecord
                {
                    Id = id,
                    Name = id,
                    Mc = mc,
                    Loader = string.IsNullOrEmpty(loader) ? "vanilla" : loader,
                    LoaderVersion = loaderVer ?? "",
                    CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                });
            }
            catch (Exception ex)
            {
                Geode.Core.Log.Warn("恢复实例记录失败：" + id + "；" + ex.Message);
            }
        }

        private static bool OnlyInstallArtifacts(string id, string dir)
        {
            try
            {
                foreach (string file in Directory.GetFiles(dir))
                {
                    string name = Path.GetFileName(file);
                    if (name == ".installing") continue;
                    if (name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                        || name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) continue;
                    return false;
                }

                var allowedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "mods", "saves", "config", "logs", "resourcepacks", "shaderpacks",
                    "natives", id + "-natives"
                };
                foreach (string child in Directory.GetDirectories(dir))
                {
                    string name = Path.GetFileName(child);
                    if (!allowedDirs.Contains(name)) return false;
                    if (IsUserDataDirectory(name)
                        && Directory.GetFiles(child, "*", SearchOption.AllDirectories).Length > 0)
                        return false;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsUserDataDirectory(string name)
        {
            return string.Equals(name, "mods", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "saves", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "config", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "resourcepacks", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "shaderpacks", StringComparison.OrdinalIgnoreCase);
        }
    }
}
