using System;
using System.IO;
using System.Text.RegularExpressions;

namespace Pel
{
    // One current-user AppX snapshot. A failed query is NOT the same as a
    // successful query that returned no main package.
    internal sealed class BedrockRegistration
    {
        internal string Installed { get; private set; } = "";
        internal string FullName { get; private set; } = "";
        internal string Location { get; private set; } = "";
        internal string Gaming { get; private set; } = "";
        internal bool GamingNeedsRepair { get; private set; }
        internal string Problem { get; private set; } = "无法确认当前用户的基岩版安装状态，请刷新游戏列表后重试。";
        private string GamingProblem = "Windows 未返回 Gaming Services 的查询结果。";
        private readonly DateTime checkedAt = DateTime.UtcNow;
        internal bool IsFresh => (DateTime.UtcNow - checkedAt).TotalSeconds < 10;

        internal static BedrockRegistration Parse(string output, int exitCode)
        {
            var state = new BedrockRegistration();
            if (exitCode != 0) return state;
            string version = "", fullName = "", location = "", status = "";
            foreach (var raw in (output ?? "").Split('\n'))
            {
                var line = raw.Trim();
                if (line.StartsWith("MC=", StringComparison.Ordinal)) version = line.Substring(3).Trim();
                else if (line.StartsWith("MF=", StringComparison.Ordinal)) fullName = line.Substring(3).Trim();
                else if (line.StartsWith("IL=", StringComparison.Ordinal)) location = line.Substring(3).Trim();
                else if (line.StartsWith("MCS=", StringComparison.Ordinal)) status = line.Substring(4).Trim();
                else if (line.StartsWith("GS=", StringComparison.Ordinal))
                {
                    state.Gaming = line.Substring(3).Trim();
                    state.GamingProblem = "";
                }
                else if (line == "GS_ACCESS_DENIED")
                    state.GamingProblem = "Windows 拒绝了应用包查询（0x80070005），请从普通桌面环境启动 PEL。";
                else if (line == "GS_UNHEALTHY") state.GamingNeedsRepair = true;
            }
            if (status == "missing" && version == "" && fullName == "") state.Problem = "";
            else if (status == "ok" || status == "unhealthy")
            {
                state.Problem = "Windows 检测到基岩版，但应用包标识或注册状态异常。请先在开始菜单核对游戏，备份世界后再考虑修复。";
                if (TryVersion(version, out _) && Regex.IsMatch(fullName,
                    @"\AMicrosoft\.MinecraftUWP_" + Regex.Escape(version) + @"_(?:x64|x86|arm64|arm|neutral)__8wekyb3d8bbwe\z",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                {
                    state.Installed = version;
                    state.FullName = fullName;
                    state.Location = location;
                    if (status == "ok") state.Problem = "";
                }
            }
            return state;
        }

        internal void RequireGamingStatus()
        {
            if (GamingProblem.Length != 0) throw new IOException("无法确认 Gaming Services 状态：" + GamingProblem);
        }

        internal void RequireHealthyGaming()
        {
            RequireGamingStatus();
            if (GamingNeedsRepair || Gaming.Length == 0)
                throw new IOException("Gaming Services 缺失或注册不完整。请在 Xbox 应用的「支持」中运行游戏服务修复工具，重启后再试。");
        }

        internal static bool TryVersion(string value, out Version version)
        {
            version = null;
            return Regex.IsMatch(value ?? "", @"\A[0-9]{1,5}(?:\.[0-9]{1,5}){3}\z") &&
                Version.TryParse(value, out version) && version.Major <= ushort.MaxValue &&
                version.Minor <= ushort.MaxValue && version.Build <= ushort.MaxValue && version.Revision <= ushort.MaxValue;
        }
    }
}
