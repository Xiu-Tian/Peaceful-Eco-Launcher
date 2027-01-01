using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32.SafeHandles;

namespace Pel
{
    internal static partial class LauncherUpdater
    {
        // Fill this in after the public PEL update repository has been created.
        private const string GitHubRepository = "Xiu-Tian/Peaceful-Eco-Launcher";
        private const string UpdateManifestUrl = "https://raw.githubusercontent.com/Xiu-Tian/Peaceful-Eco-Launcher/main/assets/update-manifest.json";
        private const string AssetName = "PeacefulEcoLauncher.exe";
        private const long MaxDownloadBytes = 256L * 1024 * 1024;
        private static readonly object Gate = new object();
        private static readonly SemaphoreSlim CheckGate = new SemaphoreSlim(1, 1);
        private static Release latest;
        private static string state = "idle";
        private static string message = "尚未检查";
        private static int percent;
        private static long updateBytes, updateTotal;
        private static bool updateTask;
        private static bool autoApply;
        private static bool manualInstallRequired;
        private const string ManualInstallMessage = "更新包已校验。当前 Windows 会话以管理员权限运行，无法安全自动重启。可打开更新包位置，关闭 PEL 后用它替换原启动器 EXE（保留原文件名及 PEL、旧版 Launcher 数据文件夹）。";
        private static string stagedPath;
        private static string updateSource = "";

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
            uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr FindResourceW(IntPtr module, IntPtr name, IntPtr type);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr LoadResource(IntPtr module, IntPtr resource);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr LockResource(IntPtr data);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint SizeofResource(IntPtr module, IntPtr resource);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr GetModuleHandleW(string name);

        // 引导层把独立更新器作为 RT_RCDATA 10:204 内嵌在启动器 EXE 里。更新时解出到临时目录运行，
        // 这样被替换的进程和正在执行的程序是两个文件，不需要“把自己复制一份”。旧版本没有该资源，
        // 返回 null 时调用方回退到原来的自复制流程。
        private static byte[] EmbeddedUpdaterBytes()
        {
            IntPtr module = GetModuleHandleW(null);
            IntPtr resource = FindResourceW(module, (IntPtr)204, (IntPtr)10);
            if (resource == IntPtr.Zero) return null;
            uint size = SizeofResource(module, resource);
            IntPtr data = LoadResource(module, resource);
            IntPtr pointer = data == IntPtr.Zero ? IntPtr.Zero : LockResource(data);
            if (size == 0 || pointer == IntPtr.Zero)
                throw new InvalidOperationException("内嵌更新器资源损坏，已保留更新包，请重新下载。");
            var bytes = new byte[size];
            Marshal.Copy(pointer, bytes, 0, bytes.Length);
            return bytes;
        }

        internal static string ExtractEmbeddedUpdater(string directory)
        {
            byte[] bytes = EmbeddedUpdaterBytes();
            if (bytes == null) return null;
            string path = Path.Combine(directory, "PELUpdater.exe");
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                stream.Write(bytes, 0, bytes.Length);
            return path;
        }

        internal static void CheckReplaceAccess(string target)
        {
            const uint deleteAccess = 0x10000, shareAll = 7, openExisting = 3;
            using (var handle = CreateFileW(target, deleteAccess, shareAll, IntPtr.Zero, openExisting, 0, IntPtr.Zero))
            {
                if (handle.IsInvalid)
                {
                    int code = Marshal.GetLastWin32Error();
                    if (code != 5) // ERROR_ACCESS_DENIED can be resolved by the native helper's same-user UAC retry.
                        throw new IOException("无法检查当前启动器是否被占用（Windows 错误 " + code
                            + "）。旧版未关闭，更新包已保留。请关闭占用文件的程序后重试。", new Win32Exception(code));
                    try { Geode.Core.Log.Warn("[updater] 普通权限无法取得当前 EXE 的删除权限；继续交给原生更新助手，必要时请求同一用户的 Windows 权限确认。"); } catch { }
                }
            }

            // A writable Launcher data directory does not imply the EXE's parent is writable.
            string probe = Path.Combine(Path.GetDirectoryName(target), ".pel-update-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var file = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    4096, FileOptions.DeleteOnClose)) { file.WriteByte(0); }
            }
            catch (UnauthorizedAccessException)
            {
                try { Geode.Core.Log.Warn("[updater] 普通权限无法写入启动器目录；继续交给原生更新助手，必要时请求同一用户的 Windows 权限确认。"); } catch { }
            }
            catch (IOException ex)
            {
                if ((ex.HResult & 0xffff) != 5) throw;
                try { Geode.Core.Log.Warn("[updater] 启动器目录普通权限探测被拒绝；继续交给原生更新助手，必要时请求同一用户的 Windows 权限确认。"); } catch { }
            }
        }

        private sealed class Release
        {
            public string Version;
            public string Name;
            public string Notes;
            public string Url;
            public string Sha256;
            public long Size;
        }

        private sealed class ParsedVersion
        {
            public int Major, Minor, Patch;
            public string[] Pre;
        }

        internal static async Task<object> CheckAsync()
        {
            await CheckGate.WaitAsync().ConfigureAwait(false);
            try
            {
#if PEL_QUARK_LAB
                // Only the isolated lab build can re-stage the pinned release.
                lock (Gate)
                {
                    if (BusyLocked() && state != "ready") return CheckSnapshot(latest);
                    TryRemovePackage(stagedPath);
                    stagedPath = null; stagedRelease = null;
                    latest = new Release { Version = CurrentVersion(), Name = "PEL " + CurrentVersion(),
                        Sha256 = QuarkLab.Sha256, Size = QuarkLab.Size };
                    state = "available"; updateTask = false; percent = 0;
                    message = "同版实验：仅接受构建时发布清单中的 EXE，校验通过后需手动确认安装。";
                    return CheckSnapshot(latest);
                }
#else
                if (!Configured())
                {
                    lock (Gate) { latest = null; state = "unconfigured"; message = "更新仓库尚未配置"; percent = 0; }
                    return new Dictionary<string, object>
                    {
                        { "configured", false }, { "available", false }, { "currentVersion", CurrentVersion() },
                        { "message", "更新仓库尚未配置；创建公开 GitHub 仓库后即可启用" },
                    };
                }

                lock (Gate) { if (BusyLocked()) return CheckSnapshot(latest); state = "checking"; message = "正在检查启动器更新…"; percent = 0; updateTask = false; }
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                var sources = await Task.WhenAll(
                    ReadSourceAsync(true), ReadSourceAsync(false)).ConfigureAwait(false);
                return SelectUpdate(sources[0], sources[1]);
#endif
            }
            catch (Exception ex)
            {
                lock (Gate)
                {
                    state = "error"; message = "检查更新失败：" + ex.Message; latest = null;
                    return CheckSnapshot(null);
                }
            }
            finally { CheckGate.Release(); }
        }

        private sealed class Source
        {
            internal object[] Rows = new object[0];
            internal string Error;
            internal bool Verified;
        }

        // Verify the original bytes before interpreting JSON. Only the fixed first
        // field is removed. Never take a verification key from a remote response.
        private static object VerifyManifest(byte[] bytes)
        {
            const int limit = 4 * 1024 * 1024;
            if (bytes == null || bytes.Length > limit) throw new InvalidDataException("更新清单长度无效");
            var utf8 = new UTF8Encoding(false, true);
            string text = utf8.GetString(bytes);
            var field = Regex.Match(text, "\\A\\{\\n  \"signature\": \"([A-Za-z0-9+/]{512})\",\\n");
            if (!field.Success) throw new InvalidDataException("更新清单缺少有效的发布签名");
            string body = "{\n" + text.Substring(field.Length);
            using (var rsa = new RSACng())
            {
                rsa.ImportParameters(new RSAParameters {
                    Modulus = Convert.FromBase64String(ReleaseTrust.Modulus), Exponent = new byte[] { 1, 0, 1 }
                });
                if (!rsa.VerifyData(utf8.GetBytes("PEL:update-manifest:v1\n" + body),
                    Convert.FromBase64String(field.Groups[1].Value), HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
                    throw new InvalidDataException("更新清单签名校验失败，已阻止更新");
            }
            var doc = Json.Obj(new JavaScriptSerializer { MaxJsonLength = limit }.DeserializeObject(body));
            if (doc == null || doc.ContainsKey("signature") || Json.Long(Json.Pick(doc, "schemaVersion"), 0) != 1
                || !(Json.Pick(doc, "releases") is object[] rows) || rows.Length != 1
                || !(Json.Pick(rows[0], "draft") is bool draft) || draft)
                throw new InvalidDataException("签名更新清单结构无效");
            return doc;
        }

        private static async Task<Source> ReadSourceAsync(bool api)
        {
            try
            {
                string url = api ? "https://api.github.com/repos/" + GitHubRepository + "/releases?per_page=30" : UpdateManifestUrl;
                var data = await ReadJsonAsync(url, api).ConfigureAwait(false);
                var rows = Json.Arr(api ? data : Json.Pick(Json.Obj(data), "releases"))
                    .Where(x => Json.Obj(x) != null && !Json.Bool(Json.Pick(Json.Obj(x), "draft"))
                        && ParseVersion(Json.Str(Json.Pick(Json.Obj(x), "tag_name"))) != null).ToArray();
                if (rows.Length == 0) throw new InvalidDataException("没有可识别的公开版本");
                return new Source { Rows = rows, Verified = !api };
            }
            catch (Exception ex) { return new Source { Error = ex.Message }; }
        }

        private static object SelectUpdate(Source api, Source manifest)
        {
            if (!manifest.Verified || manifest.Error != null || manifest.Rows.Length != 1)
                throw new InvalidDataException("未能验证更新清单，不能仅凭 GitHub 发布信息更新。" + manifest.Error);
            var signedRow = manifest.Rows[0];
            string signedTag = Json.Str(Json.Pick(signedRow, "tag_name"));
            // Unsigned API rows may contradict the signed asset but never authorize a release.
            var releases = manifest.Rows.Concat(api.Rows.Where(r => Json.Str(Json.Pick(r, "tag_name")) == signedTag));
            var current = ParseVersion(CurrentVersion());
            if (current == null) throw new InvalidDataException("无法识别当前版本");
            var observed = new Dictionary<string, Release>(StringComparer.Ordinal);
            var conflicts = new HashSet<string>(StringComparer.Ordinal);
            Release best = null;
            Release newerWithoutAsset = null;
            foreach (var raw in releases)
            {
                var row = Json.Obj(raw);
                if (row == null || Json.Bool(Json.Pick(row, "draft"))) continue;
                string tag = Json.Str(Json.Pick(row, "tag_name"));
                var parsed = ParseVersion(tag);
                if (parsed == null) continue;
                int order = Compare(parsed, current);
                if (order <= 0 || (current.Pre == null && (parsed.Pre != null || Json.Bool(Json.Pick(row, "prerelease"))))) continue;

                var missingAssetCandidate = new Release
                {
                    Version = tag,
                    Name = Json.Str(Json.Pick(row, "name"), tag),
                    Notes = Json.Str(Json.Pick(row, "body"), ""),
                };
                if (newerWithoutAsset == null || Compare(parsed, ParseVersion(newerWithoutAsset.Version)) > 0)
                    newerWithoutAsset = missingAssetCandidate;

                var assets = Json.Arr(Json.Pick(row, "assets"));
                var matches = assets.Select(Json.Obj).Where(a => a != null
                    && string.Equals(Json.Str(Json.Pick(a, "name")), AssetName, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matches.Length > 1) { conflicts.Add(tag); continue; }
                if (matches.Length == 0) continue;
                var asset = matches[0];
                string digest = Json.Str(Json.Pick(asset, "digest"));
                var match = Regex.Match(digest ?? "", @"\Asha256:([0-9a-fA-F]{64})\z");
                string url = Json.Str(Json.Pick(asset, "browser_download_url"));
                long size = Json.Long(Json.Pick(asset, "size"), 0);
                if (!Regex.IsMatch(tag, @"\A[vV]?[0-9][0-9a-zA-Z.-]{0,127}\z")
                    || url != "https://github.com/" + GitHubRepository + "/releases/download/" + tag + "/" + AssetName
                    || Json.Str(Json.Pick(asset, "name")) != AssetName || !UpdateSizeAllowed(size)
                    || (!string.IsNullOrEmpty(digest) && !match.Success))
                { conflicts.Add(tag); continue; }

                var candidate = new Release
                {
                    Version = tag,
                    Name = Json.Str(Json.Pick(row, "name"), tag),
                    Notes = Json.Str(Json.Pick(row, "body"), ""),
                    Url = url,
                    Sha256 = match.Success ? match.Groups[1].Value.ToLowerInvariant() : "",
                    Size = size,
                };
                if (observed.TryGetValue(tag, out var prior) &&
                    (prior.Size != size || (prior.Sha256.Length != 0 && candidate.Sha256.Length != 0 && prior.Sha256 != candidate.Sha256)))
                    conflicts.Add(tag);
                if (prior == null || prior.Sha256.Length == 0) observed[tag] = candidate;
                if (ReferenceEquals(raw, signedRow)) best = candidate;
            }

            if (newerWithoutAsset != null && conflicts.Any(tag => Compare(ParseVersion(tag), ParseVersion(newerWithoutAsset.Version)) == 0))
                throw new InvalidDataException("最新版本的更新地址、大小或 SHA-256 无效或冲突，已阻止安装。");
            lock (Gate)
            {
                if (best != null && Compare(ParseVersion(newerWithoutAsset.Version), ParseVersion(best.Version)) > 0)
                    best = null;
                if (best != null && !string.IsNullOrWhiteSpace(newerWithoutAsset.Notes))
                    best.Notes = newerWithoutAsset.Notes;
                latest = best ?? newerWithoutAsset;
                if (best == null && newerWithoutAsset != null)
                {
                    state = "unavailable";
                    message = "发现新版本 " + newerWithoutAsset.Name + "，但未找到可验证的 " + AssetName + " 更新包";
                }
                else if (best == null && (api.Error != null || manifest.Error != null))
                {
                    state = "partial";
                    message = api.Error != null
                        ? "清单暂无新版，GitHub 未能核实：" + api.Error
                        : "GitHub 暂无新版，更新清单未能核实：" + manifest.Error;
                }
                else if (best == null) { state = "latest"; message = "当前已是最新版本"; }
                else if (string.IsNullOrEmpty(best.Sha256)) { state = "unverified"; message = "签名清单缺少可验证的 SHA-256，已阻止下载"; }
                else { state = "available"; message = "发现新版本 " + best.Name; }
                percent = 0;
            }
            var result = CheckSnapshot(latest);
            return result;
        }

        private static async Task<object> ReadJsonAsync(string url, bool githubApi)
        {
            var request = (HttpWebRequest)WebRequest.Create(url + (githubApi ? "&" : "?") + "_=" + DateTime.UtcNow.Ticks);
            request.CachePolicy = new System.Net.Cache.RequestCachePolicy(System.Net.Cache.RequestCacheLevel.NoCacheNoStore);
            request.Headers[HttpRequestHeader.CacheControl] = "no-cache";
            request.Method = "GET";
            request.AllowAutoRedirect = false;
            request.Accept = githubApi ? "application/vnd.github+json" : "application/json";
            request.UserAgent = "PeacefulEcoLauncher/" + CurrentVersion();
            request.Timeout = 10000;
            request.ReadWriteTimeout = 12000;
            if (githubApi) request.Headers["X-GitHub-Api-Version"] = "2022-11-28";
            try
            {
                using (var timeout = new CancellationTokenSource(12000))
                using (timeout.Token.Register(request.Abort))
                using (var response = (HttpWebResponse)await request.GetResponseAsync().ConfigureAwait(false))
                {
                    const int limit = 4 * 1024 * 1024;
                    if (response.StatusCode != HttpStatusCode.OK || response.ContentLength > limit)
                        throw new InvalidDataException("更新元数据响应无效");
                    using var stream = response.GetResponseStream();
                    using var body = new MemoryStream();
                    byte[] buffer = new byte[32768];
                    int count;
                    while ((count = await stream.ReadAsync(buffer, 0, buffer.Length, timeout.Token).ConfigureAwait(false)) > 0)
                    {
                        if (body.Length + count > limit) throw new InvalidDataException("更新元数据过大");
                        body.Write(buffer, 0, count);
                    }
                    if (!githubApi) return VerifyManifest(body.ToArray());
                    using var reader = new StreamReader(new MemoryStream(body.GetBuffer(), 0, (int)body.Length), new UTF8Encoding(false, true));
                    return new JavaScriptSerializer { MaxJsonLength = limit }.DeserializeObject(reader.ReadToEnd());
                }
            }
            catch (WebException ex)
            {
                throw new IOException(DescribeHttpFailure(ex), ex);
            }
        }

        private static string DescribeHttpFailure(WebException error)
        {
            var response = error.Response as HttpWebResponse;
            if (response == null) return error.GetBaseException().Message;
            string body = "";
            int statusCode = (int)response.StatusCode;
            string status = statusCode + " " + response.StatusDescription;
            string rateRemaining = response.Headers["X-RateLimit-Remaining"];
            string retryAfter = response.Headers["Retry-After"];
            try
            {
                using (response)
                using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                {
                    var buffer = new char[4096];
                    body = new string(buffer, 0, reader.Read(buffer, 0, buffer.Length));
                }
            }
            catch { try { response.Close(); } catch { } }

            try
            {
                var json = Json.Obj(Json.Parse(body));
                string message = Json.Str(json != null && json.ContainsKey("message") ? json["message"] : null);
                if (!string.IsNullOrWhiteSpace(message)) body = message;
            }
            catch { }
            if (body.Length > 240) body = body.Substring(0, 240) + "…";
            if (statusCode == 403 && (rateRemaining == "0" || body.IndexOf("rate limit", StringComparison.OrdinalIgnoreCase) >= 0))
                return "GitHub API 返回 403（请求限流）" + (retryAfter == null ? "，请稍后重试" : "；请在 " + retryAfter + " 秒后重试");
            return "远程服务器返回 HTTP " + status + (string.IsNullOrWhiteSpace(body) ? "" : "：" + body);
        }

        internal const string QuarkShareUrl = "https://pan.quark.cn/s/30adaf0cf935#/list/share";
        private static Release stagedRelease;
        internal static void BeginQuarkDownload()
        {
            lock (Gate)
            {
                if (BusyLocked())
                    throw new InvalidOperationException("已有更新任务正在处理");
                RequireMetadata();
                state = "awaiting"; percent = 0;
#if PEL_QUARK_LAB
                autoApply = false;
#else
                autoApply = true;
#endif
                updateSource = "quark";
                updateTask = true; updateBytes = 0; updateTotal = 0;
                message = "请在夸克网页完成登录，PEL 将查找并下载更新包。";
            }
        }

        private static bool BusyLocked() => state == "checking" || state == "awaiting" || state == "downloading"
            || state == "verifying" || state == "ready" || state == "applying";

        private static bool Eligible(Release release)
        {
            if (release == null) return false;
            int order = Compare(ParseVersion(release.Version), ParseVersion(CurrentVersion()));
#if PEL_QUARK_LAB
            return order == 0 && release.Sha256 == QuarkLab.Sha256;
#else
            return order > 0;
#endif
        }

        private static void RequireMetadata()
        {
            var release = latest;
            if (!Eligible(release) || !UpdateSizeAllowed(release.Size)
                || !Regex.IsMatch(release.Sha256 ?? "", @"^[0-9a-fA-F]{64}$"))
                throw new InvalidOperationException("没有有效的更新版本和可信 SHA-256");
        }

        internal static bool UpdateSizeAllowed(long size) => size > 0 && size <= MaxDownloadBytes;
        internal static long QuarkExpectedSize()
        {
            lock (Gate) return state == "awaiting" && latest != null && UpdateSizeAllowed(latest.Size) ? latest.Size : 0;
        }
        internal static bool UpdateTransferSizeAllowed(ulong size) => size <= (ulong)MaxDownloadBytes;

        internal static string NewDownloadPath()
        {
            string dir = Store.UpdatesDir;
            Directory.CreateDirectory(dir);
            // The browser appends .crdownload. Keep a PEL-specific stem so an
            // interrupted download can be recognized even without a complete PE.
            return Path.Combine(dir, "pel-quark-" + Guid.NewGuid().ToString("N") + ".exe");
        }

        internal static void ReportQuarkProgress(long received, long total, string detail = null)
        {
            lock (Gate)
            {
                if (state != "awaiting" && state != "downloading") return;
                state = "downloading";
                updateBytes = received; updateTotal = total;
                percent = total > 0 ? (int)Math.Min(99, received * 100 / total) : 0;
                message = detail ?? (total > 0 && received >= total
                    ? "下载字节已收齐，正在等待文件落盘并校验…"
                    : "正在从夸克下载 " + latest.Name + (total > 0 ? " · " + percent + "%" : ""));
            }
        }

        internal static void ReportQuarkInterrupted(string reason)
        {
            lock (Gate)
            {
                if (state != "awaiting" && state != "downloading") return;
                state = "error"; percent = 0;
                autoApply = false;
                message = reason + "。可重新打开夸克或导入本地更新包。";
            }
        }

        internal static void ReportQuarkWaiting(string reason)
        {
            lock (Gate)
            {
                if (state != "awaiting") return;
                message = reason;
            }
            Geode.Core.Log.Info("[updater] " + reason);
        }

        internal static Task<object> VerifyAndStageAsync(string source, bool fromBrowser)
            => StageAsync(source, fromBrowser, null);

        internal static async Task<object> StageAsync(string source, bool fromBrowser, Func<string, Task<string>> recycle)
        {
            Release release;
            lock (Gate)
            {
                RequireMetadata();
                if (state == "checking" || state == "verifying" || state == "applying"
                    || (fromBrowser ? state != "downloading" : state == "downloading" || state == "ready"))
                    throw new InvalidOperationException("当前不能导入更新包");
                release = latest;
                updateTask = true;
                if (!fromBrowser)
                {
                    updateSource = "local";
                    autoApply = false;
                    updateBytes = 0; updateTotal = 0;
                }
                state = "verifying"; percent = 99; message = "正在校验更新版本和 SHA-256…";
            }
            string next = null;
            FileStream verifiedLock = null;
            if (!fromBrowser) recycle = null;
            try
            {
                await Task.Run(() =>
                {
                    next = NewDownloadPath();
                    using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        CheckLength(input.Length);
                        if (input.Length != release.Size) throw new InvalidDataException("更新包大小与发布清单不符，已阻止安装。");
                        using (var output = new FileStream(next, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                            input.CopyTo(output);
                    }
                    // Keep the verified bytes immutable until Quark's secondary
                    // file fingerprint is compared. Deny writers and renames.
                    if (recycle != null) verifiedLock = File.OpenRead(next);
                    VerifyPackage(next, release.Version, release.Sha256);
                }).ConfigureAwait(recycle != null);
                // Stay in "verifying" until the optional, bounded recycle attempt
                // finishes. The frontend may restart immediately on "ready".
                string cleanup = "";
                if (recycle != null)
                {
                    lock (Gate) message = "校验通过，正在核对本次夸克转存记录…";
                    try { cleanup = await recycle(next); }
                    catch { cleanup = "未能确认夸克回收结果。"; }
                    verifiedLock.Dispose();
                    Geode.Core.Log.Info("[updater] " + cleanup);
                }
                string previous;
                lock (Gate)
                {
                    previous = stagedPath; stagedPath = next; stagedRelease = release;
                    updateBytes = new FileInfo(next).Length;
                    updateTotal = updateBytes;
                    manualInstallRequired = false;
                    state = "ready"; percent = 100; message = cleanup + release.Name + (autoApply
                        ? " 已通过校验，正在准备自动重启安装" : " 已通过校验，可重启安装");
                }
                TryRemovePackage(previous);
                return Status();
            }
            catch (Exception ex)
            {
                verifiedLock?.Dispose();
                TryRemovePackage(next);
                lock (Gate) { state = "error"; autoApply = false; percent = 0; message = "更新包未通过校验：" + ex.Message; }
                Geode.Core.Log.Warn("[updater] 更新包校验失败：" + ex.Message);
                throw;
            }
        }

        internal static void TryRemovePackage(string path)
        {
            if (path == null) return;
            try
            {
                // This is the exact path allocated for this transaction, never the
                // input selected by a user importing a local update or ZIP.
                if (!string.Equals(Path.GetDirectoryName(path), Store.UpdatesDir, StringComparison.OrdinalIgnoreCase)
                    || !DownloadName.IsMatch(Path.GetFileName(path))) return;
                if (File.Exists(path)) ManagedCleanupFile.TryDelete(path, DateTime.MaxValue, _ => true);
                string partial = path + ".crdownload";
                if (File.Exists(partial)) ManagedCleanupFile.TryDelete(partial, DateTime.MaxValue, _ => true);
            }
            catch (Exception) { }
        }

        private static void CheckLength(long actual)
        {
            if (!UpdateSizeAllowed(actual))
                throw new InvalidDataException("更新包为空或超过 256 MB");
        }

        internal static void VerifyPackage(string path, string version, string sha256)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var sha = SHA256.Create())
            {
                CheckLength(stream.Length);
                string actual = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
                if (!Regex.IsMatch(sha256 ?? "", @"^[0-9a-fA-F]{64}$") || !string.Equals(actual, sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("SHA-256 与 " + version + " 的发布摘要不一致，已阻止安装。请核对分享文件与发布清单是否来自同一次构建。");
                var detected = ParseVersion(FileVersionInfo.GetVersionInfo(path).ProductVersion);
                var expected = ParseVersion(version);
                if (detected == null || expected == null || Compare(detected, expected) != 0)
                    throw new InvalidDataException("EXE 产品版本与预期版本不一致，已阻止安装");
            }
        }

        internal static object ApplyAndRestart()
        {
            string staged;
            Release release;
            string target = Environment.GetEnvironmentVariable("PEL_DISTRIBUTION_EXE");
            lock (Gate)
            {
                if (state != "ready" || string.IsNullOrWhiteSpace(stagedPath) || !File.Exists(stagedPath))
                    throw new InvalidOperationException("更新包尚未下载并校验完成");
                if (stagedRelease == null || stagedRelease != latest) throw new InvalidOperationException("更新版本已变化");
                release = stagedRelease;
                staged = stagedPath;
                state = "applying"; message = "正在准备安全替换启动器…";
            }
            try
            {
                if (Tasks.Busy) throw new InvalidOperationException("还有游戏安装、下载或启动任务在运行，请完成后再重启更新。");
                if (string.IsNullOrWhiteSpace(target) || !Path.IsPathRooted(target) || !File.Exists(target))
                    throw new InvalidOperationException("无法定位当前启动器 EXE");
                target = Path.GetFullPath(target);
                string backup = target + ".pel-previous";

                // The install/data tree can be Low-integrity even when the
                // launcher itself has a normal user token. Do not launch a
                // helper from there or its token can be capped to Low.
                string updateDir = Path.Combine(Path.GetTempPath(), "PEL-update-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(updateDir);
                string helper = ExtractEmbeddedUpdater(updateDir);
                bool embedded = helper != null;
                if (!embedded)
                {
                    // Older builds carry no embedded updater: keep the legacy path, where this EXE's
                    // own bootstrap --apply-update mode is copied out and used as the replacement helper.
                    if (File.Exists(backup)) throw new InvalidOperationException("检测到上次更新留下的恢复文件：" + Path.GetFileName(backup) + "。请先保留该文件并恢复/检查后再更新。");
                    helper = Path.Combine(updateDir, "apply-helper.exe");
                    File.Copy(target, helper, false);
                }
                CheckReplaceAccess(target);
                string marker = Path.Combine(updateDir, "healthy-" + Guid.NewGuid().ToString("N") + ".marker");
                bool elevatedSession = WebViewStartupPolicy.IsAdministratorSession();
                string arguments = BuildApplyHelperArguments(target, staged, Process.GetCurrentProcess().Id, marker, elevatedSession)
                    + " --sha256=" + release.Sha256;
                // The embedded updater owns stale-backup cleanup, same-user elevation and the health
                // window, so hand it the full contract instead of the bootstrap's default timings.
                // The embedded updater owns stale-backup cleanup, same-user elevation (UAC only when the
                // move is denied) and the health window, so hand it the release contract explicitly.
                // It rejects unknown switches, so only the flags it parses are allowed here.
                if (embedded) arguments += " --wait-ms=30000 --health-ms=180000 --size=" + release.Size;
                var start = new ProcessStartInfo
                {
                    FileName = helper,
                    Arguments = arguments,
                    WorkingDirectory = Path.GetDirectoryName(target),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                using (var helperLock = embedded ? File.OpenRead(helper) : null)
                using (var hold = new FileStream(staged, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (embedded)
                    {
                        var expected = EmbeddedUpdaterBytes();
                        if (expected == null || helperLock.Length != expected.Length || !File.ReadAllBytes(helper).SequenceEqual(expected))
                            throw new InvalidDataException("更新助手与内嵌资源不一致，已阻止启动");
                    }
                    if (hold.Length != release.Size) throw new InvalidDataException("暂存更新包大小已变化");
                    VerifyPackage(staged, release.Version, release.Sha256);
                    using (var process = Process.Start(start))
                        if (process == null) throw new InvalidOperationException("无法启动原生更新工具");
                }
                lock (Gate) { message = "更新阶段已启动，正在关闭旧版本并重启…"; }
                return new Dictionary<string, object> { { "started", true }, { "message", "即将关闭并安装更新" } };
            }
            catch (Exception ex)
            {
                string reason = "无法开始安装更新，旧版未关闭，已下载的更新包仍可重试：" + ex.Message;
                lock (Gate) { state = "ready"; autoApply = false; message = reason; }
                try { Geode.Core.Log.Warn("[updater] " + reason); } catch { }
                throw new InvalidOperationException(reason, ex);
            }
        }

        internal static async Task<object> RevealStagedUpdateAsync()
        {
            string path;
            Release release;
            lock (Gate)
            {
                if (state != "ready" || stagedRelease == null || stagedRelease != latest || string.IsNullOrEmpty(stagedPath))
                    throw new InvalidOperationException("没有可用的已校验更新包");
                path = stagedPath;
                release = stagedRelease;
            }
            await Task.Run(() => VerifyPackage(path, release.Version, release.Sha256)).ConfigureAwait(false);
            await FolderAccess.OpenAsync(path).ConfigureAwait(false);
            return new { ok = true };
        }

        private static string QuoteArgument(string value)
        {
            var result = new StringBuilder("\"");
            int slashes = 0;
            foreach (char c in value ?? "")
            {
                if (c == '\\') { slashes++; continue; }
                if (c == '"') { result.Append('\\', slashes * 2 + 1).Append('"'); slashes = 0; continue; }
                result.Append('\\', slashes).Append(c); slashes = 0;
            }
            result.Append('\\', slashes * 2).Append('"');
            return result.ToString();
        }

        internal static string BuildApplyHelperArguments(string target, string staged, int processId, string marker, bool relaunchUnelevated = false)
        {
            // The native helper retries with same-user UAC consent only if replacing
            // the EXE is denied; the preflight deliberately lets that fallback run.
            return "--apply-update " + QuoteArgument(target) + " " + QuoteArgument(staged) + " "
                + processId.ToString(System.Globalization.CultureInfo.InvariantCulture) + " " + QuoteArgument(marker)
                + (relaunchUnelevated ? " --elevated" : "");
        }

        internal static void MarkHealthy()
        {
            try
            {
                string marker = Environment.GetEnvironmentVariable("PEL_UPDATE_HEALTH_MARKER");
                if (string.IsNullOrWhiteSpace(marker) || !Path.IsPathRooted(marker)) return;
                File.WriteAllText(marker, DateTime.UtcNow.ToString("O"), new UTF8Encoding(false));
                try { Geode.Core.Log.Info("[updater] 新版本首屏初始化成功，已通知更新阶段"); } catch { }
            }
            catch { }
        }

        internal static object Status()
        {
            lock (Gate) return SnapshotLocked();
        }

        private static Dictionary<string, object> SnapshotLocked()
        {
            return new Dictionary<string, object>
            {
                { "configured", Configured() }, { "state", state }, { "message", message }, { "percent", percent },
                { "updateTask", updateTask }, { "bytes", updateBytes }, { "totalBytes", updateTotal },
                { "autoApply", autoApply && updateTask },
                { "manualInstallRequired", state == "ready" && manualInstallRequired },
                { "source", updateSource },
                { "version", latest?.Name ?? "" }, { "notes", latest?.Notes ?? "" },
                { "available", Eligible(latest) },
                { "downloadAvailable", latest != null && !string.IsNullOrEmpty(latest.Sha256) },
            };
        }

        private static Dictionary<string, object> CheckSnapshot(Release release)
        {
            lock (Gate)
            {
                var data = SnapshotLocked();
                data["configured"] = true;
                data["currentVersion"] = CurrentVersion();
                data["latestVersion"] = release == null ? "" : release.Name;
                data["available"] = Eligible(release);
                data["downloadAvailable"] = release != null && !string.IsNullOrEmpty(release.Sha256);
                data["message"] = message;
                return data;
            }
        }

        private static bool Configured()
        {
            return Regex.IsMatch(GitHubRepository, @"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$")
                && GitHubRepository.IndexOf("__", StringComparison.Ordinal) < 0;
        }

        internal static string CurrentVersion()
        {
            try
            {
                string version = FileVersionInfo.GetVersionInfo(Assembly.GetExecutingAssembly().Location).ProductVersion;
                if (!string.IsNullOrWhiteSpace(version)) return version.Trim();
            }
            catch { }
            try
            {
                var attribute = (AssemblyInformationalVersionAttribute)Attribute.GetCustomAttribute(
                    Assembly.GetExecutingAssembly(), typeof(AssemblyInformationalVersionAttribute));
                if (attribute != null && !string.IsNullOrWhiteSpace(attribute.InformationalVersion))
                    return attribute.InformationalVersion.Trim();
            }
            catch { }
            return "0.0.0";
        }

        internal static string VersionNumber()
        {
            var match = Regex.Match(CurrentVersion(), @"^(\d+\.\d+\.\d+)");
            return match.Success ? match.Groups[1].Value : CurrentVersion();
        }

        internal static string BuildTag()
        {
            var match = Regex.Match(CurrentVersion(), @"^\d+\.\d+\.\d+(?:[- ]?([0-9A-Za-z.-]+))?$");
            if (!match.Success || string.IsNullOrWhiteSpace(match.Groups[1].Value)) return "";
            string tag = match.Groups[1].Value;
            if (string.Equals(tag, "alpha", StringComparison.OrdinalIgnoreCase)) return "Alpha";
            if (string.Equals(tag, "beta", StringComparison.OrdinalIgnoreCase)) return "Beta";
            return tag;
        }

        private static ParsedVersion ParseVersion(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var m = Regex.Match(text.Trim(), @"^[vV]?(\d+)\.(\d+)\.(\d+)(?:[- ]?([0-9A-Za-z.-]+))?$");
            if (!m.Success) return null;
            int major, minor, patch;
            if (!int.TryParse(m.Groups[1].Value, out major) || !int.TryParse(m.Groups[2].Value, out minor)
                || !int.TryParse(m.Groups[3].Value, out patch)) return null;
            string pre = m.Groups[4].Value.Trim();
            if (string.Equals(pre, "Alpha", StringComparison.OrdinalIgnoreCase)) pre = "alpha";
            if (string.Equals(pre, "Beta", StringComparison.OrdinalIgnoreCase)) pre = "beta";
            return new ParsedVersion { Major = major, Minor = minor, Patch = patch,
                Pre = string.IsNullOrEmpty(pre) ? null : pre.Split(new[] { '.' }, StringSplitOptions.RemoveEmptyEntries) };
        }

        private static int Compare(ParsedVersion left, ParsedVersion right)
        {
            if (left == null) return right == null ? 0 : -1;
            if (right == null) return 1;
            int n = left.Major.CompareTo(right.Major); if (n != 0) return n;
            n = left.Minor.CompareTo(right.Minor); if (n != 0) return n;
            n = left.Patch.CompareTo(right.Patch); if (n != 0) return n;
            if (left.Pre == null) return right.Pre == null ? 0 : 1;
            if (right.Pre == null) return -1;
            int count = Math.Max(left.Pre.Length, right.Pre.Length);
            for (int i = 0; i < count; i++)
            {
                if (i >= left.Pre.Length) return -1;
                if (i >= right.Pre.Length) return 1;
                int a, b;
                bool an = int.TryParse(left.Pre[i], out a), bn = int.TryParse(right.Pre[i], out b);
                if (an && bn) n = a.CompareTo(b);
                else if (an != bn) n = an ? -1 : 1;
                else n = string.Compare(left.Pre[i], right.Pre[i], StringComparison.OrdinalIgnoreCase);
                if (n != 0) return n;
            }
            return 0;
        }
    }
}
