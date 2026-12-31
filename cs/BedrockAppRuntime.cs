using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;

namespace Pel
{
    internal static partial class BedrockGame
    {
        internal const string RuntimeRepairFailed = "Windows App Runtime 1.8（x64）修复失败：";
        private const string RuntimeComponent = "Windows App Runtime 1.8（x64）";
        private const string RuntimeInstallArgs =
            "install --id Microsoft.WindowsAppRuntime.1.8 --exact --source winget --architecture x64";

        // Check the current user's registered framework, not the SDK, an x86
        // sibling, or a package staged for a different account.
        private const string RuntimeQueryScript = @"
$ErrorActionPreference = 'Stop'
$runtime = Get-AppxPackage -Name Microsoft.WindowsAppRuntime.1.8 -PackageTypeFilter Framework |
  Where-Object { $_.PackageFamilyName -eq 'Microsoft.WindowsAppRuntime.1.8_8wekyb3d8bbwe' -and
    $_.Architecture -in 'X64','Neutral' -and $_.Status -eq 'Ok' } |
  Sort-Object { [version]$_.Version } -Descending | Select-Object -First 1
if ($runtime) { Write-Output ('RUNTIME=' + $runtime.Version) } else { Write-Output 'RUNTIME=missing' }
";

        private static Version QueryAppRuntime(CancellationToken ct)
        {
            var result = RunPowerShell(RuntimeQueryScript, 30000, null, null, ct);
            ct.ThrowIfCancellationRequested();
            var value = Regex.Match(result.Output, @"(?m)^RUNTIME=(missing|[0-9]+(?:\.[0-9]+){3})\r?$").Groups[1].Value;
            if (result.ExitCode == 0 && value == "missing") return null;
            if (result.ExitCode == 0 && Version.TryParse(value, out var installed)) return installed;
            throw new IOException("无法读取当前用户的 Windows 应用包信息，未能确认运行库状态。");
        }

        // Only the locally recorded failure determines the dependency. Never use
        // a package name, installer URL, command line or version from the WebView.
        internal static Version ResolveRuntimeRepair(Dictionary<string, object> request)
        {
            var item = TaskHistory.FindBedrockFailure(request);
            var minimum = object.Equals(Json.Pick(item, "kind"), "bedrock")
                ? BedrockDeploymentDiagnostics.AppRuntimeMinimum(Json.Str(Json.Pick(item, "error"))) : null;
            if (minimum == null) throw new InvalidOperationException("找不到对应的运行库缺失记录，请重新开始基岩版安装。");
            return minimum;
        }

        internal static void EnsureAppRuntime(Version minimum, Action<InstallProgress> report, CancellationToken ct)
        {
            try
            {
                EnsureRuntimeVersion(minimum, report, ct, () => QueryAppRuntime(ct), () =>
                {
                    var winget = WingetPath();
                    if (winget == null) throw new IOException("本机没有可用的 WinGet。");
                    return RunWingetInstaller(winget, RuntimeInstallArgs, RuntimeComponent, report, ct);
                });
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                ct.ThrowIfCancellationRequested();
                throw new IOException(RuntimeRepairFailed + BedrockDeploymentDiagnostics.Clean(ex.Message)
                    + " 请从微软官网下载 1.8 版 x64 运行时安装程序，完成后重试。", ex);
            }
        }

        private static void EnsureRuntimeVersion(Version minimum, Action<InstallProgress> report, CancellationToken ct,
            Func<Version> query, Func<int?> install)
        {
            ct.ThrowIfCancellationRequested();
            report?.Invoke(new InstallProgress { Phase = "检查 " + RuntimeComponent });
            var current = query();
            ct.ThrowIfCancellationRequested();
            if (current != null && current >= minimum) return;

            report?.Invoke(new InstallProgress { Phase = "安装 " + RuntimeComponent + " · 等待 WinGet" });
            ct.ThrowIfCancellationRequested();
            int? code = install();
            ct.ThrowIfCancellationRequested();
            report?.Invoke(new InstallProgress { Phase = "验证 " + RuntimeComponent });
            var actual = query();
            ct.ThrowIfCancellationRequested();
            if (code == 0 && (actual == null || actual < minimum))
            {
                // The installer can exit just before AppX publishes the registration.
                // Only retry the read, never launch a second installer.
                report?.Invoke(new InstallProgress { Phase = "等待 Windows 注册 " + RuntimeComponent });
                if (ct.WaitHandle.WaitOne(2000)) ct.ThrowIfCancellationRequested();
                actual = query();
                ct.ThrowIfCancellationRequested();
            }
            if (actual != null && actual >= minimum) return;
            string status = code.HasValue ? "WinGet 退出码 0x" + code.Value.ToString("X8") : "WinGet 等待超时（15 分钟）";
            throw new IOException("需要框架版本 " + minimum + " 或更高版本，" +
                (actual == null ? "当前用户未注册该框架" : "当前版本为 " + actual) + "（" + status + "）。");
        }
    }
}
