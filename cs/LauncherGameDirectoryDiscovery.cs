using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Pel
{
    /// <summary>只读发现游戏目录。常规检测仅查配置和常用位置；递归搜索只在用户主动请求时执行。</summary>
    internal static partial class LauncherGameDirectoryDiscovery
    {
        private const int MaxConfigBytes = 2 * 1024 * 1024;
        private const int MaxShortcuts = 240;
        private const int MaxDirectoryDepth = 5;
        private const string LegacyPelSource = "PEL 旧版";

        private sealed class Candidate
        {
            public string Path;
            public string Key;
            public bool Valid;
            public string Reason = "";
            public bool AlreadyAdded;
            public bool Configured;
            public readonly HashSet<string> Sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        private sealed class ScanResult
        {
            public readonly Dictionary<string, Candidate> Candidates = new Dictionary<string, Candidate>(StringComparer.OrdinalIgnoreCase);
            public readonly List<Dictionary<string, object>> Issues = new List<Dictionary<string, object>>();
        }

        private sealed class LauncherLocations
        {
            // The executable's parent is the PCL program directory. PCL's
            // Setup.ini lives beneath it in PCL\; neither is a game directory.
            public readonly HashSet<string> PclInstallDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public readonly HashSet<string> HmclDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public bool PclIdentified;
            public bool HmclIdentified;
        }

        private sealed class PclRegistrySettings
        {
            public bool KeyFound;
            public readonly List<string> LaunchFoldersValues = new List<string>();
        }

        private sealed class PclFolderEntry
        {
            public string Name;
            public string Path;
        }

        internal static object Discover(bool force, string searchRoot = null, bool deepAll = false, IProgress<object> progress = null)
        {
            var settings = Store.LoadSettings();
            if (!force && !settings.AutoDetectLauncherDirs)
                return new Dictionary<string, object>
                {
                    { "enabled", false }, { "scanned", false }, { "foundCount", 0 },
                    { "validCount", 0 }, { "importableCount", 0 }, { "configuredCount", 0 }, { "directories", new object[0] },
                    { "issues", new object[0] }, { "message", "自动检测已关闭" },
                };

            int initialCount = 0;
            var result = Scan(settings, launchers =>
            {
                if (!force || !deepAll || progress == null) return;
                initialCount = launchers.Candidates.Count;
                progress.Report(Snapshot(settings, launchers, "", false, true));
            });
            string searchId = "";
            if (force && deepAll)
            {
                // Publish launchers before touching the catalog or starting a drive walk.
                void Publish(string id)
                {
                    if (progress != null) progress.Report(Snapshot(settings, result, id, false, true));
                }
                if (result.Candidates.Count != initialCount) Publish("");
                searchId = SearchOtherMinecraftFolders(result, Publish);
                // Imports can complete while the search is running.
                settings = Store.LoadSettings();
            }
            else if (force && !string.IsNullOrWhiteSpace(searchRoot))
                searchId = SearchSelectedFolder(searchRoot, result);
            return Snapshot(settings, result, searchId, force && deepAll, false);
        }

        private static object Snapshot(Settings settings, ScanResult result, string searchId, bool count, bool searching)
        {
            MarkRegistered(settings, result);
            // Count once per merged root, and only for the explicit full search. Never
            // run the installation scanner (which can read JARs or populate caches) here.
            var countClock = count ? Stopwatch.StartNew() : null;
            var rows = result.Candidates.Values.Where(c => c.Valid)
                .OrderBy(c => c.Sources.Any(s => s.StartsWith("PCL2", StringComparison.OrdinalIgnoreCase) || s == "HMCL") ? 0 : 1)
                .ThenBy(c => c.Path, StringComparer.OrdinalIgnoreCase)
                .Select(c => (object)DirectoryRow(c, countClock)).ToArray();
            int validCount = result.Candidates.Values.Count(c => c.Valid);
            int importableCount = result.Candidates.Values.Count(c => c.Valid && !c.AlreadyAdded);
            int configuredCount = result.Candidates.Values.Count(c => c.Valid && c.Configured);
            string message = rows.Length == 0
                ? "未找到可用游戏目录。可手动添加游戏目录。"
                : "找到 " + validCount + " 个游戏目录，" + importableCount + " 个可导入。";
            return new Dictionary<string, object>
            {
                { "enabled", settings.AutoDetectLauncherDirs }, { "scanned", true }, { "searching", searching },
                { "foundCount", rows.Length }, { "validCount", validCount }, { "importableCount", importableCount },
                { "configuredCount", configuredCount },
                { "directories", rows }, { "issues", result.Issues.ToArray() }, { "message", message }, { "searchId", searchId },
            };
        }

        private static Dictionary<string, object> DirectoryRow(Candidate c, Stopwatch countClock)
        {
            var row = new Dictionary<string, object>
            {
                { "path", c.Path }, { "sources", c.Sources.OrderBy(x => string.Equals(x, "PCL2", StringComparison.OrdinalIgnoreCase) ? 0 : 1).ToArray() },
                { "valid", c.Valid }, { "reason", c.Reason }, { "alreadyAdded", c.AlreadyAdded },
                { "selectable", c.Valid && !c.AlreadyAdded }, { "configured", c.Configured },
            };
            if (countClock != null)
            {
                var counts = new GameInventory(countClock).Read(c.Path);
                row["versionCount"] = counts.Versions;
                row["saveCount"] = counts.Saves;
            }
            return row;
        }

        // Fixed-depth, read-only inventory. Keep "not present" distinct from "could not
        // read": Directory.Exists and File.Exists alone silently conflate the two.
        private sealed class GameInventory
        {
            private readonly Stopwatch clock;
            private int remainingBytes = 32 * 1024 * 1024;
            private int remainingDirectories = 16384;

            internal GameInventory(Stopwatch clock) { this.clock = clock; }

            private void CheckBudget()
            {
                if (clock.ElapsedMilliseconds >= 5000) throw new TimeoutException();
            }

            private static bool Incomplete(Exception ex) => ex is IOException || ex is UnauthorizedAccessException ||
                ex is System.Security.SecurityException || ex is TimeoutException || ex is ArgumentException || ex is NotSupportedException;

            private static bool HasEntry(string path, bool directory)
            {
                FileAttributes attributes;
                try { attributes = File.GetAttributes(path); }
                catch (FileNotFoundException) { return false; }
                catch (DirectoryNotFoundException) { return false; }
                if ((attributes & FileAttributes.ReparsePoint) != 0) return false;
                return ((attributes & FileAttributes.Directory) != 0) == directory;
            }

            private IEnumerable<DirectoryInfo> Children(string path)
            {
                CheckBudget();
                if (!HasEntry(path, true)) yield break;
                foreach (var child in new DirectoryInfo(path).EnumerateDirectories())
                {
                    CheckBudget();
                    if (--remainingDirectories < 0) throw new TimeoutException();
                    if ((child.Attributes & FileAttributes.ReparsePoint) == 0) yield return child;
                }
            }

            private IEnumerable<DirectoryInfo> VersionFolders(string root)
            {
                foreach (var dir in Children(Path.Combine(root, "versions")))
                {
                    if (!dir.Name.Equals(".pel-folders", StringComparison.OrdinalIgnoreCase)) yield return dir;
                    else foreach (var group in Children(dir.FullName))
                        foreach (var version in Children(group.FullName)) yield return version;
                }
            }

            private bool IsProfile(DirectoryInfo dir)
            {
                // Same preference as LocalVersionIdentity.FindManifestFile, but cap the
                // fallback enumeration and reject links before opening any candidate.
                string canonical = Path.Combine(dir.FullName, dir.Name + ".json");
                if (HasEntry(canonical, false)) return MatchesManifest(dir, new FileInfo(canonical), false);
                var files = dir.EnumerateFiles("*.json").Take(129).ToArray();
                if (files.Length > 128) throw new TimeoutException();
                return files.Where(f => (f.Attributes & FileAttributes.ReparsePoint) == 0)
                    .Any(f => MatchesManifest(dir, f, files.Length > 1));
            }

            private bool MatchesManifest(DirectoryInfo dir, FileInfo file, bool multiple)
            {
                CheckBudget();
                string text;
                using (var stream = File.Open(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    long size = stream.Length;
                    if (size > MaxConfigBytes || size > remainingBytes) throw new TimeoutException();
                    remainingBytes -= (int)size;
                    using (var reader = new StreamReader(stream, Encoding.UTF8)) text = reader.ReadToEnd();
                }
                Dictionary<string, object> data;
                try { data = Json.Obj(Json.Parse(text)); }
                catch (ArgumentException) { return false; }
                catch (InvalidOperationException) { return false; }
                catch (FormatException) { return false; }
                catch (OverflowException) { return false; }
                if (data == null || string.IsNullOrWhiteSpace(Json.Pick(data, "id") as string)) return false;
                bool inherits = !string.IsNullOrWhiteSpace(Json.Pick(data, "inheritsFrom") as string);
                bool entry = !string.IsNullOrWhiteSpace(Json.Pick(data, "mainClass") as string);
                if (multiple && !entry && !inherits && Json.Arr(Json.Pick(data, "patches")).Length == 0) return false;
                if (inherits && !string.Equals(Json.Pick(data, "type") as string, "instance", StringComparison.OrdinalIgnoreCase)
                    && VersionBranding.Has(data, VersionBranding.Loader) && !VersionBranding.Has(data, VersionBranding.Modpack)) return false;
                if (entry || inherits || Json.Obj(Json.Pick(data, "downloads", "client")) != null) return true;
                string jar = Path.Combine(dir.FullName, dir.Name + ".jar");
                if (HasEntry(jar, false) && new FileInfo(jar).Length > 0) return true;
                string sibling = Path.ChangeExtension(file.FullName, ".jar");
                if (!string.Equals(jar, sibling, StringComparison.OrdinalIgnoreCase) && HasEntry(sibling, false) && new FileInfo(sibling).Length > 0) return true;
                return !string.IsNullOrEmpty(LocalVersionIdentity.FromData(data).Loader);
            }

            internal (int? Versions, int? Saves) Read(string root)
            {
                DirectoryInfo[] versions;
                try
                {
                    CheckBudget();
                    // Configured game paths can themselves be under a directory junction.
                    var parents = new Stack<DirectoryInfo>();
                    for (var p = new DirectoryInfo(root); p != null; p = p.Parent) parents.Push(p);
                    foreach (var parent in parents) if (!IsOrdinaryDirectory(parent.FullName)) return (null, null);
                    versions = VersionFolders(root).Take(2049).ToArray();
                    if (versions.Length > 2048) return (null, null);
                }
                catch (Exception ex) when (Incomplete(ex)) { return (null, null); }

                int? versionCount = null, saveCount = null;
                try
                {
                    var worlds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    void CountSaves(string folder)
                    {
                        foreach (var world in Children(Path.Combine(folder, "saves")))
                            if (HasEntry(Path.Combine(world.FullName, "level.dat"), false)) worlds.Add(world.FullName);
                    }
                    CountSaves(root);
                    foreach (var version in versions)
                    {
                        CountSaves(version.FullName);
                        string isolated = Path.Combine(version.FullName, ".minecraft");
                        if (HasEntry(isolated, true)) CountSaves(isolated);
                    }
                    saveCount = worlds.Count;
                }
                catch (Exception ex) when (Incomplete(ex)) { }
                try
                {
                    var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var dir in versions)
                    {
                        CheckBudget();
                        if (ids.Contains(dir.Name) || InstallationVisibility.IsPending(dir.FullName) ||
                            HasEntry(Path.Combine(dir.FullName, ".installing"), false)) continue;
                        if (IsProfile(dir)) ids.Add(dir.Name);
                    }
                    versionCount = ids.Count;
                }
                catch (Exception ex) when (Incomplete(ex)) { }
                return (versionCount, saveCount);
            }
        }

        /// <summary>重新读取当前配置并校验用户提交的路径，防止伪造或已失效的候选路径被添加。</summary>
        internal static List<string> ValidateImportSelection(IEnumerable<string> requestedPaths, string searchId = "")
        {
            var settings = Store.LoadSettings();
            var result = Scan(settings);
            var requested = (requestedPaths ?? Enumerable.Empty<string>()).ToList();
            if (!string.IsNullOrEmpty(searchId)) RecheckSearchResults(searchId, requested, result);
            MarkRegistered(settings, result);
            return ValidateImportSelection(requested, result);
        }

        private static List<string> ValidateImportSelection(IEnumerable<string> requestedPaths, ScanResult result)
        {
            var requested = (requestedPaths ?? Enumerable.Empty<string>())
                .Where(p => !string.IsNullOrWhiteSpace(p)).Select(NormalizeForCompare)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (requested.Count == 0) throw new InvalidOperationException("请先勾选需要导入的目录");

            var allowed = result.Candidates.Values.Where(c => c.Valid && !c.AlreadyAdded)
                .ToDictionary(c => c.Key, c => c, StringComparer.OrdinalIgnoreCase);
            var selected = new List<string>();
            foreach (string key in requested)
            {
                Candidate candidate;
                if (!allowed.TryGetValue(key, out candidate))
                    throw new InvalidOperationException("所选目录已失效、已添加，或已不在检测结果中。请重新检测后再试。");
                if (!string.IsNullOrEmpty(GameDirectoryError(candidate.Path)))
                    throw new InvalidOperationException("目录已不再包含可识别的 Minecraft 文件，请重新检测。");
                selected.Add(candidate.Path);
            }
            return selected;
        }

        internal static void RunFixtureChecks(string fixtureRoot, List<string> report)
        {
            Directory.CreateDirectory(fixtureRoot);
            string gameA = Path.Combine(fixtureRoot, "game-a", ".minecraft");
            string gameB = Path.Combine(fixtureRoot, "game-b", ".minecraft");
            Directory.CreateDirectory(Path.Combine(gameA, "versions"));
            Directory.CreateDirectory(Path.Combine(gameB, "versions"));
            string pclConfig = Path.Combine(fixtureRoot, "pcl", "PCL", "Setup.ini");
            string hmclConfig = Path.Combine(fixtureRoot, "hmcl", ".hmcl", "hmcl.json");
            Directory.CreateDirectory(Path.GetDirectoryName(pclConfig));
            Directory.CreateDirectory(Path.GetDirectoryName(hmclConfig));
            File.WriteAllText(pclConfig, "LoginToken:fixture-only\r\nLaunchFolderSelect:..\\..\\game-a\\.minecraft\\\r\n", new UTF8Encoding(false));
            File.WriteAllText(hmclConfig,
                "{\"profiles\":{\"default\":{\"gameDir\":\"..\\\\..\\\\game-a\\\\.minecraft\\\\\"},\"second\":{\"gameDir\":\"" +
                gameB.Replace("\\", "\\\\") + "\"}},\"accounts\":[{\"accessToken\":\"fixture-only\"}]}", new UTF8Encoding(false));

            var merged = new ScanResult();
            string pclPath = ReadPclLaunchFolderValues(pclConfig).Single();
            List<string> hmclPaths = new HmclGameDirectoryJsonReader(hmclConfig).Read();
            if (hmclPaths.Count != 2 || hmclPaths.Any(path => path.IndexOf("fixture-only", StringComparison.OrdinalIgnoreCase) >= 0))
                throw new InvalidOperationException("HMCL JSON 读取了非 gameDir 字段或遗漏了配置路径");
            AddCandidate(merged, pclPath, Path.GetDirectoryName(pclConfig), "PCL2", true);
            foreach (string path in hmclPaths) AddCandidate(merged, path, Path.GetDirectoryName(hmclConfig), "HMCL", true);
            AddCandidate(merged, gameA.ToUpperInvariant() + Path.DirectorySeparatorChar, fixtureRoot, "HMCL", true);
            if (merged.Candidates.Count != 2)
                throw new InvalidOperationException("同一目录的相对路径、大小写或末尾分隔符未正确合并");
            Candidate shared = merged.Candidates[NormalizeForCompare(gameA)];
            if (!shared.Valid || !shared.Sources.Contains("PCL2") || !shared.Sources.Contains("HMCL"))
                throw new InvalidOperationException("PCL2 / HMCL 相同目录未合并来源或标记为有效");
            if (!shared.Configured) throw new InvalidOperationException("已保存的 PCL2 / HMCL 配置目录未标记为已配置");
            Candidate separate = merged.Candidates[NormalizeForCompare(gameB)];
            if (!separate.Valid || separate.Key.Equals(shared.Key, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("不同游戏目录被错误合并");
            shared.AlreadyAdded = new HashSet<string>(new[] { NormalizeForCompare(gameA) }, StringComparer.OrdinalIgnoreCase).Contains(shared.Key);
            if (!shared.AlreadyAdded || separate.AlreadyAdded)
                throw new InvalidOperationException("已添加状态未按规范化路径判断");
            List<string> selected = ValidateImportSelection(new[] { gameB }, merged);
            if (selected.Count != 1 || !string.Equals(NormalizeForCompare(selected[0]), separate.Key, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("用户选中的有效目录没有通过导入复核");
            bool duplicateRejected = false;
            try { ValidateImportSelection(new[] { gameA }, merged); }
            catch (InvalidOperationException) { duplicateRejected = true; }
            if (!duplicateRejected) throw new InvalidOperationException("已添加的目录仍可重复导入");
            string missing = Path.Combine(fixtureRoot, "missing", ".minecraft");
            AddCandidate(merged, missing, fixtureRoot, "PCL2", true);
            if (merged.Candidates[NormalizeForCompare(missing)].Valid)
                throw new InvalidOperationException("不存在的 Minecraft 目录没有被标记为无效");

            string corrupt = Path.Combine(fixtureRoot, "hmcl", ".hmcl", "corrupt.json");
            File.WriteAllText(corrupt, "{ not-json", new UTF8Encoding(false));
            bool rejected = false;
            try { new HmclGameDirectoryJsonReader(corrupt).Read(); }
            catch { rejected = true; }
            if (!rejected) throw new InvalidOperationException("损坏的 HMCL 配置没有被拒绝");
            var issues = new ScanResult();
            AddIssue(issues, "HMCL", "没有找到 hmcl.json 或 config.json 配置文件。", Path.Combine(fixtureRoot, "missing", "hmcl.json"));
            if (issues.Issues.Count != 1) throw new InvalidOperationException("缺失配置文件没有生成可展示的诊断");
            string portable = Path.Combine(fixtureRoot, "中文 PCL2");
            string portableGame = Path.Combine(portable, ".minecraft");
            Directory.CreateDirectory(portableGame);
            string portableSetup = Path.Combine(portable, "PCL", "Setup.ini");
            Directory.CreateDirectory(Path.GetDirectoryName(portableSetup));
            string detectedBase = PclBaseDirectory(portableSetup, new string[0]);
            foreach (string raw in new[] { "$.minecraft", ".minecraft", portableGame })
                if (!string.Equals(ResolvePclPath(raw, detectedBase), portableGame, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("PCL 路径被错误解析到 PCL 子目录：" + raw);
            var empty = new ScanResult(); AddCandidate(empty, portableGame, portable, "PCL2", true);
            if (!empty.Candidates.Values.Single().Valid || ValidateImportSelection(new[] { portableGame }, empty).Count != 1)
                throw new InvalidOperationException("有效的空 .minecraft 被拒绝");
            if (string.IsNullOrEmpty(GameDirectoryError(Path.Combine(portable, "missing")))) throw new InvalidOperationException("不存在目录被接受");
            if (PclBaseDirectory(Path.Combine(portableGame, "PCL", "Setup.ini"), new string[0]) != portable)
                throw new InvalidOperationException("嵌套配置的启动器根目录识别错误");
            // Reproduce G:/PCL/PCL/Setup.ini with both install and config folders in hints.
            string rootNamedPcl = Path.Combine(fixtureRoot, "G-drive", "PCL");
            string configSubfolder = Path.Combine(rootNamedPcl, "PCL");
            Directory.CreateDirectory(configSubfolder);
            Directory.CreateDirectory(Path.Combine(rootNamedPcl, ".minecraft"));
            string setupInPcl = Path.Combine(configSubfolder, "Setup.ini");
            var hints = new[] { rootNamedPcl, configSubfolder };
            if (PclBaseDirectory(setupInPcl, hints) != rootNamedPcl)
                throw new InvalidOperationException("PCL 配置子目录被误判为启动器根目录");
            File.WriteAllBytes(Path.Combine(rootNamedPcl, "Plain Craft Launcher 2.exe"), new byte[0]);
            string actual = PclBaseDirectory(setupInPcl, hints);
            if (actual != rootNamedPcl || ResolvePclPath("$.minecraft", actual) != Path.Combine(rootNamedPcl, ".minecraft"))
                throw new InvalidOperationException("真实启动器路径未优先于工作目录提示");
            string nestedLauncher = Path.Combine(rootNamedPcl, "separate", "PCL");
            Directory.CreateDirectory(nestedLauncher);
            File.WriteAllBytes(Path.Combine(nestedLauncher, "PCL2.exe"), new byte[0]);
            if (PclBaseDirectory(Path.Combine(nestedLauncher, "Setup.ini"), hints) != nestedLauncher)
                throw new InvalidOperationException("与 EXE 同级的 Setup.ini 被错误上移");

            // Windows 用户可以把桌面重定向到其他磁盘/目录；必须使用 Shell 返回的真实桌面，
            // 不能只拼接 %USERPROFILE%\\Desktop，否则便携版 PCL2 的桌面快捷方式会漏检。
            string redirectedDesktop = Path.Combine(fixtureRoot, "redirected desktop");
            string commonDesktop = Path.Combine(fixtureRoot, "common desktop");
            List<string> shortcutRoots = GetShortcutSearchRoots(fixtureRoot, redirectedDesktop,
                Path.Combine(fixtureRoot, "Roaming"), commonDesktop,
                Path.Combine(fixtureRoot, "CommonStartMenu"));
            if (!shortcutRoots.Contains(Path.GetFullPath(redirectedDesktop), StringComparer.OrdinalIgnoreCase)
                || !shortcutRoots.Contains(Path.GetFullPath(commonDesktop), StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException("重定向桌面或公共桌面未加入 PCL2 快捷方式定位范围");
            Directory.CreateDirectory(redirectedDesktop);
            string redirectedShortcut = Path.Combine(redirectedDesktop, "PCL2.lnk");
            File.WriteAllText(redirectedShortcut, "fixture shortcut");
            var foundShortcutFiles = new List<string>();
            foreach (string root in shortcutRoots) CollectShortcuts(root, 0, foundShortcutFiles);
            if (!foundShortcutFiles.Contains(redirectedShortcut, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException("重定向桌面中的 PCL2 快捷方式没有被检出");

            // The real PCL setting is HKCU\Software\PCL\LaunchFolders,
            // serialized as name>absolute-path|name>absolute-path.
            string pclHome = Path.Combine(fixtureRoot, "pcl-default");
            string pclDefaultGame = Path.Combine(pclHome, ".minecraft");
            string selectedGame = Path.Combine(pclHome, "PCL user selected", ".minecraft");
            string customOne = Path.Combine(fixtureRoot, "PCL custom one", ".minecraft");
            string customTwo = Path.Combine(fixtureRoot, "PCL custom two", ".minecraft");
            string appDataGame = Path.Combine(fixtureRoot, "AppData", ".minecraft");
            Directory.CreateDirectory(Path.Combine(pclHome, "PCL"));
            Directory.CreateDirectory(pclDefaultGame); // Empty .minecraft is a valid explicit directory candidate.
            Directory.CreateDirectory(selectedGame);
            Directory.CreateDirectory(Path.Combine(customOne, "versions"));
            Directory.CreateDirectory(customTwo);
            Directory.CreateDirectory(appDataGame);
            File.WriteAllBytes(Path.Combine(pclHome, "Plain Craft Launcher 2.exe"), new byte[0]);

            var defaultWithoutConfig = new ScanResult();
            ScanPclConfigurations(new[] { pclHome }, new string[0], new string[0], true, defaultWithoutConfig);
            if (defaultWithoutConfig.Candidates.Count != 0 || defaultWithoutConfig.Issues.Count == 0)
                throw new InvalidOperationException("缺少配置时误将程序附近或 AppData 目录当作游戏目录");

            string selectedSetup = Path.Combine(pclHome, "PCL", "Setup.ini");
            File.WriteAllText(selectedSetup, "LaunchFolderSelect:$\\PCL user selected\\.minecraft\\\r\n", new UTF8Encoding(false));
            var configuredDefault = new ScanResult();
            ScanPclConfigurations(new[] { pclHome }, new[] { selectedSetup }, new string[0], true, configuredDefault);
            Candidate selectedCandidate = configuredDefault.Candidates[NormalizeForCompare(selectedGame)];
            if (!selectedCandidate.Valid || !selectedCandidate.Configured)
                throw new InvalidOperationException("PCL Setup.ini 当前目录设置未正确解析或未标记为已配置");

            string encodedCustomDirs = "单人存档>" + customOne + "\\|整合包>" + customTwo + "\\";
            var configuredMultiple = new ScanResult();
            ScanPclConfigurations(new[] { pclHome }, new string[0], new[] { encodedCustomDirs }, true, configuredMultiple);
            Candidate firstCustom = configuredMultiple.Candidates[NormalizeForCompare(customOne)];
            Candidate secondCustom = configuredMultiple.Candidates[NormalizeForCompare(customTwo)];
            if (configuredMultiple.Candidates.Count < 2 || !firstCustom.Valid || !firstCustom.Configured
                || !secondCustom.Valid || !secondCustom.Configured)
                throw new InvalidOperationException("PCL LaunchFolders 多目录配置未完整导入");
            if (!string.Equals(Store.NormalizeMcDir(customTwo), customTwo, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("空的自定义游戏目录会被 PEL 错误改写为子目录");
            string configOnlyGame = Path.Combine(fixtureRoot, "config-only-game");
            Directory.CreateDirectory(Path.Combine(configOnlyGame, "PCL"));
            File.WriteAllText(Path.Combine(configOnlyGame, "PCL", "Setup.ini"), "", Encoding.UTF8);
            if (!string.IsNullOrEmpty(GameDirectoryError(configOnlyGame))
                || !string.Equals(Store.NormalizeMcDir(configOnlyGame), configOnlyGame, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("尚未安装版本但有 PCL 配置的游戏目录被拒绝");
            if (!configuredMultiple.Issues.Any(i => Convert.ToString(i["message"]).Contains("Setup.ini")))
                throw new InvalidOperationException("LaunchFolders 可用时仍错误地要求 Setup.ini");

            string fakeMinecraft = Path.Combine(fixtureRoot, "not-a-game", ".minecraft");
            Directory.CreateDirectory(fakeMinecraft);
            File.WriteAllText(Path.Combine(fakeMinecraft, "notes.txt"), "not Minecraft");
            string shortcut = Path.Combine(fixtureRoot, "PCL2.lnk");
            File.WriteAllText(shortcut, "not a directory");
            foreach (string bad in new[] { fakeMinecraft, shortcut, Path.Combine(pclHome, "Plain Craft Launcher 2.exe"), pclHome })
                if (string.IsNullOrEmpty(GameDirectoryError(bad)))
                    throw new InvalidOperationException("无关目录、快捷方式或 PCL 程序被误识别：" + bad);
            int malformedRecords;
            if (ParsePclLaunchFolders("相对>Desktop\\PCL2.lnk\\|有效>" + customOne + "\\", "", out malformedRecords).Count != 1 || malformedRecords != 1)
                throw new InvalidOperationException("注册表 LaunchFolders 相对路径未被排除");
            if (string.IsNullOrEmpty(GameDirectoryError(Path.Combine(fixtureRoot, "not-a-game", ".minecraft"))))
                throw new InvalidOperationException("仅凭 .minecraft 名称识别了无效目录");

            report.Add("PASS PCL2 Setup.ini LaunchFolderSelect：按程序目录解析 $ 路径并标记为配置目录");
            report.Add("PASS PCL2 HKCU\\Software\\PCL\\LaunchFolders：支持名称>路径|名称>路径多目录记录");
            report.Add("PASS 配置缺失时不将空的同级 .minecraft 当作游戏目录");
            report.Add("PASS PCL/PCL 重名目录、错误快捷方式工作目录、真实 EXE 优先与同级配置");
            report.Add("PASS PCL2 快捷方式定位：使用 Windows 重定向桌面/公共桌面及开始菜单目录");
            report.Add("PASS 排除快捷方式、EXE、PCL 程序目录与只有 .minecraft 名称的无关目录");
            report.Add("PASS PCL $ 占位符、相对路径、中文路径、嵌套 PCL 配置、空 .minecraft 检测与导入复核");
            report.Add("PASS PCL2 / HMCL 同路径合并、不同路径区分、规范化、已添加及导入勾选复核");
            report.Add("PASS 缺失目录、损坏配置和缺失配置诊断；HMCL 仅提取 gameDir 字段");

            RunSearchFixtureChecks(fixtureRoot);
            report.Add("PASS PCL2 无尾斜杠、无配置同级目录、程序与游戏共存、深度搜索范围与失效复核");
            report.Add("PASS 手动查找的版本与存档计数、隔离目录、已改名清单、空目录与不完整计数");
            RunLegacyPelFixtureChecks(fixtureRoot);
            report.Add("PASS 只读找回 PEL 旧版运行时实例，排除未完成安装与无关目录");
        }

        private static void RunSearchFixtureChecks(string fixtureRoot)
        {
            RunInventoryFixtureChecks(Path.Combine(fixtureRoot, "inventory", ".minecraft"));
            string otherRoot = Path.Combine(fixtureRoot, "other-search");
            string otherGame = Path.Combine(otherRoot, "custom launcher", ".minecraft");
            Directory.CreateDirectory(Path.Combine(otherGame, "versions"));
            Directory.CreateDirectory(Path.Combine(otherRoot, "empty", ".minecraft"));
            var other = new ScanResult();
            string otherSearch = SearchMinecraftFolders(new[] { otherRoot }, other);
            if (other.Candidates.Count != 1 || !other.Candidates[otherGame].Sources.Contains("其他游戏目录"))
                throw new InvalidOperationException("其他 .minecraft 游戏目录识别或来源标记错误");
            var otherVerified = new ScanResult();
            RecheckSearchResults(otherSearch, new[] { otherGame }, otherVerified);
            if (ValidateImportSelection(new[] { otherGame }, otherVerified).Count != 1)
                throw new InvalidOperationException("其他游戏目录导入复核失败");

            string secondRoot = Path.Combine(fixtureRoot, "second-search");
            string loosePack = Path.Combine(secondRoot, "mods", "独立整合包", ".minecraft");
            string wrappedPack = Path.Combine(otherRoot, "empty", ".minecraft", "备份", ".minecraft");
            Directory.CreateDirectory(Path.Combine(loosePack, "versions"));
            Directory.CreateDirectory(Path.Combine(wrappedPack, "assets"));
            Directory.CreateDirectory(Path.Combine(wrappedPack, "libraries"));
            Directory.CreateDirectory(Path.Combine(secondRoot, ".minecraft", "saves"));
            Directory.CreateDirectory(Path.Combine(secondRoot, "node_modules", ".minecraft", "versions"));
            var mixed = new ScanResult();
            string mixedId = SearchMinecraftFolders(new[] { otherRoot, secondRoot, secondRoot }, mixed);
            if (mixed.Candidates.Count != 3 || !mixed.Candidates.ContainsKey(loosePack) ||
                !mixed.Candidates.ContainsKey(wrappedPack) || !mixed.Candidates.ContainsKey(otherGame))
                throw new InvalidOperationException("多根目录、同名资源文件夹、空壳嵌套或仅含存档的目录识别失败");
            var mixedVerified = new ScanResult();
            RecheckSearchResults(mixedId, new[] { loosePack, wrappedPack }, mixedVerified);
            if (mixedVerified.Candidates.Count != 2)
                throw new InvalidOperationException("多根搜索导入复核遗漏有效目录");

            // The cache and the OS catalog are hints only. Verify a partial result
            // during the walk, deduplication, exclusions and stale-entry recovery.
            string cacheFile = Path.Combine(fixtureRoot, "test-game-roots.txt");
            string excluded = Path.Combine(secondRoot, "node_modules", ".minecraft");
            string isolated = Path.Combine(loosePack, "versions", "isolated", ".minecraft");
            Directory.CreateDirectory(Path.Combine(isolated, "versions"));
            string stale = Path.Combine(secondRoot, "gone", ".minecraft");
            SaveGameIndex(cacheFile, new[] { loosePack, stale, excluded, otherGame, isolated, "bad path" });
            var indexed = new ScanResult();
            var catalog = System.Threading.Tasks.Task.FromResult(new[] { loosePack, isolated, excluded, otherGame });
            bool partialVerified = false;
            SearchMinecraftFolders(new[] { secondRoot }, indexed, true, id =>
            {
                var early = new ScanResult();
                RecheckSearchResults(id, new[] { loosePack, isolated, excluded, otherGame }, early);
                partialVerified = early.Candidates.Count == 1 && early.Candidates.ContainsKey(loosePack);
            }, catalog, cacheFile);
            if (!partialVerified || indexed.Candidates.Count != 1 || !ReadGameIndex(cacheFile).SequenceEqual(new[] { loosePack }))
                throw new InvalidOperationException("索引未及时返回或接受了失效、嵌套、排除或跨范围目录");
            File.Delete(cacheFile);
            var cold = new ScanResult();
            SearchMinecraftFolders(new[] { secondRoot }, cold, true, null, System.Threading.Tasks.Task.FromResult(Array.Empty<string>()), cacheFile);
            if (!cold.Candidates.ContainsKey(loosePack) || !ReadGameIndex(cacheFile).Contains(loosePack))
                throw new InvalidOperationException("无可用索引时未回退到磁盘搜索");

            string portable = Path.Combine(fixtureRoot, "portable-app");
            string game = Path.Combine(portable, ".minecraft");
            Directory.CreateDirectory(Path.Combine(game, "versions"));
            File.WriteAllBytes(Path.Combine(portable, "PCL2.exe"), new byte[0]);
            var nearby = new ScanResult();
            ScanPclConfigurations(new[] { portable }, new string[0], new string[0], true, nearby);
            if (nearby.Candidates.Count != 1 || !nearby.Candidates[game].Valid || nearby.Candidates[game].Configured)
                throw new InvalidOperationException("未识别便携版同级游戏目录");

            File.WriteAllBytes(Path.Combine(game, "PCL2.exe"), new byte[0]);
            var registry = new ScanResult();
            ScanPclConfigurations(new string[0], new string[0], new[] { "无尾斜杠>" + game }, true, registry);
            if (!registry.Candidates[game].Valid || !registry.Candidates[game].Configured)
                throw new InvalidOperationException("注册表中的游戏目录因无尾斜杠或内含启动器被误判");

            string scope = Path.Combine(fixtureRoot, "manual");
            string nested = Path.Combine(scope, "便携版", "整合包", ".minecraft");
            string version = Path.Combine(nested, "versions", "test");
            Directory.CreateDirectory(version);
            File.WriteAllText(Path.Combine(version, "test.json"), "{\"id\":\"test\"}");
            Directory.CreateDirectory(Path.Combine(scope, "empty", ".minecraft"));
            Directory.CreateDirectory(Path.Combine(scope, "unrelated", "versions"));
            Directory.CreateDirectory(Path.Combine(nested, "mods", ".minecraft", "versions"));
            var deep = new ScanResult();
            string searchId = SearchSelectedFolder(scope, deep);
            if (deep.Candidates.Count != 1 || !deep.Candidates[nested].Valid)
                throw new InvalidOperationException("深度搜索遗漏自定义根目录或包含非游戏目录");
            var verified = new ScanResult();
            RecheckSearchResults(searchId, new[] { game, nested }, verified);
            if (verified.Candidates.Count != 1 || !ValidateImportSelection(new[] { nested }, verified).SequenceEqual(new[] { nested }))
                throw new InvalidOperationException("深度搜索复核接受了范围外的路径或拒绝有效目录");
            Directory.Move(Path.Combine(nested, "versions"), Path.Combine(nested, "versions-removed"));
            try { RecheckSearchResults(searchId, new[] { nested }, new ScanResult()); }
            catch (InvalidOperationException) { return; }
            throw new InvalidOperationException("深度搜索后已失效的目录未被拦截");
        }

        private static void RunInventoryFixtureChecks(string root)
        {
            string versions = Path.Combine(root, "versions");
            Directory.CreateDirectory(versions);
            var candidate = new Candidate { Path = root, Valid = true };
            var empty = DirectoryRow(candidate, Stopwatch.StartNew());
            if (DirectoryRow(candidate, null).ContainsKey("versionCount") ||
                !Equals(empty["versionCount"], 0) || !Equals(empty["saveCount"], 0))
                throw new InvalidOperationException("普通检测不应读取清单，空游戏目录的计数应为零");

            void Write(string directory, string file, string contents)
            {
                Directory.CreateDirectory(directory);
                File.WriteAllText(Path.Combine(directory, file), contents);
            }
            string vanilla = Path.Combine(versions, "1.20.1");
            string grouped = Path.Combine(versions, ".pel-folders", "group", "整合包");
            string profile = "{\"id\":\"1.20.1\",\"mainClass\":\"net.minecraft.client.main.Main\"}";
            Write(vanilla, "1.20.1.json", profile);
            Write(Path.Combine(versions, ".pel-folders", "group", "1.20.1"), "1.20.1.json", profile);
            Write(grouped, "old-name.json", "{\"id\":\"old-name\",\"inheritsFrom\":\"1.20.1\"}");
            Write(Path.Combine(versions, "cache"), "cache.json", "{\"id\":\"cache\"}");
            Write(Path.Combine(versions, "broken"), "broken.json", "{invalid");
            Write(Path.Combine(versions, "pending"), "pending.json", profile);
            Write(Path.Combine(versions, "pending"), ".installing", "1");
            Write(Path.Combine(root, "saves", "World"), "level.dat", "fixture");
            Write(Path.Combine(vanilla, "saves", "World"), "level.dat", "fixture");
            Write(Path.Combine(grouped, ".minecraft", "saves", "世界"), "level.dat", "fixture");
            Write(Path.Combine(root, "saves", "backup"), "level.dat_old", "fixture");
            var counts = DirectoryRow(candidate, Stopwatch.StartNew());
            if (!Equals(counts["versionCount"], 2) || !Equals(counts["saveCount"], 3))
                throw new InvalidOperationException("版本清单、隔离存档或重复路径计数错误");

            string large = Path.Combine(versions, "oversize");
            Directory.CreateDirectory(large);
            using (var file = File.Create(Path.Combine(large, "oversize.json"))) file.SetLength(MaxConfigBytes + 1L);
            var incomplete = DirectoryRow(candidate, Stopwatch.StartNew());
            if (incomplete["versionCount"] != null || !Equals(incomplete["saveCount"], 3))
                throw new InvalidOperationException("无法完整读取清单时应保留独立的存档统计");
        }

        private static void RunLegacyPelFixtureChecks(string fixtureRoot)
        {
            string legacyRuntime = Path.Combine(fixtureRoot, "legacy-runtime");
            string oldGame = Path.Combine(legacyRuntime, new string('a', 24), ".minecraft");
            string incomplete = Path.Combine(legacyRuntime, new string('b', 24), ".minecraft");
            foreach (string root in new[] { oldGame, incomplete, Path.Combine(legacyRuntime, "unrelated", ".minecraft") })
            {
                string version = Path.Combine(root, "versions", "fixture");
                Directory.CreateDirectory(version);
                File.WriteAllText(Path.Combine(version, "fixture.json"), "{\"id\":\"fixture\"}");
                File.WriteAllBytes(Path.Combine(version, "fixture.jar"), new byte[] { 1, 2, 3 });
                if (root == incomplete) File.WriteAllText(Path.Combine(version, ".installing"), "");
            }
            var recovered = new ScanResult();
            ScanLegacyPelRuntime(legacyRuntime, recovered);
            if (recovered.Candidates.Count != 1
                || !ValidateImportSelection(new[] { oldGame }, recovered).SequenceEqual(new[] { oldGame })
                || !recovered.Candidates.Values.Single().Sources.Contains(LegacyPelSource))
                throw new InvalidOperationException("PEL 旧版目录检测未区分已安装实例、未完成安装和无关目录");
        }

        private static ScanResult Scan(Settings settings, Action<ScanResult> launchersReady = null)
        {
            var result = new ScanResult();
            var locations = FindLauncherLocations();
            var common = CollectCommonLocations(locations);
            ScanPcl(locations, result);
            ScanHmcl(locations, result);
            launchersReady?.Invoke(result);
            string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (!string.IsNullOrWhiteSpace(roaming))
                ProbeGameRoot(result, Path.Combine(roaming, ".minecraft"), "系统默认");
            foreach (string path in common) ProbeGameRoot(result, path, "常用位置");
            foreach (string root in LegacyPelRuntimeRoots().Distinct(StringComparer.OrdinalIgnoreCase))
                ScanLegacyPelRuntime(root, result);
            return result;
        }

        private static void MarkRegistered(Settings settings, ScanResult result)
        {
            var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in Store.RegisteredGameDirs(settings))
                try { added.Add(NormalizeForCompare(raw)); } catch { }
            foreach (var candidate in result.Candidates.Values)
                candidate.AlreadyAdded = added.Contains(candidate.Key);
        }

        internal static IEnumerable<string> LegacyPelRuntimeRoots()
        {
            // Old builds could use the extracted executable directory as
            // their distribution root. Only check known runtime locations.
            yield return Path.Combine(Distribution.LauncherDataDirectory(Distribution.Root), "runtime");
            yield return Path.Combine(Distribution.Root, "Launcher", "runtime");
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(local)) yield break;
            yield return Path.Combine(local, "PEL", "runtime");
            yield return Path.Combine(local, "MCL", "runtime");
        }

        private static bool IsOrdinaryDirectory(string path)
        {
            var attributes = File.GetAttributes(path);
            return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;
        }

        private static void ScanLegacyPelRuntime(string runtimeRoot, ScanResult result)
        {
            try
            {
                if (!IsOrdinaryDirectory(runtimeRoot)) return;
                foreach (string payload in Directory.EnumerateDirectories(runtimeRoot))
                {
                    if (!Regex.IsMatch(Path.GetFileName(payload), @"\A[0-9a-fA-F]{24}\z")) continue;
                    try
                    {
                        if (!IsOrdinaryDirectory(payload)) continue;
                        string game = Path.Combine(payload, ".minecraft");
                        if (HasLegacyPelInstance(game))
                            AddCandidate(result, game, payload, LegacyPelSource, false);
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static bool HasLegacyPelInstance(string game)
        {
            string versions = Path.Combine(game, "versions");
            return IsOrdinaryDirectory(game) && IsOrdinaryDirectory(versions)
                && Directory.EnumerateDirectories(versions).Any(IsLegacyPelInstance);
        }

        private static bool IsLegacyPelInstance(string version)
        {
            try
            {
                if (!IsOrdinaryDirectory(version) || File.Exists(Path.Combine(version, ".installing"))) return false;
                string id = Path.GetFileName(version);
                var config = new FileInfo(Path.Combine(version, id + ".json"));
                var client = new FileInfo(Path.Combine(version, id + ".jar"));
                if (!config.Exists || !client.Exists || config.Length == 0 || config.Length > MaxConfigBytes || client.Length == 0
                    || ((config.Attributes | client.Attributes) & FileAttributes.ReparsePoint) != 0) return false;
                var metadata = Geode.Core.Json.AsObject(Geode.Core.Json.Parse(File.ReadAllText(config.FullName)));
                return metadata != null && metadata.TryGetValue("id", out var value)
                    && string.Equals(value as string, id, StringComparison.OrdinalIgnoreCase);
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (Geode.Core.JsonException) { return false; }
        }

        private static LauncherLocations FindLauncherLocations()
        {
            var found = new LauncherLocations();
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var shortcutFiles = new List<string>();
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var commonDesktop = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
            foreach (var folder in new[] { desktop, commonDesktop })
                if (HasPclExecutable(folder)) AddPath(found.PclInstallDirs, folder);
            foreach (string folder in GetShortcutSearchRoots(profile,
                desktop, appData, commonDesktop,
                Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu)))
                CollectShortcuts(folder, 0, shortcutFiles);

            // A desktop shortcut may be named after a modpack instead of its launcher.
            foreach (string folder in new[] { desktop, commonDesktop })
            {
                if (string.IsNullOrWhiteSpace(folder)) continue;
                try
                {
                    foreach (var file in Directory.EnumerateFiles(folder, "*.lnk"))
                    {
                        if (shortcutFiles.Count >= MaxShortcuts) break;
                        if (!shortcutFiles.Contains(file, StringComparer.OrdinalIgnoreCase)) shortcutFiles.Add(file);
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }

            foreach (Process process in SafeProcesses())
            {
                try
                {
                    string name = process.ProcessName ?? "";
                    bool pcl = IsPclName(name) || IsPclName(process.MainWindowTitle);
                    bool hmcl = IsHmclName(name);
                    if (!pcl && !hmcl) continue;
                    string executable = process.MainModule == null ? "" : process.MainModule.FileName;
                    if (pcl) AddPclLauncherExecutable(found.PclInstallDirs, executable);
                    else AddLauncherDirectory(found.HmclDirs, executable);
                    if (pcl) found.PclIdentified = true;
                    if (hmcl) found.HmclIdentified = true;
                }
                catch { }
                finally { try { process.Dispose(); } catch { } }
            }

            // Reuse the apartment-local shell for this scan only; every shortcut still
            // gets its own link object and can fail independently.
            object shell = null;
            try
            {
                Type shellType = shortcutFiles.Count == 0 ? null : Type.GetTypeFromProgID("WScript.Shell");
                if (shellType != null)
                {
                    shell = Activator.CreateInstance(shellType);
                    ScanShortcutTargets(found, shortcutFiles, shellType, shell);
                }
            }
            catch { }
            finally
            {
                try { if (shell != null && Marshal.IsComObject(shell)) Marshal.ReleaseComObject(shell); } catch { }
            }

            bool pclRegistryEntry = ReadPclUninstallLocations(found.PclInstallDirs);
            found.PclIdentified |= found.PclInstallDirs.Count > 0 || pclRegistryEntry;
            found.HmclIdentified |= found.HmclDirs.Count > 0;

            // The documented HMCL user home and local/portable homes; these are bounded locations, not a profile-wide search.
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            foreach (string path in new[]
            {
                Path.Combine(appData, ".hmcl"), Path.Combine(local, ".hmcl"), Path.Combine(profile, ".hmcl"),
                Path.Combine(appData, "HMCL"), Path.Combine(local, "HMCL"), Path.Combine(profile, "HMCL"),
                Path.Combine(Store.BaseDir ?? "", ".hmcl"),
            }) AddPath(found.HmclDirs, path);
            return found;
        }

        private static void ScanShortcutTargets(LauncherLocations found, List<string> shortcutFiles, Type shellType, object shell)
        {
            foreach (string shortcut in shortcutFiles)
            {
                object link = null;
                try
                {
                    link = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { shortcut });
                    if (link == null) continue;
                    Type type = link.GetType();
                    string target = ReadComString(type, link, "TargetPath");
                    string identity = Path.GetFileNameWithoutExtension(shortcut) + " " + target;
                    bool pcl = IsPclName(identity) || IsRenamedPcl(target);
                    bool hmcl = IsHmclName(identity);
                    if (!pcl && !hmcl) continue;
                    if (pcl) found.PclIdentified = true;
                    if (hmcl) found.HmclIdentified = true;
                    if (pcl)
                    {
                        // A shortcut's "Start in" directory is arbitrary and may be the
                        // user's Minecraft folder. Only trust the executable target for
                        // PCL's install location. The working directory is intentionally
                        // never interpreted as a Minecraft directory.
                        AddPclLauncherExecutable(found.PclInstallDirs, target);
                    }
                    if (hmcl)
                    {
                        AddLauncherDirectory(found.HmclDirs, ReadComString(type, link, "WorkingDirectory"));
                        AddLauncherDirectory(found.HmclDirs, target);
                    }
                }
                catch { }
                finally
                {
                    try { if (link != null && Marshal.IsComObject(link)) Marshal.ReleaseComObject(link); } catch { }
                }
            }
        }

        private static List<string> GetShortcutSearchRoots(string profile, string desktopDirectory,
            string appData, string commonDesktopDirectory, string commonStartMenu)
        {
            // DesktopDirectory resolves Known Folder redirection (OneDrive, another drive, etc.).
            // Keep the conventional path as a compatibility fallback for older/custom profiles.
            return new[]
            {
                desktopDirectory,
                commonDesktopDirectory,
                Path.Combine(profile ?? "", "Desktop"),
                Path.Combine(appData ?? "", "Microsoft", "Windows", "Start Menu", "Programs"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs"),
                Path.Combine(commonStartMenu ?? "", "Programs"),
                Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
            }
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => { try { return Path.GetFullPath(path); } catch { return ""; } })
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        }

        private static IEnumerable<Process> SafeProcesses()
        {
            try { return Process.GetProcesses(); }
            catch { return new Process[0]; }
        }

        private static bool IsPclName(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            bool plainCraftLauncher = value.IndexOf("Plain Craft Launcher", StringComparison.OrdinalIgnoreCase) >= 0
                && !Regex.IsMatch(value, @"(?i)Plain Craft Launcher\s*1(?:\D|$)");
            return plainCraftLauncher || Regex.IsMatch(value, @"(?i)(^|[^a-z0-9])pcl2?($|[^a-z0-9])");
        }

        private static bool IsHmclName(string value)
        {
            return !string.IsNullOrWhiteSpace(value) &&
                (value.IndexOf("HMCL", StringComparison.OrdinalIgnoreCase) >= 0
                    || value.IndexOf("Hello Minecraft Launcher", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static void AddLauncherDirectory(HashSet<string> set, string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            string value = path.Trim().Trim('"');
            try { if (File.Exists(value)) value = Path.GetDirectoryName(value); } catch { }
            AddPath(set, value);
        }

        private static void AddPclLauncherExecutable(HashSet<string> set, string executable)
        {
            try
            {
                string file = Path.GetFullPath((executable ?? "").Trim().Trim('"'));
                if (File.Exists(file) && (IsPclName(Path.GetFileNameWithoutExtension(file)) || IsRenamedPcl(file)))
                    AddPath(set, Path.GetDirectoryName(file));
            }
            catch { }
        }

        private static bool IsPclLauncherDirectory(string directory)
        {
            if (string.IsNullOrWhiteSpace(directory)) return false;
            try
            {
                string full = Path.GetFullPath(directory.Trim().Trim('"'));
                return HasPclExecutable(full);
            }
            catch { return false; }
        }

        private static void AddPath(HashSet<string> set, string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try { set.Add(Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.Trim().Trim('"')))); } catch { }
        }

        private static bool ReadPclUninstallLocations(HashSet<string> dirs)
        {
            bool found = false;
            foreach (RegistryHive hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
            foreach (RegistryView view in new[] { RegistryView.Default, RegistryView.Registry32, RegistryView.Registry64 }.Distinct())
            {
                try
                {
                    using (RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, view))
                    using (RegistryKey uninstall = baseKey.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall", false))
                    {
                        if (uninstall == null) continue;
                        foreach (string keyName in uninstall.GetSubKeyNames())
                        {
                            using (RegistryKey product = uninstall.OpenSubKey(keyName, false))
                            {
                                if (product == null) continue;
                                string displayName = Convert.ToString(product.GetValue("DisplayName", ""));
                                if (!IsPclName(displayName)) continue;
                                found = true;
                                // Read only installation-location metadata; never enumerate or read account/authentication values.
                                string install = Convert.ToString(product.GetValue("InstallLocation", ""));
                                if (IsPclLauncherDirectory(install)) AddPath(dirs, install);
                                AddPclLauncherExecutable(dirs, ExtractExecutablePath(Convert.ToString(product.GetValue("DisplayIcon", ""))));
                            }
                        }
                    }
                }
                catch { }
            }
            return found;
        }

        private static string ExtractExecutablePath(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "";
            value = value.Trim();
            if (value.StartsWith("\""))
            {
                int end = value.IndexOf('"', 1);
                return end > 1 ? value.Substring(1, end - 1) : "";
            }
            int exe = value.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            return exe >= 0 ? value.Substring(0, exe + 4) : value;
        }

        private static void ScanPcl(LauncherLocations locations, ScanResult result)
        {
            var registry = ReadPclRegistrySettings();
            locations.PclIdentified |= registry.KeyFound;
            if (!registry.KeyFound)
                AddIssue(result, "PCL2", @"未找到 HKCU\Software\PCL 注册表子项；LaunchFolders 不可用。", @"HKCU\Software\PCL");
            else if (registry.LaunchFoldersValues.Count == 0)
                AddIssue(result, "PCL2", "LaunchFolders 未保存游戏目录，继续检查已定位的 PCL2 程序配置。", @"HKCU\Software\PCL\LaunchFolders");
            var setupFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var setupPaths = new List<string>();
            foreach (string launcherDir in locations.PclInstallDirs)
            {
                // Only read the configuration beside a verified PCL2 executable.
                string setup = Path.Combine(launcherDir, "PCL", "Setup.ini");
                setupPaths.Add(setup);
                AddPath(setupFiles, setup);
            }
            setupFiles.RemoveWhere(path => !File.Exists(path));

            ScanPclConfigurations(locations.PclInstallDirs, setupFiles, registry.LaunchFoldersValues,
                locations.PclIdentified || setupFiles.Count > 0, result);

            if (!result.Candidates.Values.Any(c => c.Valid && c.Sources.Any(
                source => source.StartsWith("PCL2", StringComparison.OrdinalIgnoreCase))))
            {
                string registryState = !registry.KeyFound
                    ? @"HKCU\Software\PCL 未找到 LaunchFolders 注册表项"
                    : registry.LaunchFoldersValues.Count == 0
                        ? @"HKCU\Software\PCL\LaunchFolders 存在但为空"
                        : @"HKCU\Software\PCL\LaunchFolders 已读取 " + registry.LaunchFoldersValues.Count + " 个值";
                string setupState = locations.PclInstallDirs.Count == 0
                    ? "没有可靠定位到 PCL2 程序文件，因此无法读取其 PCL\\Setup.ini"
                    : setupFiles.Count == 0
                        ? "未找到程序目录对应的 PCL\\Setup.ini" + (setupPaths.Count == 0 ? "" : "（检查：" + string.Join("；", setupPaths) + "）")
                        : "已读取 " + setupFiles.Count + " 个 PCL\\Setup.ini";
                var generic = result.Issues.LastOrDefault(issue => string.Equals(Convert.ToString(issue["source"]), "PCL2", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(Convert.ToString(issue["message"]), "PCL2 配置未提供有效的游戏目录。", StringComparison.Ordinal));
                string diagnostic = "未能从 PCL2 配置中验证出游戏目录。" + registryState + "；" + setupState
                    + "。桌面快捷方式定位已使用 Windows 当前桌面位置；快捷方式本身不会作为游戏目录导入。";
                if (generic != null) generic["message"] = diagnostic;
                else AddIssue(result, "PCL2", diagnostic, "");
            }
        }

        private static PclRegistrySettings ReadPclRegistrySettings()
        {
            var result = new PclRegistrySettings();
            // PCL stores LaunchFolders as a registry-backed setting under
            // HKCU\Software\PCL. Only open/read the one path setting.
            foreach (RegistryView view in new[] { RegistryView.Default, RegistryView.Registry32, RegistryView.Registry64 }.Distinct())
            {
                try
                {
                    using (RegistryKey baseKey = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view))
                    using (RegistryKey pcl = baseKey.OpenSubKey(@"Software\PCL", false))
                    {
                        if (pcl == null) continue;
                        result.KeyFound = true;
                        string value = pcl.GetValue("LaunchFolders", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                        if (!string.IsNullOrWhiteSpace(value) && !result.LaunchFoldersValues.Contains(value))
                            result.LaunchFoldersValues.Add(value);
                    }
                }
                catch { }
            }
            return result;
        }

        private static void ScanPclConfigurations(IEnumerable<string> installDirs, IEnumerable<string> setupFiles,
            IEnumerable<string> launchFoldersValues, bool pclIdentified, ScanResult result)
        {
            var installs = (installDirs ?? Enumerable.Empty<string>()).Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var setups = (setupFiles ?? Enumerable.Empty<string>()).Where(File.Exists)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (!pclIdentified && installs.Count == 0 && setups.Count == 0
                && !(launchFoldersValues ?? Enumerable.Empty<string>()).Any())
            { AddIssue(result, "PCL2", @"未找到 HKCU\Software\PCL\LaunchFolders，也未可靠定位 PCL2 程序目录。", ""); return; }

            foreach (string raw in launchFoldersValues ?? Enumerable.Empty<string>())
            {
                // Relative $ entries require an unambiguous launcher directory.
                try
                {
                    int malformed;
                    List<PclFolderEntry> entries = ParsePclLaunchFolders(raw, installs.Count == 1 ? installs[0] : "", out malformed);
                    foreach (PclFolderEntry entry in entries)
                        AddCandidate(result, entry.Path, "", "PCL2", true);
                    if (malformed > 0)
                        AddIssue(result, "PCL2", "LaunchFolders 中有 " + malformed + " 条目录记录格式无效，已跳过。",
                            @"HKCU\Software\PCL\LaunchFolders");
                }
                catch (Exception ex)
                {
                    AddIssue(result, "PCL2", "读取 LaunchFolders 失败：" + ex.Message, @"HKCU\Software\PCL\LaunchFolders");
                }
            }

            foreach (string setup in setups)
            {
                try
                {
                    if (new FileInfo(setup).Length > MaxConfigBytes)
                    {
                        AddIssue(result, "PCL2", "Setup.ini 超过安全读取大小限制。", setup);
                        continue;
                    }
                    string launcherBase = installs.FirstOrDefault(dir => string.Equals(
                        Path.GetFullPath(setup), Path.GetFullPath(Path.Combine(dir, "PCL", "Setup.ini")),
                        StringComparison.OrdinalIgnoreCase));
                    if (launcherBase == null || !HasPclExecutable(launcherBase))
                    {
                        AddIssue(result, "PCL2", "Setup.ini 不属于已验证的 PCL2 程序目录，已跳过。", setup);
                        continue;
                    }
                    foreach (string value in ReadPclLaunchFolderValues(setup).Where(v => !string.IsNullOrWhiteSpace(v)))
                    {
                        AddCandidate(result, ResolvePclPath(value, launcherBase), launcherBase, "PCL2", true);
                    }
                }
                catch (Exception ex) { AddIssue(result, "PCL2", "读取 Setup.ini 失败：" + ex.Message, setup); }
            }

            foreach (string dir in installs)
            {
                ProbeGameRoot(result, Path.Combine(dir, ".minecraft"), "PCL2 同级");
                ProbeGameRoot(result, dir, "PCL2 同目录");
            }
            if (setups.Count == 0 && installs.Count > 0)
                AddIssue(result, "PCL2",
                    @"未找到 PCL\Setup.ini，已检查注册表和程序附近的游戏目录。",
                    @"HKCU\Software\PCL");
            if (result.Candidates.Count == 0)
                AddIssue(result, "PCL2", "PCL2 配置未提供有效的游戏目录。", "");
        }

        private static List<PclFolderEntry> ParsePclLaunchFolders(string serialized, string launcherBase, out int malformed)
        {
            malformed = 0;
            var entries = new List<PclFolderEntry>();
            if (string.IsNullOrWhiteSpace(serialized)) return entries;
            if (serialized.Length > MaxConfigBytes) throw new InvalidDataException("LaunchFolders 配置超过安全读取大小限制");

            foreach (string record in serialized.Split('|'))
            {
                if (string.IsNullOrWhiteSpace(record)) continue;
                int separator = record.IndexOf('>');
                if (separator <= 0 || separator >= record.Length - 1) { malformed++; continue; }
                string name = record.Substring(0, separator).Trim();
                string rawPath = record.Substring(separator + 1).Trim().Trim('"', '\'');
                if (name.Length == 0 || rawPath.Length == 0)
                { malformed++; continue; }
                try
                {
                    string path;
                    if (rawPath.StartsWith("$", StringComparison.Ordinal))
                    {
                        if (string.IsNullOrWhiteSpace(launcherBase)) throw new IOException("相对路径需要已识别的 PCL2 程序目录");
                        path = ResolvePclPath(rawPath, launcherBase);
                    }
                    else
                    {
                        if (!Regex.IsMatch(Environment.ExpandEnvironmentVariables(rawPath), @"^(?:[A-Za-z]:[\\/]|[\\/]{2}[^\\/]+[\\/][^\\/]+)"))
                            throw new IOException("注册表目录不是绝对路径");
                        string reason;
                        path = ResolvePath(rawPath, launcherBase, out reason);
                        if (!string.IsNullOrEmpty(reason)) throw new IOException(reason);
                    }
                    entries.Add(new PclFolderEntry { Name = name, Path = path });
                }
                catch { malformed++; }
            }
            return entries.GroupBy(x => NormalizeForCompare(x.Path), StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First()).ToList();
        }

        private static List<string> ReadPclLaunchFolderValues(string path)
        {
            var values = new List<string>();
            using (var reader = new StreamReader(path, Encoding.UTF8, true))
            {
                while (true)
                {
                    var key = new StringBuilder();
                    int ch;
                    bool delimiter = false;
                    while ((ch = reader.Read()) >= 0)
                    {
                        if (ch == '\n') break;
                        if (ch == '\r') continue;
                        if (ch == ':' || ch == '=') { delimiter = true; break; }
                        if (key.Length < 128) key.Append((char)ch);
                    }
                    if (ch < 0 && key.Length == 0) break;
                    bool target = delimiter && string.Equals(key.ToString().Trim(), "LaunchFolderSelect", StringComparison.OrdinalIgnoreCase);
                    if (target)
                    {
                        var value = new StringBuilder();
                        while ((ch = reader.Read()) >= 0 && ch != '\n')
                        {
                            if (ch == '\r') continue;
                            if (value.Length >= 32768) throw new InvalidDataException("LaunchFolderSelect 配置过长");
                            value.Append((char)ch);
                        }
                        values.Add(value.ToString().Trim().Trim('"', '\''));
                    }
                    else if (delimiter)
                    {
                        while ((ch = reader.Read()) >= 0 && ch != '\n') { }
                    }
                    if (ch < 0) break;
                }
            }
            return values;
        }

        private static void ScanHmcl(LauncherLocations locations, ScanResult result)
        {
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            foreach (string path in new[]
            {
                Path.Combine(appData, ".hmcl"), Path.Combine(local, ".hmcl"), Path.Combine(profile, ".hmcl"),
                Path.Combine(appData, "HMCL"), Path.Combine(local, "HMCL"), Path.Combine(profile, "HMCL"),
                Path.Combine(Store.BaseDir ?? "", ".hmcl"),
            }) AddPath(locations.HmclDirs, path);

            var configFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var identifiedRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string root in locations.HmclDirs)
            {
                if (!Directory.Exists(root)) continue;
                identifiedRoots.Add(root);
                foreach (string file in new[]
                {
                    Path.Combine(root, "hmcl.json"), Path.Combine(root, "config.json"), Path.Combine(root, ".hmcl.json"),
                    Path.Combine(root, "config", "hmcl.json"), Path.Combine(root, "config", "config.json"),
                }) if (File.Exists(file)) configFiles.Add(file);
            }
            if (configFiles.Count == 0 && (locations.HmclIdentified || identifiedRoots.Count > 0))
                AddIssue(result, "HMCL", "已找到 HMCL 数据位置，但没有找到 hmcl.json 或 config.json 配置文件。", "");

            foreach (string config in configFiles)
            {
                try
                {
                    var info = new FileInfo(config);
                    if (info.Length > MaxConfigBytes)
                    {
                        AddIssue(result, "HMCL", "配置文件超过安全读取大小限制。", config);
                        continue;
                    }
                    var values = new HmclGameDirectoryJsonReader(config).Read();
                    if (values.Count == 0)
                    {
                        AddIssue(result, "HMCL", "配置文件中没有记录可导入的 gameDir。", config);
                        continue;
                    }
                    foreach (string value in values) AddCandidate(result, value, Path.GetDirectoryName(config), "HMCL", true);
                }
                catch (Exception ex) { AddIssue(result, "HMCL", "配置文件损坏或格式不受支持：" + ex.Message, config); }
            }
        }

        private static void AddCandidate(ScanResult result, string rawPath, string baseDirectory, string source, bool configured = false)
        {
            string normalized;
            string reason = "";
            try { normalized = ResolvePath(rawPath, baseDirectory, out reason); }
            catch (Exception ex) { normalized = (rawPath ?? "").Trim(); reason = "路径格式无效：" + ex.Message; }
            string key;
            try { key = NormalizeForCompare(normalized); }
            catch { key = (normalized ?? "").Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
            if (string.IsNullOrWhiteSpace(key)) key = "invalid:" + Guid.NewGuid().ToString("N");

            Candidate candidate;
            if (!result.Candidates.TryGetValue(key, out candidate))
            {
                candidate = new Candidate { Path = normalized, Key = key };
                if (string.IsNullOrWhiteSpace(reason))
                {
                    reason = GameDirectoryError(normalized);
                }
                candidate.Valid = string.IsNullOrWhiteSpace(reason);
                candidate.Reason = reason;
                result.Candidates.Add(key, candidate);
                if (!candidate.Valid)
                    AddIssue(result, source, "已跳过无效游戏目录：" + reason, normalized);
            }
            candidate.Sources.Add(source);
            candidate.Configured |= configured;
        }

        internal static string ResolvePclPath(string raw, string launcherBase)
        {
            string value = (raw ?? "").Trim().Trim('"', '\'');
            string root = Path.GetFullPath(launcherBase).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (value.StartsWith("$", StringComparison.Ordinal))
            {
                value = Path.Combine(root, value.Substring(1).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            }
            value = Environment.ExpandEnvironmentVariables(value);
            string reason;
            string resolved = ResolvePath(value, root, out reason);
            if (!string.IsNullOrEmpty(reason)) throw new IOException(reason);
            return resolved;
        }
        private static bool IsRenamedPcl(string file)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(file) || !file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    || file.StartsWith(@"\\") || !Path.IsPathRooted(file)
                    || !File.Exists(Path.Combine(Path.GetDirectoryName(file), "PCL", "Setup.ini"))) return false;
                var info = FileVersionInfo.GetVersionInfo(file);
                return IsPclName(info.OriginalFilename) || IsPclName(info.ProductName) || IsPclName(info.FileDescription);
            }
            catch { return false; }
        }

        private static bool HasPclExecutable(string directory)
        {
            try { return Directory.EnumerateFiles(directory, "*.exe", SearchOption.TopDirectoryOnly)
                .Any(file => IsPclName(Path.GetFileNameWithoutExtension(file)) || IsRenamedPcl(file)); }
            catch { return false; }
        }
        private static string PclBaseDirectory(string setup, IEnumerable<string> launcherDirs)
        {
            string config = Path.GetFullPath(setup);
            var configDirectory = new DirectoryInfo(Path.GetDirectoryName(config));
            // A shortcut's working directory can be the PCL configuration subfolder.
            // Prefer an actual launcher executable in a bounded ancestor chain.
            var ancestor = configDirectory;
            for (int level = 0; ancestor != null && level < 4; level++, ancestor = ancestor.Parent)
                if (HasPclExecutable(ancestor.FullName)) return ancestor.FullName;
            var directory = configDirectory;
            if (directory.Name.Equals("PCL", StringComparison.OrdinalIgnoreCase) && directory.Parent != null)
            {
                directory = directory.Parent;
                if (directory.Name.Equals(".minecraft", StringComparison.OrdinalIgnoreCase) && directory.Parent != null) directory = directory.Parent;
            }
            // Never let an unverified working-directory hint override the known
            // PCL/Setup.ini layout and introduce another PCL path segment.
            string matched = (launcherDirs ?? Enumerable.Empty<string>()).Where(dir =>
                config.StartsWith(Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                && HasPclExecutable(dir)).OrderByDescending(dir => dir.Length).FirstOrDefault();
            return matched ?? directory.FullName;
        }
        internal static string GameDirectoryError(string directory)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(directory)) return "配置中的目录为空。";
                if ((File.GetAttributes(directory) & FileAttributes.Directory) == 0) return "此路径是文件，不是目录。";
                string full = Path.GetFullPath(directory);
                if (HasPclExecutable(full) && !HasGameStructure(full))
                    return "这是 PCL2 程序目录，未找到游戏文件。";
                foreach (Environment.SpecialFolder folder in new[] { Environment.SpecialFolder.DesktopDirectory,
                    Environment.SpecialFolder.StartMenu, Environment.SpecialFolder.CommonStartMenu,
                    Environment.SpecialFolder.Programs, Environment.SpecialFolder.CommonPrograms })
                {
                    string special = Environment.GetFolderPath(folder);
                    if (!string.IsNullOrEmpty(special) && string.Equals(NormalizeForCompare(full), NormalizeForCompare(special), StringComparison.OrdinalIgnoreCase))
                        return "这是桌面或开始菜单目录，不是游戏目录。";
                }
                if (Store.IsMinecraftRoot(directory)) return "";
                bool empty;
                using (var entries = Directory.EnumerateFileSystemEntries(directory).GetEnumerator()) empty = !entries.MoveNext();
                if (empty) return ""; // Explicit launcher configuration may point to a new, empty game root.
                return "目录存在，但未找到 versions、assets/libraries 或其他 Minecraft 目录结构。";
            }
            catch (UnauthorizedAccessException) { return "没有权限读取此目录，请检查目录访问权限。"; }
            catch (DirectoryNotFoundException) { return "目录不存在。"; }
            catch (FileNotFoundException) { return "目录不存在。"; }
            catch (Exception ex) { return "无法读取目录：" + ex.Message; }
        }

        private static string ResolvePath(string rawPath, string baseDirectory, out string reason)
        {
            reason = "";
            string value = (rawPath ?? "").Trim().Trim('"', '\'');
            if (string.IsNullOrWhiteSpace(value)) { reason = "配置中的路径为空。"; return ""; }
            value = Environment.ExpandEnvironmentVariables(value).Replace('/', Path.DirectorySeparatorChar);
            if (Regex.IsMatch(value, @"%[^%]+%")) reason = "路径包含无法解析的环境变量。";
            try
            {
                if (!Path.IsPathRooted(value)) value = Path.Combine(string.IsNullOrWhiteSpace(baseDirectory) ? Store.BaseDir : baseDirectory, value);
                string full = Path.GetFullPath(value);
                return TrimTrailingSeparators(full);
            }
            catch (Exception ex) { reason = "路径格式无效：" + ex.Message; return value; }
        }

        private static string NormalizeForCompare(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return "";
            return TrimTrailingSeparators(Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.Trim().Replace('/', Path.DirectorySeparatorChar))));
        }

        private static string TrimTrailingSeparators(string full)
        {
            string root = Path.GetPathRoot(full) ?? "";
            return full.Length > root.Length ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : full;
        }

        private static void AddIssue(ScanResult result, string source, string message, string configPath)
        {
            result.Issues.Add(new Dictionary<string, object>
            {
                { "source", source }, { "message", message }, { "configPath", configPath ?? "" },
            });
        }

        private static void CollectShortcuts(string directory, int depth, List<string> output)
        {
            if (depth > MaxDirectoryDepth || output.Count >= MaxShortcuts || string.IsNullOrWhiteSpace(directory)) return;
            try
            {
                // Enumerate once, retaining the same files-before-subfolders order and bounds.
                List<string> children = null;
                foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
                {
                    if (entry is DirectoryInfo)
                    {
                        if (depth < MaxDirectoryDepth && (entry.Attributes & FileAttributes.ReparsePoint) == 0)
                            (children ?? (children = new List<string>())).Add(entry.FullName);
                        continue;
                    }
                    if (!entry.Name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) continue;
                    string name = Path.GetFileNameWithoutExtension(entry.Name);
                    if (IsPclName(name) || IsHmclName(name)) output.Add(entry.FullName);
                    if (output.Count >= MaxShortcuts) return;
                }
                if (children == null) return;
                foreach (string child in children)
                {
                    if (!IsOrdinaryDirectory(child)) continue;
                    CollectShortcuts(child, depth + 1, output);
                    if (output.Count >= MaxShortcuts) return;
                }
            }
            catch { }
        }

        private static string ReadComString(Type type, object instance, string property)
        {
            try { return Convert.ToString(type.InvokeMember(property, BindingFlags.GetProperty, null, instance, null)) ?? ""; }
            catch { return ""; }
        }

        /// <summary>流式跳过 JSON 的其他字段，仅保留 gameDir 字符串，不反序列化账号、Token 等字段。</summary>
        private sealed class HmclGameDirectoryJsonReader
        {
            private readonly StreamReader _reader;
            private readonly List<string> _paths = new List<string>();
            private int _lookahead = -2;

            public HmclGameDirectoryJsonReader(string path) { _reader = new StreamReader(path, Encoding.UTF8, true); }

            public List<string> Read()
            {
                using (_reader)
                {
                    ParseValue(0);
                    SkipWhitespace();
                    if (Peek() >= 0) throw new InvalidDataException("JSON 末尾包含多余内容");
                }
                return _paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            }

            private void ParseValue(int depth)
            {
                if (depth > 64) throw new InvalidDataException("JSON 嵌套层级过深");
                SkipWhitespace();
                int c = Peek();
                if (c == '{') { ParseObject(depth + 1); return; }
                if (c == '[') { ParseArray(depth + 1); return; }
                if (c == '"') { ReadString(false); return; }
                if (c == 't') { ReadLiteral("true"); return; }
                if (c == 'f') { ReadLiteral("false"); return; }
                if (c == 'n') { ReadLiteral("null"); return; }
                if (c == '-' || (c >= '0' && c <= '9')) { ReadNumber(); return; }
                throw new InvalidDataException("JSON 值格式错误");
            }

            private void ParseObject(int depth)
            {
                ReadExpected('{'); SkipWhitespace();
                if (Peek() == '}') { ReadChar(); return; }
                while (true)
                {
                    SkipWhitespace();
                    if (Peek() != '"') throw new InvalidDataException("JSON 对象键格式错误");
                    string key = ReadString(true);
                    SkipWhitespace(); ReadExpected(':'); SkipWhitespace();
                    if (string.Equals(key, "gameDir", StringComparison.OrdinalIgnoreCase) && Peek() == '"')
                    {
                        string path = ReadString(true);
                        if (!string.IsNullOrWhiteSpace(path)) _paths.Add(path);
                    }
                    else ParseValue(depth);
                    SkipWhitespace();
                    int c = ReadChar();
                    if (c == '}') return;
                    if (c != ',') throw new InvalidDataException("JSON 对象分隔符格式错误");
                }
            }

            private void ParseArray(int depth)
            {
                ReadExpected('['); SkipWhitespace();
                if (Peek() == ']') { ReadChar(); return; }
                while (true)
                {
                    ParseValue(depth); SkipWhitespace();
                    int c = ReadChar();
                    if (c == ']') return;
                    if (c != ',') throw new InvalidDataException("JSON 数组分隔符格式错误");
                }
            }

            private string ReadString(bool capture)
            {
                ReadExpected('"');
                var value = capture ? new StringBuilder() : null;
                int length = 0;
                while (true)
                {
                    int c = ReadChar();
                    if (c < 0) throw new InvalidDataException("JSON 字符串未结束");
                    if (c == '"') return value == null ? "" : value.ToString();
                    if (c < 0x20) throw new InvalidDataException("JSON 字符串包含控制字符");
                    if (c == '\\')
                    {
                        c = ReadChar();
                        if (c < 0) throw new InvalidDataException("JSON 转义格式错误");
                        switch (c)
                        {
                            case '"': case '\\': case '/': break;
                            case 'b': c = '\b'; break;
                            case 'f': c = '\f'; break;
                            case 'n': c = '\n'; break;
                            case 'r': c = '\r'; break;
                            case 't': c = '\t'; break;
                            case 'u':
                                int code = 0;
                                for (int i = 0; i < 4; i++)
                                {
                                    int h = ReadChar();
                                    int digit = h >= '0' && h <= '9' ? h - '0' : h >= 'a' && h <= 'f' ? h - 'a' + 10 : h >= 'A' && h <= 'F' ? h - 'A' + 10 : -1;
                                    if (digit < 0) throw new InvalidDataException("JSON Unicode 转义格式错误");
                                    code = (code << 4) | digit;
                                }
                                c = code;
                                break;
                            default: throw new InvalidDataException("JSON 转义格式错误");
                        }
                    }
                    if (capture)
                    {
                        if (++length > 32768) throw new InvalidDataException("JSON 字符串超过长度限制");
                        value.Append((char)c);
                    }
                }
            }

            private void ReadLiteral(string literal)
            {
                foreach (char expected in literal) if (ReadChar() != expected) throw new InvalidDataException("JSON 字面量格式错误");
            }

            private void ReadNumber()
            {
                int count = 0;
                while (true)
                {
                    int c = Peek();
                    if (!(c == '-' || c == '+' || c == '.' || c == 'e' || c == 'E' || (c >= '0' && c <= '9'))) break;
                    ReadChar(); count++;
                }
                if (count == 0) throw new InvalidDataException("JSON 数字格式错误");
            }

            private void SkipWhitespace()
            {
                while (Peek() == ' ' || Peek() == '\t' || Peek() == '\r' || Peek() == '\n') ReadChar();
            }

            private void ReadExpected(char expected)
            {
                if (ReadChar() != expected) throw new InvalidDataException("JSON 结构格式错误");
            }

            private int Peek()
            {
                if (_lookahead == -2) _lookahead = _reader.Read();
                return _lookahead;
            }

            private int ReadChar()
            {
                if (_lookahead == -2) return _reader.Read();
                int value = _lookahead;
                _lookahead = -2;
                return value;
            }
        }
    }
}
