using System;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace Pel
{
    /// <summary>
    /// 精确的账户/提权/完整性判定。
    ///
    /// 之前只有 <c>WindowsPrincipal.IsInRole(Administrator)</c> 一个布尔值，它把四种现场
    /// 情况压成同一个 true/false：内置 Administrator（SID …-500，默认 AAM 关闭、始终高完整性）、
    /// 通过 UAC 提升的普通管理员、UAC 下未提升的管理员组成员、标准用户。WebView2 的
    /// 失败模式恰好与这个区分有关：同一个 UserDataFolder 不能跨登录会话共享
    /// （见 learn.microsoft.com/microsoft-edge/webview2/concepts/user-data-folder），
    /// 而跨完整性级别共用一个 UDF 时，低完整性一方无法连上高完整性一方的浏览器进程，
    /// 表现就是 CreateAsync/EnsureCoreWebView2Async 抛 RPC 断开。
    /// </summary>
    internal sealed class WebViewAccount
    {
        internal bool Elevated;
        internal bool BuiltInAdministrator;
        internal bool AdminGroupMember;
        internal string IntegrityLevel = "未知";
        /// <summary>令牌完整性级别 RID（4096/8192/12288/16384），-1 表示不可读。</summary>
        internal int IntegrityRid = -1;
        internal uint SessionId;
        internal string UserKey = "";

        /// <summary>
        /// 已提权却低于高完整性：令牌被 EXE 的完整性标签压低了。Windows 用
        /// “令牌级别”和“映像文件标签”中较低的一个启动进程，因此给启动器 EXE 打上
        /// 中等完整性标签，会把管理员令牌压到中等完整性；WebView2 在该组合下无法
        /// 启动浏览器进程（0x80070005 / 0x80010108），这不是 Runtime 或安全软件问题。
        /// </summary>
        internal bool IntegrityCapped
        {
            get { return Elevated && IntegrityRid > 0 && IntegrityRid < 12288; }
        }

        /// <summary>提权会话使用独立 profile 后缀，避免与普通会话争抢同一个 UDF。</summary>
        internal string ProfileScopeSuffix
        {
            get { return Elevated ? "-elev" : ""; }
        }

        internal static WebViewAccount Current()
        {
            var account = new WebViewAccount();
            try
            {
                using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                {
                    var principal = new WindowsPrincipal(identity);
                    account.Elevated = principal.IsInRole(WindowsBuiltInRole.Administrator);
                    account.AdminGroupMember = account.Elevated || InAdministratorsGroup(identity);
                    string sid = identity.User == null ? "" : identity.User.Value;
                    // 内置 Administrator 是各域/本机固定的 …-500 账户：默认关闭 AAM，始终高完整性，
                    // 且常被用于"以管理员身份运行"，是现场最多的一类。
                    account.BuiltInAdministrator = !string.IsNullOrEmpty(sid) && sid.EndsWith("-500", StringComparison.Ordinal);
                    account.UserKey = ShortHash(sid);
                }
            }
            catch { }
            account.IntegrityRid = ReadIntegrityRid();
            account.IntegrityLevel = DescribeIntegrity(account.IntegrityRid);
            account.SessionId = ReadSessionId();
            return account;
        }

        /// <summary>给日志用的固定顺序文本；不含用户名、SID 或路径。</summary>
        internal string Describe()
        {
            return "elevated=" + Elevated
                + ";builtinAdmin=" + BuiltInAdministrator
                + ";adminGroup=" + AdminGroupMember
                + ";integrity=" + IntegrityLevel
                + ";integrityCapped=" + IntegrityCapped
                + ";sessionId=" + SessionId
                + ";userKey=" + (string.IsNullOrEmpty(UserKey) ? "未知" : UserKey);
        }

        /// <summary>按四种现场分类给出人可读标签，便于工单区分。</summary>
        internal string Kind
        {
            get
            {
                // 完整性被标签压低时优先级最高：这是 WebView2 起不来的直接原因。
                if (IntegrityCapped) return "提权管理员（完整性被 EXE 标签限制为" + IntegrityLevel + "）";
                if (BuiltInAdministrator) return "内置 Administrator（高完整性）";
                if (Elevated) return "提升的普通管理员";
                if (AdminGroupMember) return "未提升的管理员组成员";
                return "标准用户";
            }
        }

        private static bool InAdministratorsGroup(WindowsIdentity identity)
        {
            try
            {
                foreach (IdentityReference group in identity.Groups)
                {
                    var sid = group as SecurityIdentifier;
                    if (sid != null && sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid)) return true;
                }
            }
            catch { }
            return false;
        }

        private static string ShortHash(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            try
            {
                using (var sha = System.Security.Cryptography.SHA256.Create())
                {
                    byte[] hash = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(value));
                    var text = new System.Text.StringBuilder(8);
                    for (int i = 0; i < 4; i++) text.Append(hash[i].ToString("x2"));
                    return text.ToString();
                }
            }
            catch { return ""; }
        }

        // ---- 令牌查询 ----

        private const uint TOKEN_QUERY = 0x0008;
        private const int TokenIntegrityLevel = 25;

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(IntPtr token, int infoClass, IntPtr info, int length, out int returned);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool ConvertSidToStringSidW(IntPtr sid, out IntPtr text);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

        private static int ReadIntegrityRid()
        {
            IntPtr token = IntPtr.Zero, buffer = IntPtr.Zero, sidText = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, out token)) return -1;
                int size;
                GetTokenInformation(token, TokenIntegrityLevel, IntPtr.Zero, 0, out size);
                if (size <= 0) return -1;
                buffer = Marshal.AllocHGlobal(size);
                if (!GetTokenInformation(token, TokenIntegrityLevel, buffer, size, out size)) return -1;
                // TOKEN_MANDATORY_LABEL 的首字段是 SID_AND_ATTRIBUTES.Sid。
                IntPtr sid = Marshal.ReadIntPtr(buffer);
                if (sid == IntPtr.Zero || !ConvertSidToStringSidW(sid, out sidText)) return -1;
                string value = Marshal.PtrToStringUni(sidText) ?? "";
                int dash = value.LastIndexOf('-');
                int rid;
                return dash >= 0 && int.TryParse(value.Substring(dash + 1), out rid) ? rid : -1;
            }
            catch { return -1; }
            finally
            {
                if (sidText != IntPtr.Zero) LocalFree(sidText);
                if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
                if (token != IntPtr.Zero) CloseHandle(token);
            }
        }

        private static string DescribeIntegrity(int rid)
        {
            switch (rid)
            {
                case 4096: return "低(4096)";
                case 8192: return "中(8192)";
                case 12288: return "高(12288)";
                case 16384: return "系统(16384)";
                default: return rid > 0 ? "RID=" + rid : "不可读";
            }
        }

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr handle);

        private static uint ReadSessionId()
        {
            uint session;
            try { return ProcessIdToSessionId((uint)System.Diagnostics.Process.GetCurrentProcess().Id, out session) ? session : 0; }
            catch { return 0; }
        }
    }
}
