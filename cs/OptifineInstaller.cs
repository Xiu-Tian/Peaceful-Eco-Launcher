using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Text.RegularExpressions;

namespace Geode.Core
{
    /// <summary>OptiFine 的一个构建（如 1.21.4 的 HD_U_J3）。</summary>
    public class OptifineBuild
    {
        public string McVersion;
        public string Type;       // HD_U
        public string Patch;      // J3
        public string FileName;   // OptiFine_1.21.4_HD_U_J3.jar
        public string ForgeVersion; // 元数据里的 Forge 兼容标记，例如 Forge #1902
        public bool Preview;

        public string Display
        {
            get
            {
                if (Preview) return Type + " " + Patch + "（预览）";
                return Type + "_" + Patch;
            }
        }

        public string CleanDisplay
        {
            get { return Preview ? Type + " " + Patch : Type + "_" + Patch; }
        }

        public override string ToString() { return Display; }
    }

    /// <summary>
    /// OptiFine 安装。
    ///
    /// OptiFine 没法像 Fabric 那样只靠元数据拼装：它需要把大量打过补丁的类
    /// 覆盖进原版 jar 里。官方安装器的界面是 Swing（optifine.InstallerFrame），
    /// 但 optifine.Installer 里有一个 public static void doInstall(File)，
    /// 我们用一个小 Java 辅助类（PELOptiFineInstall）反射调用它，无界面完成安装。
    /// </summary>
    public static class OptifineInstaller
    {
        private const string BmclList = "https://bmclapi2.bangbang93.com/optifine/";
        private const string BmclMaven = "https://bmclapi2.bangbang93.com/maven/com/optifine/";
        private const string OfficialAd = "https://optifine.net/adloadx?f=";
        private static readonly Uri OfficialOrigin = new Uri("https://optifine.net/");

        #region 构建列表

        public static List<OptifineBuild> FetchBuilds(string mcVersion, Job job)
        {
            string ignored;
            return FetchBuilds(mcVersion, job, out ignored);
        }

        public static List<OptifineBuild> FetchBuilds(string mcVersion, Job job, out string error)
        {
            error = "";
            var list = new List<OptifineBuild>();
            if (string.IsNullOrEmpty(mcVersion)) return list;
            if (job != null) job.Phase = "查询 OptiFine 构建（" + mcVersion + "）";

            string url = BmclList + Uri.EscapeDataString(mcVersion);
            string text;
            try
            {
                text = Downloader.GetString(url, null, job);
            }
            catch (Exception ex)
            {
                error = "OptiFine 构建列表获取失败：" + ex.Message;
                Log.Warn(error);
                return list;
            }

            var arr = Json.AsArray(Json.Parse(text));
            if (arr == null)
            {
                error = "OptiFine 构建列表格式异常";
                return list;
            }
            foreach (object item in arr)
            {
                var d = Json.AsObject(item);
                if (d == null) continue;
                string type = Json.Str(d, "type", "");
                string patch = Json.Str(d, "patch", "");
                string file = Json.Str(d, "filename", "");
                if (string.IsNullOrEmpty(type) || string.IsNullOrEmpty(file)) continue;
                // 预览版的 type 里已经带了 J3，patch 是 pre1
                bool preview = patch.StartsWith("pre", StringComparison.OrdinalIgnoreCase);
                list.Add(new OptifineBuild
                {
                    McVersion = mcVersion,
                    Type = type,
                    Patch = patch,
                    FileName = file,
                    ForgeVersion = Json.Str(d, "forge", ""),
                    Preview = preview
                });
            }
            // 正式版在前，预览版在后；组内保持接口返回的顺序（新的在前）
            var ordered = new List<OptifineBuild>();
            foreach (OptifineBuild b in list) if (!b.Preview) ordered.Add(b);
            foreach (OptifineBuild b in list) if (b.Preview) ordered.Add(b);
            return ordered;
        }

        #endregion

        #region 安装

        public static string Install(LoaderChoice choice, Job job)
        {
            return Install(choice, job, false);
        }

        internal static string Install(LoaderChoice choice, Job job, bool basePrepared)
        {
            string mc = choice.GameVersion;
            if (string.IsNullOrEmpty(mc)) throw new Exception("缺少游戏版本");

            List<OptifineBuild> builds = FetchBuilds(mc, job);
            if (builds.Count == 0)
                throw new Exception("OptiFine 没有 " + mc + " 的可用构建。可以换一个游戏版本，或改用 Fabric 等加载器。");

            OptifineBuild build = Pick(builds, choice.LoaderVersion);
            Log.Info("准备安装 OptiFine " + build.CleanDisplay + "（" + build.FileName + "）");

            // 1) 原版必须就绪：OptiFine 安装器要复制原版 jar 再打补丁。
            //    没装过就先装一遍（以前这里直接 Prepare，会抛「版本不存在」）。
            if (!basePrepared || !File.Exists(Paths.VersionJson(mc)) || !File.Exists(Paths.VersionJar(mc)))
                Installer.EnsureInstalled(mc, job);

            // 2) 安装器需要 launcher_profiles.json（官方启动器的配置），缺失会直接失败
            EnsureLauncherProfiles();

            // 3) 下载安装包
            job.Phase = "下载 OptiFine 安装包";
            string jar = EnsureInstallerJar(build, job);
            Log.Info("OptiFine 安装包：" + U.Bytes(U.FileSize(jar)));

            // 4) 反射调用 optifine.Installer.doInstall(游戏目录)
            job.Phase = "执行 OptiFine 安装器";
            RunInstaller(jar, build, job);

            // 5) 找到生成的版本
            string id = FindInstalledVersion(build);
            if (id == null)
                throw new Exception("OptiFine 安装器执行完毕，但没有生成版本配置。请查看日志里的安装器输出。");
            Log.Info("OptiFine 已生成版本：" + id);

            // 6) 补齐该版本的库与资源
            Installer.Prepare(id, job, true); // The base was already prepared, including its asset index.
            return id;
        }

        /// <summary>
        /// Fabric + OptiFabric 只把 OptiFine 安装包放进实例 mods 目录，
        /// 由 OptiFabric 在运行时提取；不要走 Forge 的 OptiFine 安装器流程。
        /// </summary>
        public static string EnsureModJar(string mcVersion, string wanted, Job job)
        {
            List<OptifineBuild> builds = FetchBuilds(mcVersion, job);
            if (builds.Count == 0)
                throw new Exception("OptiFine 没有 " + mcVersion + " 的可用构建");
            return EnsureInstallerJar(Pick(builds, wanted), job);
        }

        private static OptifineBuild Pick(List<OptifineBuild> builds, string wanted)
        {
            if (!string.IsNullOrEmpty(wanted))
            {
                string w = wanted.Trim();
                foreach (OptifineBuild b in builds)
                    if (string.Equals(b.Display, w, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(b.CleanDisplay, w, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(b.Type + "_" + b.Patch, w, StringComparison.OrdinalIgnoreCase))
                        return b;
            }
            return builds[0];
        }

        /// <summary>在游戏目录写入最小的 launcher_profiles.json（OptiFine 安装器依赖它）。</summary>
        private static void EnsureLauncherProfiles()
        {
            string path = Path.Combine(Paths.Root, "launcher_profiles.json");
            if (File.Exists(path)) return;
            var json = new Dictionary<string, object>
            {
                { "profiles", new Dictionary<string, object>() },
                { "settings", new Dictionary<string, object>() },
                { "version", 3.0 }
            };
            U.WriteAllText(path, Json.Stringify(json, true));
            Log.Info("已创建 launcher_profiles.json（OptiFine 安装器需要）");
        }

        /// <summary>下载 OptiFine 安装包：优先国内镜像，失败再走官网令牌流程。</summary>
        internal static string EnsureInstallerJar(OptifineBuild build, Job job)
        {
            if (!Regex.IsMatch(build.FileName ?? "", @"\A(?:preview_)?OptiFine_" + Regex.Escape(build.McVersion) + @"_[A-Za-z0-9_]+\.jar\z",
                RegexOptions.IgnoreCase))
                throw new IOException("OptiFine 构建返回了无效的安装包文件名");
            string dir = Path.Combine(Paths.CacheDir, "optifine");
            string dest = Path.Combine(dir, build.FileName);
            var ct = job?.CancellationToken ?? CancellationToken.None;
            string mirror = BmclMaven + Uri.EscapeDataString(build.McVersion) + "/" + Uri.EscapeDataString(build.FileName);
            Exception mirrorError;
            try
            {
                DownloadInstaller(mirror, dest, job, ct);
                return dest;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException) && !FileTransfer.IsDiskFull(ex))
            {
                mirrorError = ex;
                Log.Warn("OptiFine 镜像不可用：" + ex.Message);
            }
            try
            {
                if (job != null) job.Phase = "获取 OptiFine 官网下载地址";
                string html = Downloader.GetString(OfficialAd + Uri.EscapeDataString(build.FileName), null, job, ct);
                string official = ResolveOfficialUrl(html, build.FileName);
                if (job != null) job.Phase = "从 OptiFine 官网下载安装包";
                DownloadInstaller(official, dest, job, ct);
                return dest;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException) && !FileTransfer.IsDiskFull(ex))
            {
                throw new IOException("OptiFine 镜像和官网均未提供可用的安装包。"
                    + "镜像：" + mirrorError.Message + "；官网：" + ex.Message, ex);
            }
        }

        private static void DownloadInstaller(string url, string dest, Job job, CancellationToken ct)
        {
            long credited = 0;
            try
            {
                FileTransfer.DownloadAsync(new[] { url }, dest, null, -1,
                    n => { Interlocked.Add(ref credited, n); if (job != null) { job.Pump(); job.AddBytes(n); } },
                    ct, null, null, OptifineJar.Verify).GetAwaiter().GetResult();
            }
            catch
            {
                job?.AddBytes(-Interlocked.Read(ref credited));
                throw;
            }
            if (job != null)
            {
                long size = U.FileSize(dest);
                job.AddFileTotalBytes(size);
                job.AddFile(Math.Max(0, size - Interlocked.Read(ref credited)));
            }
        }

        // The landing page is HTML, never a candidate for the binary transfer.
        internal static string ResolveOfficialUrl(string html, string fileName)
        {
            foreach (Match link in Regex.Matches(html ?? "", @"\bhref\s*=\s*(?:""([^""]+)""|'([^']+)')",
                RegexOptions.IgnoreCase))
            {
                string href = WebUtility.HtmlDecode(link.Groups[1].Success ? link.Groups[1].Value : link.Groups[2].Value);
                if (!Uri.TryCreate(OfficialOrigin, href, out Uri uri) || uri.Scheme != Uri.UriSchemeHttps
                    || uri.Host != OfficialOrigin.Host || !uri.IsDefaultPort || uri.UserInfo.Length != 0
                    || uri.AbsolutePath != "/downloadx") continue;
                string[] query = uri.Query.TrimStart('?').Split('&');
                var files = query.Where(s => s.StartsWith("f=", StringComparison.Ordinal)).ToArray();
                var tokens = query.Where(s => s.StartsWith("x=", StringComparison.Ordinal)).ToArray();
                if (files.Length == 1 && tokens.Length == 1
                    && string.Equals(Uri.UnescapeDataString(files[0].Substring(2)), fileName, StringComparison.Ordinal)
                    && Regex.IsMatch(tokens[0], @"\Ax=[A-Za-z0-9_-]+\z"))
                    return OfficialOrigin + "downloadx?f=" + Uri.EscapeDataString(fileName) + "&" + tokens[0];
            }
            throw new IOException("OptiFine 官网没有返回此构建的有效下载链接");
        }

        /// <summary>把辅助类解出来，用反射调用安装器。</summary>
        private static void RunInstaller(string jar, OptifineBuild build, Job job)
        {
            string java = Java.FindFor(build.McVersion, job);
            if (string.IsNullOrEmpty(java))
                throw new Exception("安装 OptiFine 需要 Java，请先在设置里检测或安装 Java");

            string helperDir = Path.Combine(Pel.Store.StagingDir, "optifine", "helper", Guid.NewGuid().ToString("N"));
            U.EnsureDir(helperDir);
            try
            {
            string helperClass = Path.Combine(helperDir, "PELOptiFineInstall.class");
            // A truncated/stale cached class can be larger than 200 bytes. Always
            // restore the version embedded in this executable.
            ExtractHelper(helperClass);
            string localJar = Path.Combine(helperDir, "OptiFine-installer.jar");
            File.Copy(jar, localJar, true);

            string args = "-Djava.awt.headless=true -Dfile.encoding=UTF-8 -cp OptiFine-installer.jar;. PELOptiFineInstall --root64 "
                + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(Paths.Root));

            var psi = new System.Diagnostics.ProcessStartInfo(java, args)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = helperDir,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8
            };
            var result = Pel.InstallerProcess.RunAsync(psi, job.CancellationToken, TimeSpan.FromMinutes(10)).GetAwaiter().GetResult();
            foreach (string line in result.Output.Split('\n'))
                if (!string.IsNullOrWhiteSpace(line)) Log.Info("[OptiFine] " + line.Trim());
            if (result.ExitCode != 0)
                throw new Exception("OptiFine 安装器失败（退出码 " + result.ExitCode + "）："
                    + string.Join(" | ", result.Output.Split('\n').Where(l => !string.IsNullOrWhiteSpace(l)).Take(8).Select(l => l.Trim())));
            }
            finally
            {
                // Delete only this invocation's private staging folder, after Java exits.
                string parent = Path.GetFullPath(Path.Combine(Pel.Store.StagingDir, "optifine", "helper")) + Path.DirectorySeparatorChar;
                if (Path.GetFullPath(helperDir).StartsWith(parent, StringComparison.OrdinalIgnoreCase))
                    try { Directory.Delete(helperDir, true); } catch (Exception ex) { Log.Warn("清理 OptiFine 临时目录失败：" + ex.Message); }
            }
        }

        private static void ExtractHelper(string destination)
        {
            var asm = System.Reflection.Assembly.GetExecutingAssembly();
            foreach (string name in asm.GetManifestResourceNames())
            {
                if (!name.EndsWith("PELOptiFineInstall.class", StringComparison.OrdinalIgnoreCase)) continue;
                using (Stream s = asm.GetManifestResourceStream(name))
                {
                    if (s == null) continue;
                    U.EnsureParent(destination);
                    using (var f = File.Create(destination))
                        s.CopyTo(f);
                    return;
                }
            }
            throw new Exception("启动器缺少 OptiFine 安装辅助类，请重新下载完整版本");
        }

        /// <summary>安装器写完版本后，找出对应的版本 ID。</summary>
        internal static string FindInstalledVersion(OptifineBuild build)
        {
            string mc = build.McVersion;
            string file = Path.GetFileNameWithoutExtension(build.FileName);
            string buildVersion = file.Substring(file.IndexOf("OptiFine_", StringComparison.OrdinalIgnoreCase) + "OptiFine_".Length);
            string coordinate = "optifine:OptiFine:" + buildVersion;
            var matches = new List<string>();
            if (!Directory.Exists(Paths.VersionsDir)) return null;
            foreach (string dir in Pel.Store.VersionDirectories(Pel.Store.LoadSettings()))
            {
                string id = Path.GetFileName(dir);
                if (id.IndexOf("OptiFine", StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (!id.StartsWith(mc + "-", StringComparison.OrdinalIgnoreCase)) continue;
                string json = Path.Combine(dir, id + ".json");
                if (!File.Exists(json)) continue;
                var profile = Json.AsObject(Json.Parse(File.ReadAllText(json)));
                if (!string.Equals(Json.Str(profile, "id"), id, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(Json.Str(profile, "inheritsFrom"), mc, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (Json.Arr(profile, "libraries").Any(lib =>
                    string.Equals(Json.Str(Json.AsObject(lib), "name"), coordinate, StringComparison.OrdinalIgnoreCase)))
                    matches.Add(id);
            }
            return matches.Count == 1 ? matches[0] : null;
        }

        #endregion
    }
}
