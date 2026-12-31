using System;
using System.Security.Principal;
using Microsoft.Web.WebView2.Core;

namespace Pel
{
    // Startup recovery is bounded: normal profile, then isolated fresh profiles while preserving Chromium's sandbox.
    internal static class WebViewStartupPolicy
    {
        internal static bool HasHResult(Exception error, int code)
        {
            for (var current = error; current != null; current = current.InnerException)
                if (current.HResult == code) return true;
            return false;
        }

        internal static bool ShouldRetry(Exception error, int attempt)
        {
            if (attempt < 0 || attempt >= 2) return false;
            bool disconnected = HasHResult(error, unchecked((int)0x80010108));
            return disconnected || (attempt == 0 && HasHResult(error, unchecked((int)0x800700AA)));
        }

        internal static bool ShouldRetry(Exception error, int attempt, bool canUseFreshProfile)
        {
            return canUseFreshProfile && ShouldRetry(error, attempt);
        }

        internal static bool IsAdministratorSession()
        {
            using (var identity = WindowsIdentity.GetCurrent())
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }

        internal static bool IsElevatedControllerDisconnect(Exception error, bool administrator, bool creatingController)
        {
            return administrator && creatingController && HasHResult(error, unchecked((int)0x80010108));
        }

        internal static bool ShouldRetry(Exception error, int attempt, bool canUseFreshProfile, bool administrator, bool creatingController, bool gpuDisabled)
        {
            return IsElevatedControllerDisconnect(error, administrator, creatingController)
                ? canUseFreshProfile && attempt == 0 && !gpuDisabled
                : ShouldRetry(error, attempt, canUseFreshProfile);
        }

        internal static string ControllerDisconnectHelp(bool administrator)
        {
            return ControllerDisconnectHelp(administrator ? "提升的普通管理员" : "标准用户", administrator);
        }

        /// <summary>
        /// 已提权但完整性被 EXE 标签压低时的定点说明。Windows 用“令牌级别”和
        /// “映像文件完整性标签”中较低的一个启动进程；给启动器 EXE 打中等完整性
        /// 标签会把管理员令牌压到中等完整性，WebView2 在该组合下创建浏览器进程
        /// 会失败（0x80070005 E_ACCESSDENIED / 0x80010108 RPC_E_DISCONNECTED），
        /// 与 Runtime、UDF、杀毒软件都无关。空字符串表示本次会话没有该问题。
        /// </summary>
        internal static string IntegrityCapHelp(WebViewAccount account)
        {
            if (account == null || !account.IntegrityCapped) return "";
            return "\n\n已定位到本机原因：启动器持有管理员令牌，但进程完整性被 EXE 的完整性标签压到了 "
                + account.IntegrityLevel + "。Windows 启动进程时取“令牌级别”和“EXE 标签”中较低的一个，"
                + "管理员令牌因此在中等完整性下运行；WebView2 无法在该组合下创建浏览器进程"
                + "（0x80070005 E_ACCESSDENIED 或 0x80010108 RPC_E_DISCONNECTED）。"
                + "这不是 WebView2 Runtime 损坏、UDF 权限或杀毒软件拦截。"
                + "处置：把启动器文件复制到另一个文件夹后运行（复制出的副本不会继承完整性标签），"
                + "或使用未设置完整性标签的启动器重新生成发布包；以管理员身份运行不能解决该问题。";
        }

        /// <summary>
        /// 按现场账户类型给出可执行建议。四种现场的差别决定了排查方向：
        /// 内置 Administrator / 提权管理员更可能是「UDF 与普通会话共用」或安全软件拦截子进程；
        /// 标准用户更可能是 UDF 写入权限、文件夹重定向或安全软件。
        /// </summary>
        internal static string ControllerDisconnectHelp(string accountKind, bool administrator)
        {
            string shared = "若这台电脑曾经以管理员身份开过 PEL，先彻底退出（任务管理器里确认没有残留的 msedgewebview2.exe），"
                + "再用普通权限启动一次；普通会话与提权会话不会共用同一个用户数据目录。";
            if (administrator)
                return "当前会话：" + accountKind + "。WebView2 控件仍无法启动。"
                    + shared
                    + "随后用独立 WebView2 测试程序（WebView2Probe）在同一会话复测，查看 综合日志 launcher-日期.log 里同一次的 "
                    + "UDF 属主/锁文件/Crashpad/进程快照，以及事件查看器在报错时间是否记录了 msedgewebview2.exe 崩溃或被拦截。"
                    + "无需关闭 UAC、安全软件或 WebView2 沙箱。";
            return "当前会话：" + accountKind + "。WebView2 在创建界面时断开连接。"
                + shared
                + "并检查 Windows 事件查看器中同一时间的 WebView2 崩溃或进程拦截记录；也可用 PEL 的独立 WebView2 测试程序确认是否为系统运行环境问题。";
        }

        internal static CoreWebView2EnvironmentOptions Options(bool disableGpu)
        {
            // Never force --disable-gpu-compositing on Windows 11. With this
            // borderless WinForms host, WebView2's software composition path can
            // stop presenting its surface after a resize or minimize/restore:
            // the form background remains visible while PrintWindow still sees
            // the page. WebView2's DirectComposition presenter needs the normal
            // GPU path; --disable-gpu remains available as a bounded
            // rendering diagnostic or elevated-startup recovery.
            var arguments = new System.Collections.Generic.List<string>();
            if (disableGpu) arguments.Add("--disable-gpu");
            return new CoreWebView2EnvironmentOptions { AdditionalBrowserArguments = string.Join(" ", arguments) };
        }
    }
}
