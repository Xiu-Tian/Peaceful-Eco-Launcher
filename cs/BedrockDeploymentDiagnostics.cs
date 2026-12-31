using System;
using System.Collections.Generic;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Pel
{
    // ERROR_INSTALL_FAILED and ERROR_INSTALL_REGISTRATION_FAILURE alone do not
    // identify the cause. Keep the outer and inner HRESULTs separate.
    // Read the related event only when the user selects a failure in task history.
    internal static class BedrockDeploymentDiagnostics
    {
        private const string Channel = "Microsoft-Windows-AppXDeploymentServer/Operational";
        private const string PackagingChannel = "Microsoft-Windows-AppxPackaging/Operational";
        private static string DeploymentCode(string text) =>
            Regex.Match(text ?? "", @"(?i)(?<![0-9a-f])0x80073CF[0369B](?![0-9a-f])").Value;

        internal static bool IsInstallFailure(string text) => DeploymentCode(text).Length > 0;

        // Only the outer HRESULT from the deployment protocol can trigger a
        // reconciliation. A nested code in free-form detail is diagnostic only.
        internal static bool IsAlreadyInstalled(string text) =>
            Regex.IsMatch(text ?? "", @"(?i)^\s*(?:基岩版安装失败[：:]\s*)?0x80073CFB(?![0-9a-f])");

        // Only trust the outer/extended pair emitted by the deployment worker.
        // A code mentioned later in a localized Windows message is not sufficient.
        internal static string StageableOpenCode(string text)
        {
            var pair = Regex.Match(text ?? "",
                @"(?i)^\s*(?:基岩版安装失败[：:]\s*)?(?:系统报告部署数据无效[：:]\s*)?0x80073CF0\s*/\s*0x(8007000[3D])(?=\s|$)");
            if (!pair.Success) return null;
            // Windows often repeats the extended code in GetManifestReader's
            // localized message. A *different* code must veto automatic recovery.
            string inner = "0x" + pair.Groups[1].Value.ToUpperInvariant();
            foreach (Match code in Regex.Matches(text, @"(?i)(?<![0-9a-f])0x[0-9a-f]{8}(?![0-9a-f])"))
                if (!code.Value.Equals("0x80073CF0", StringComparison.OrdinalIgnoreCase) &&
                    !code.Value.Equals(inner, StringComparison.OrdinalIgnoreCase)) return null;
            return inner;
        }

        internal static bool CanStageOnOpenFailure(string text) => StageableOpenCode(text) != null;

        // CF3 can also mean a package conflict. Only the named x64 framework
        // requirement authorizes a repair; never infer it from the game version.
        internal static Version AppRuntimeMinimum(string error)
        {
            if (!string.Equals(DeploymentCode(error), "0x80073CF3", StringComparison.OrdinalIgnoreCase) ||
                error.StartsWith(BedrockGame.RuntimeRepairFailed, StringComparison.Ordinal)) return null;
            var match = Regex.Match(error,
                @"(?:框架|\bframework)\s*[:：]?\s*[""'“”‘’]?\s*Microsoft\.WindowsAppRuntime\.1\.8(?![a-z0-9_.-])" +
                @"(?:(?!Microsoft\.).){0,256}?(?<![a-z0-9_])x64(?![a-z0-9_])[^""“”]{0,90}?" +
                @"(?:最低版本(?:为|是)?|minimum version(?: of)?)\s*[:：]?\s*(?<min>[0-9]{1,5}(?:\.[0-9]{1,5}){3})(?![0-9]|\.[0-9])",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);
            if (!match.Success || !Version.TryParse(match.Groups["min"].Value, out var min) ||
                min.Major == 0 || Math.Max(Math.Max(min.Major, min.Minor), Math.Max(min.Build, min.Revision)) > ushort.MaxValue)
                return null;
            return min;
        }

        // A nested HRESULT or an unrelated task is not authorization to retry.
        // Older launchers prepended an extra description for invalid data.
        internal static bool CanRetryDeployment(Dictionary<string, object> item)
        {
            if (!object.Equals(Json.Pick(item, "kind"), "bedrock") || !object.Equals(Json.Pick(item, "state"), "error")
                || object.Equals(Json.Pick(item, "bedrockRetryAttempted"), true)) return false;
            string error = Json.Str(Json.Pick(item, "error"), "");
            return Regex.IsMatch(error, @"(?i)^\s*(?:基岩版安装失败[：:]\s*)?(?:系统报告部署数据无效[：:]\s*)?0x80073CF[069](?![0-9a-f])")
                && !Regex.IsMatch(error, @"(?i)(?<![0-9a-f])0x(?:800B01[0-9a-f]{2}|80096010|80073D06|80073D02|80070020)(?![0-9a-f])");
        }

        // Compute this for old history rows too. Do not persist or trust UI hints.
        internal static void AddRepairInfo(Dictionary<string, object> item)
        {
            item.Remove("appRuntimeMinimum");
            item.Remove("appRuntimeManual");
            item.Remove("canRetryDeployment");
            item.Remove("bedrockLocalCopyFailed");
            if (!object.Equals(Json.Pick(item, "kind"), "bedrock") || !object.Equals(Json.Pick(item, "state"), "error")) return;
            if (CanRetryDeployment(item)) item["canRetryDeployment"] = true;
            string error = Json.Str(Json.Pick(item, "error"), "");
            if (object.Equals(Json.Pick(item, "bedrockRetryAttempted"), true) && CanStageOnOpenFailure(error))
                item["bedrockLocalCopyFailed"] = true;
            var minimum = AppRuntimeMinimum(error);
            if (minimum != null) item["appRuntimeMinimum"] = minimum.ToString();
            if (error.StartsWith(BedrockGame.RuntimeRepairFailed, StringComparison.Ordinal)) item["appRuntimeManual"] = true;
        }

        // 0x80070002 alone can also mean the package, a volume or another file
        // was missing. Never tell a user to fix the splash image on that basis.
        private static bool MissingSplash(string text) =>
            Regex.IsMatch(text, @"(?i)(?<![0-9a-f])0x80070002(?![0-9a-f])") &&
            Regex.IsMatch(text, @"(?i)(?<![a-z0-9_.-])MCSplashScreen\.png(?![a-z0-9_-]|\.[a-z0-9])");

        internal static string Clean(string text, int maxLength = 1000)
        {
            string safe = WebViewDiagnostics.SafeText(text ?? "") ?? "";
            safe = Regex.Replace(safe, @"(?i)\bS-1-\d+(?:-\d+){2,}\b|(?:https?|file)://\S+", "[已隐藏]");
            safe = Regex.Replace(safe, @"\s+", " ").Trim();
            return safe.Length > maxLength ? safe.Substring(0, maxLength) + "…" : safe;
        }

        internal sealed class Failure
        {
            internal Guid Activity;
            internal string Package;
            internal string Code;
            internal string Summary;
            internal bool SplashEvent;
            internal bool PackagingEvent;
        }

        private static bool MinecraftPackage(string name) =>
            (name ?? "").StartsWith(BedrockGame.PackageName + "_", StringComparison.OrdinalIgnoreCase)
            && name.EndsWith("_8wekyb3d8bbwe", StringComparison.OrdinalIgnoreCase);

        // DeploymentServer 404: SummaryError, PackageFullName, ErrorCode.
        // 5043: Filename, Line, Column, ErrorCode, PackageName, ImagePath.
        // Keep only the known image signature, never a raw path from event 5043.
        private static Failure ParseFailure(int eventId, Guid activity, object[] fields)
        {
            bool splash = eventId == 5043;
            if ((!splash && eventId != 404) || fields.Length < (splash ? 6 : 3)) return null;
            string package = Convert.ToString(fields[splash ? 4 : 1]);
            object raw = fields[splash ? 3 : 2];
            string code = raw is int || raw is uint || raw is long
                ? "0x" + unchecked((uint)Convert.ToInt64(raw)).ToString("X8")
                : Convert.ToString(raw, CultureInfo.InvariantCulture);
            if (splash && (activity == Guid.Empty || !MinecraftPackage(package)
                || !string.Equals(code, "0x80070002", StringComparison.OrdinalIgnoreCase)
                || !Regex.IsMatch(Convert.ToString(fields[5]), @"(?i)(?:^|[\\/])MCSplashScreen\.png$"))) return null;
            return new Failure { Activity = activity, Package = package, Code = code,
                SplashEvent = splash, Summary = splash ? "" : Convert.ToString(fields[0]) };
        }

        private static IEnumerable<Failure> ReadFailures(long start, long end)
        {
            string Stamp(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms)
                .UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
            string from = Stamp(Math.Max(start, end - 30000));
            string until = Stamp(end + 1000);
            var query = new EventLogQuery(Channel, PathType.LogName,
                "*[System[(EventID=404 or EventID=5043) and TimeCreated[@SystemTime >= '" + from + "' and @SystemTime <= '" + until + "']]]")
                { ReverseDirection = true };
            using (var reader = new EventLogReader(query))
            {
                for (int i = 0; i < 64; i++)
                using (var record = reader.ReadEvent(TimeSpan.FromMilliseconds(500)))
                {
                    if (record == null) yield break;
                    var failure = ParseFailure(record.Id, record.ActivityId ?? Guid.Empty,
                        record.Properties.Take(record.Id == 5043 ? 6 : 3).Select(p => p.Value).ToArray());
                    if (failure != null) yield return failure;
                }
            }
        }

        private static Failure Match(IEnumerable<Failure> events, Guid activity, string deploymentCode)
        {
            Failure match = null;
            foreach (var e in events)
            {
                if (e.SplashEvent || e.PackagingEvent) continue;
                bool minecraft = MinecraftPackage(e.Package);
                if (activity != Guid.Empty)
                {
                    if (e.Activity == activity && (minecraft || string.IsNullOrEmpty(e.Package))) return e;
                    continue;
                }
                // Older PEL builds lost the ActivityId. Only suggest an event if
                // package, error and time agree and there is a single candidate.
                if (!minecraft || !string.Equals(e.Code, deploymentCode, StringComparison.OrdinalIgnoreCase)) continue;
                if (match != null) return null;
                match = e;
            }
            return match;
        }

        internal static Guid Activity(string error)
        {
            Guid.TryParse(Regex.Match(error ?? "", @"(?i)\bActivityId[=: ]+\{?([0-9a-f-]{36})").Groups[1].Value, out var activity);
            return activity;
        }

        // AppxPackagingOM often knows why CF0 occurred before the package had a
        // registered name. Only take a numeric errorCode, never filenames, account
        // names, certificate subjects, manifest text or other events in the log.
        private static Failure PackagingFailure(Guid expected, Guid actual, object code)
        {
            if (expected == Guid.Empty || expected != actual || !(code is int || code is uint)) return null;
            var value = unchecked((uint)Convert.ToInt64(code));
            if (value < 0x80000000u) return null;
            return new Failure { Activity = actual, PackagingEvent = true, Code = "0x" + value.ToString("X8") };
        }

        private static List<Failure> ReadPackagingFailures(string error)
        {
            var results = new List<Failure>();
            var id = Activity(error);
            if (id == Guid.Empty || !string.Equals(DeploymentCode(error), "0x80073CF0", StringComparison.OrdinalIgnoreCase))
                return results;
            try
            {
                var query = new EventLogQuery(PackagingChannel, PathType.LogName,
                    "*[System[(Level=2 or Level=3) and Correlation[@ActivityID='" + id.ToString("B").ToUpperInvariant() + "']]]")
                    { ReverseDirection = true };
                using (var reader = new EventLogReader(query))
                {
                    for (int i = 0; i < 12; i++)
                    using (var record = reader.ReadEvent(TimeSpan.FromMilliseconds(250)))
                    {
                        if (record == null) break;
                        var item = PackagingFailure(id, record.ActivityId ?? Guid.Empty, record.Properties.FirstOrDefault()?.Value);
                        if (item != null) results.Add(item);
                    }
                }
            }
            catch (Exception) { /* Optional channel; retain the original deployment evidence. */ }
            return results;
        }

        private static string Advice(string codes, bool missingSplash)
        {
            bool Has(string code) => codes.IndexOf(code, StringComparison.OrdinalIgnoreCase) >= 0;
            if (missingSplash)
                return "Windows 安装基岩版时找不到启动图 MCSplashScreen.png。兼容重试时可勾选更新 Gaming Services。若仍失败，请使用 Xbox 应用中的「支持 → 游戏服务修复工具」。不要手动补图或修改 WindowsApps 权限。";
            if (Has("0x80073CF4") || Has("0x80070070")) return "空间不足，请检查安装盘和系统盘的剩余空间。";
            if (Has("0x80073D0D")) return "Windows 暂时无法使用这个安装盘。请连接原来的磁盘，或更改安装位置。";
            if (Has("0x80073D0E")) return "Windows 检测到安装盘可能损坏。请先备份重要文件，再检查磁盘或换个盘安装。";
            if (Has("0x80073D13")) return "这个盘的格式不支持安装游戏。请在「安装位置」选另一个盘。";
            if (Has("0x80073D02") || Has("0x80070020")) return "文件正在使用中。请退出游戏，等待其他安装或更新完成后再重试。";
            if (Has("0x80073D06")) return "系统已安装更新的版本，请刷新基岩版页面核对版本。";
            if (Has("0x80073CFB")) return "Windows 阻止了重复安装。请从开始菜单打开 Minecraft for Windows 核对版本，再刷新 PEL 游戏列表。如果无法启动，请先备份世界，不要直接卸载、重置或删除 WindowsApps 文件。";
            if (Has("0x800B0100") || Has("0x800B0109") || Has("0x80096010"))
                return "Windows 无法验证安装包签名。请通过 Microsoft Store 安装，不要关闭签名验证。";
            if (Has("0x80070005")) return "Windows 拒绝访问。请检查系统的应用安装限制，不要手动改动 WindowsApps 权限。";
            if (Has("0x80073CF0") && Has("0x80070003"))
                return "Windows 找不到安装所需的路径。请确认安装盘已连接。如果有「兼容重试」按钮，可以点它再试。首次安装也可以在「安装位置」选系统盘。";
            if (Has("0x80073CF0")) return Has("0x8007000D")
                ? "Windows 读不出安装包里的数据，不一定是文件损坏。请先检查 Xbox 游戏服务（Gaming Services），再试一次。"
                : "Windows 打不开基岩版安装包。请确认能打开游戏文件夹，再试一次。";
            if (Has("0x80073CF3")) return "安装所需的组件可能缺失，或与已安装的版本冲突。请查看「错误详情」里提到的组件。";
            if (Has("0x80073CF6")) return Has("0x80070002")
                ? "Windows 安装基岩版时找不到所需文件。请查看错误详情中的文件名，尝试通过 Microsoft Store 安装或更新基岩版。"
                : "Windows 没能完成安装。请查看「错误详情」。如果仍然装不上，请复制诊断码并发送反馈。";
            return "Windows 没有说明安装失败的具体原因。请检查系统盘和安装盘的剩余空间，也可以在「安装位置」恢复默认设置或换个盘。";
        }

        internal static object Inspect(Dictionary<string, object> request)
        {
            var item = TaskHistory.FindBedrockFailure(request);
            if (item == null) throw new InvalidOperationException("找不到对应的失败记录，请刷新下载历史。");
            long start = Json.Long(Json.Pick(item, "startedAt")), end = Json.Long(Json.Pick(item, "endedAt"));
            var events = ReadPackagingFailures(Json.Str(Json.Pick(item, "error")));
            return BuildReport(item, events.Concat(ReadFailures(start, end)));
        }

        internal static object BuildReport(Dictionary<string, object> item, IEnumerable<Failure> events)
        {
            string error = Json.Str(Json.Pick(item, "error"), "");
            long end = Json.Long(Json.Pick(item, "endedAt"));
            Guid activity = Activity(error);
            Failure match = null, splash = null;
            string source = "没有找到能唯一匹配这次安装的 Windows 部署事件。";
            var packaging = new List<string>();
            try
            {
                var candidates = new List<Failure>();
                foreach (var entry in events)
                {
                    if (!entry.PackagingEvent) candidates.Add(entry);
                    else if (activity != Guid.Empty && entry.Activity == activity) packaging.Add(entry.Code);
                }
                bool knownActivity = activity != Guid.Empty;
                match = Match(candidates, activity, DeploymentCode(error));
                if (!knownActivity && match != null) activity = match.Activity;
                // Never attribute another user's splash error based only on time.
                if (activity != Guid.Empty)
                    splash = candidates.Find(e => e.SplashEvent && e.Activity == activity);
                if (match != null || splash != null)
                {
                    string ids = splash == null ? "404" : match == null ? "5043" : "404、5043";
                    source = "Windows 事件 " + ids + (knownActivity ? "（部署 ID 匹配）" : "（按时间、应用和错误码匹配，仅供参考）");
                }
            }
            catch (Exception) { source = "无法读取 Windows 部署日志，以下仅使用 PEL 记录。"; }
            if (packaging.Count > 0)
                source = (match == null && splash == null ? "" : source + "；") + "AppxPackagingOM（部署 ID 匹配）";

            string summary = Clean(match?.Summary);
            bool reportedSplash = MissingSplash(error);
            bool missingSplash = splash != null || reportedSplash || MissingSplash(match?.Code + " " + summary);
            string detail = summary.Length > 0 && !reportedSplash ? summary : Clean(error);
            string codes = string.Join(" / ", Regex.Matches(error + " " + match?.Code + " " + splash?.Code + " " + string.Join(" ", packaging) + " " + summary, @"(?i)(?<![0-9a-f])0x[0-9a-f]{8}(?![0-9a-f])")
                .Cast<Match>().Select(m => "0x" + m.Value.Substring(2).ToUpperInvariant()).Distinct().Take(6));
            string drive = Regex.Match(Json.Str(Json.Pick(item, "destination"), ""), @"^[A-Za-z]:").Value;
            string VersionField(string key) => Regex.Match(Json.Str(Json.Pick(item, key), ""), @"\A[0-9]{1,6}(?:\.[0-9]{1,6}){2,4}\z").Value;
            string version = VersionField("id"), previous = VersionField("bedrockInstalledBefore"), gaming = VersionField("bedrockGamingBefore");
            string report = ("Minecraft 基岩版 " + version).TrimEnd() + " · "
                + DateTimeOffset.FromUnixTimeMilliseconds(end).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
                + (drive.Length == 0 ? "" : " · " + drive)
                + (gaming.Length == 0 ? "" : "\n部署前：" + (previous.Length == 0 ? "未检测到已装版本" : previous) + " · Gaming Services " + gaming)
                + "\n" + codes
                + (missingSplash ? " · MCSplashScreen.png" : "")
                + (activity == Guid.Empty ? "" : "\nActivityId: " + activity) + "\n" + source;
            // The copy action includes identifiers and codes only, not Windows'
            // free-form error text (which can contain file paths or account data).
            var minimum = AppRuntimeMinimum(error);
            string advice = minimum == null ? Advice(codes, missingSplash)
                : "请安装或更新 Windows App Runtime 1.8（x64），所需框架版本不低于 " + minimum + "。";
            bool localCopyFailed = object.Equals(Json.Pick(item, "bedrockRetryAttempted"), true)
                && CanStageOnOpenFailure(error) && !missingSplash && CanStageOnOpenFailure(codes);
            if (localCopyFailed && StageableOpenCode(error) == "0x80070003")
                advice = "使用已校验的本地副本后，Windows 仍找不到所需路径。请确认安装盘在线、安装位置可用。首次安装可改选系统盘，或通过 Microsoft Store 安装。";
            else if (localCopyFailed)
                advice = "Windows 仍无法打开已校验的本地副本。请在 Xbox 应用的「支持」中运行游戏服务修复工具，重启后再试；仍失败请复制诊断信息反馈。";
            return new { report, detail, missingSplash, localCopyFailed, advice };
        }
    }
}
