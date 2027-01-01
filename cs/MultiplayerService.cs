using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Pel
{
    /// <summary>PEL bridge for the bundled Minecraft EasyRelay module.</summary>
    internal static partial class MultiplayerService
    {
        private const string ModuleVersion = MultiplayerModuleBuildInfo.moduleVersion;
        private const string ModuleCacheRevision = MultiplayerModuleBuildInfo.cacheRevision;
        private const string EasyTierVersion = MultiplayerModuleBuildInfo.easyTierVersion;
        private const string DefaultRelay = "tcp://easytier.weiai.org.cn:11010";
        private static bool? powershellNoWindow;
        private static readonly SemaphoreSlim Operation = new SemaphoreSlim(1, 1);
        private static readonly object Lifecycle = new object();
        private static readonly object SessionGate = new object();
        private static volatile bool shuttingDown;
        private static volatile bool moduleInstalling;
        private static Process activeBridge;

        private static void StartBridge(Process process)
        {
            lock (Lifecycle)
            {
                if (shuttingDown) throw new OperationCanceledException("启动器正在退出，联机操作已取消");
                if (!process.Start()) throw new IOException("无法启动联机桥接进程");
                activeBridge = process;
            }
        }

        // Only touch executables in this launcher's private module directory.
        // Matching a process name alone would also kill Astral/other EasyTier apps.
        private static void StopModuleProcesses(string module) => StopModuleProcesses(module, false);

        private static void StopModuleProcesses(string module, bool failIfUnverifiable)
        {
            string bin = Path.GetFullPath(Path.Combine(module, "tools", "easytier-" + EasyTierVersion));
            foreach (string name in new[] { "easytier-core", "easytier-cli" })
            foreach (var process in Process.GetProcessesByName(name))
            using (process)
            {
                try
                {
                    if (process.HasExited) continue;
                    string expected = Path.Combine(bin, name + ".exe");
                    string actual;
                    try { actual = Path.GetFullPath(process.MainModule.FileName); }
                    catch (System.ComponentModel.Win32Exception ex)
                    {
                        if (failIfUnverifiable && !process.HasExited)
                            throw new IOException("无法验证联机进程 PID " + process.Id + " 的文件路径；为避免误关其他软件，未清除房间状态。", ex);
                        continue; // Cannot establish ownership.
                    }
                    if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase)) continue;
                    process.Kill();
                    if (!process.WaitForExit(5000)) throw new IOException("停止 PEL 联机进程超时");
                }
                catch (ArgumentException) { } // Process exited during inspection.
                catch (InvalidOperationException) { }
            }
        }

        internal static void Shutdown()
        {
            lock (Lifecycle)
            {
                if (shuttingDown) return;
                shuttingDown = true;
                try { if (activeBridge != null && !activeBridge.HasExited) activeBridge.Kill(); } catch { }
            }
            bool entered = Operation.Wait(10000);
            try
            {
                EndRoomControl(true);
                StopModuleProcesses(ModuleDirectory());
                string session = Path.Combine(DataDirectory(), "session.json");
                lock (SessionGate) File.Delete(session);
                Geode.Core.Log.Info("[multiplayer] 启动器退出，PEL 联机进程已清理");
            }
            catch (Exception ex) { Geode.Core.Log.Error("[multiplayer] 退出时清理联机进程失败", ex); }
            finally { if (entered) Operation.Release(); }
        }

        internal static object Status()
        {
            // Status must not download or install the optional module as a side effect.
            var result = ReadLocalStatus(DataDirectory());
            if (!IsTrue(result["running"]) && roomNotice != null) result["message"] = roomNotice;
            string module = ModuleDirectory();
            bool installed = IsModuleInstalled(module);
            result["moduleInstalled"] = installed;
            result["moduleInstalling"] = moduleInstalling;
            result["modulePath"] = module;
            if (!installed && !IsTrue(result["running"]))
                result["message"] = "首次联机，请点“下载联机模块”。如果已有模块压缩包，点“导入联机 ZIP”。";
            return result;
        }

        internal static Dictionary<string, object> ReadLocalStatus(string directory)
        {
            // A background promotion may replace the session while the WebView
            // refreshes. Never pin the old file across the atomic commit.
            lock (SessionGate) return ReadStatusSnapshot(directory);
        }

        // A handoff keeps the invite but replaces the local relay process. Never send
        // the room secret (or require the invite) to identify a confirmation.
        private static string SessionId(Dictionary<string, object> session)
        {
            int pid = IntValue(Json.Pick(session, "pid"));
            string started = Json.Str(Json.Pick(session, "processStartedAt"));
            return pid > 0 && !string.IsNullOrWhiteSpace(started) ? pid + ":" + started : "";
        }

        private static Dictionary<string, object> ReadStatusSnapshot(string directory)
        {
            var result = new Dictionary<string, object> { { "ok", true }, { "moduleVersion", ModuleVersion }, { "relay", DefaultRelay } };
            result["players"] = new object[0];
            result["connectionMode"] = "offline";
            string file = Path.Combine(directory, "session.json");
            if (File.Exists(file))
            {
                Dictionary<string, object> session;
                try { session = Json.Obj(Json.Parse(File.ReadAllText(file, Encoding.UTF8))); }
                catch (Exception ex) { throw new IOException("联机会话记录无法读取：" + ex.Message, ex); }
                var room = Json.Obj(Json.Pick(session, "room"));
                if (room != null && room.ContainsKey("relay")) result["relay"] = room["relay"];
                string role = Json.Str(Json.Pick(session, "role"));
                if (role != "host" && role != "join") throw new IOException("联机会话记录无效：缺少房间角色");
                int pid = IntValue(Json.Pick(session, "pid"));
                bool running = false;
                if (pid > 0)
                {
                    try
                    {
                        using (var process = Process.GetProcessById(pid))
                        {
                            string expected = Path.GetFullPath(Json.Str(Json.Pick(session, "corePath")));
                            running = !process.HasExited && string.Equals(Path.GetFullPath(process.MainModule.FileName), expected, StringComparison.OrdinalIgnoreCase);
                        }
                    }
                    catch { } // Exited, inaccessible, or unrelated PID: never claim it is our active room.
                }
                result["role"] = role; result["running"] = running; result["pid"] = pid;
                result["sessionId"] = SessionId(session);
                var invite = Json.Str(Json.Pick(session, "invite"), "");
                result["invite"] = IsShortInvite(invite) ? invite : "";
                result["minecraftPort"] = IntValue(Json.Pick(room, "port"));
                result["serverAddress"] = "127.0.0.1:" + IntValue(Json.Pick(session, "localPort"));
                if (running)
                {
                    try
                    {
                        string routes = QueryRoomRoutes(session);
                        object[] members = ReadMembers(routes,
                            role == "host" ? "10.144.144.1" : Json.Str(Json.Pick(session, "guestIp")),
                            Environment.MachineName, role == "host" ? pid : 0);
                        result["players"] = members;
                        result["members"] = members;
                        result["connectionMode"] = RouteConnectionMode(routes);
                    }
                    catch (Exception ex)
                    {
                        result["connectionMode"] = "unknown";
                        result["playersError"] = "暂时无法读取联机节点信息：" + ex.GetBaseException().Message;
                    }
                }
            }
            NormalizeStatus(result);
            return result;
        }

        internal static object[] ParseRoomMembers(string json, string localIp, string localHostname)
            => ReadMembers(json, localIp, localHostname, 0);

        // Same room-local number as ServeTable. This lets the UI join seats to
        // existing room members without adding hostnames to the table protocol.
        private static int TableNumber(IPAddress address)
        {
            var bytes = address.GetAddressBytes();
            return bytes.Length == 4 && bytes[0] == 10 && bytes[1] == 144 && bytes[2] == 144 &&
                bytes[3] >= 1 && bytes[3] <= 254 ? bytes[3] : 0;
        }

        // EasyTier reports next_hop_lat in ms for the first link only. For a
        // relayed guest use the whole path, never the ping to the public node.
        private static int? MemberLatencyMs(Dictionary<string, object> route, string mode)
        {
            if (mode == "unknown") return null;
            double ms = mode == "p2p" ? Json.Num(Json.Pick(route, "next_hop_lat")) : 0;
            if (!(ms > 0)) ms = Json.Num(Json.Pick(route, "path_latency_lat_first"));
            if (!(ms > 0)) ms = Json.Num(Json.Pick(route, "path_latency"));
            if (!(ms > 0 && ms <= int.MaxValue)) return null;
            return Math.Max(1, (int)Math.Round(ms, MidpointRounding.AwayFromZero));
        }

        private static object[] ReadMembers(string json, string localIp, string localHostname, int hostPid)
        {
            var members = new List<object>(); var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            System.Net.IPAddress localAddress;
            if (System.Net.IPAddress.TryParse(localIp, out localAddress))
            {
                string normalizedLocalIp = localAddress.ToString();
                seen.Add(normalizedLocalIp);
                members.Add(new Dictionary<string, object> {
                    { "hostname", string.IsNullOrWhiteSpace(localHostname) ? "本机" : localHostname },
                    { "tableNumber", TableNumber(localAddress) },
                    { "connectionMode", "local" }, { "isSelf", true },
                    { "isHost", normalizedLocalIp == "10.144.144.1" }
                });
            }
            foreach (var raw in Json.Arr(Json.Parse(json)))
            {
                var route = Json.Obj(raw);
                string ip = Json.Str(Json.Pick(route, "ipv4"), "").Split('/')[0];
                System.Net.IPAddress address;
                if (!System.Net.IPAddress.TryParse(ip, out address)) continue;
                // Only remote nodes in this room's virtual subnet, including relayed routes.
                int tableNumber = TableNumber(address);
                ip = address.ToString();
                if (tableNumber == 0 || !seen.Add(ip)) continue;
                string hostname = Json.Str(Json.Pick(route, "hostname"));
                string nextHop = Json.Str(Json.Pick(route, "next_hop_ipv4"));
                string mode = string.Equals(nextHop, "DIRECT", StringComparison.OrdinalIgnoreCase) ? "p2p"
                    : string.IsNullOrWhiteSpace(nextHop) || string.Equals(Json.Str(Json.Pick(route, "next_hop_hostname")), "Local", StringComparison.OrdinalIgnoreCase) ? "unknown" : "relay";
                members.Add(new Dictionary<string, object> {
                    { "hostname", string.IsNullOrWhiteSpace(hostname) ? "未知主机" : hostname },
                    { "tableNumber", tableNumber },
                    { "connectionMode", mode }, { "isSelf", false }, { "isHost", ip == "10.144.144.1" },
                    { "latencyMs", MemberLatencyMs(route, mode) },
                    { "transferId", TransferId(hostPid, ip) }
                });
            }
            return members.ToArray();
        }
        internal static string RouteConnectionMode(string json)
        {
            bool direct = false, relay = false;
            foreach (var raw in Json.Arr(Json.Parse(json)))
            {
                var route = Json.Obj(raw); string ip = Json.Str(Json.Pick(route, "ipv4"), "").Split('/')[0];
                System.Net.IPAddress address;
                if (!System.Net.IPAddress.TryParse(ip, out address)) continue;
                var bytes = address.GetAddressBytes();
                if (bytes.Length != 4 || bytes[0] != 10 || bytes[1] != 144 || bytes[2] != 144 || bytes[3] < 1 || bytes[3] > 254) continue;
                if (Json.Str(Json.Pick(route, "next_hop_hostname")) == "Local") continue;
                if (Json.Str(Json.Pick(route, "next_hop_ipv4")) == "DIRECT") direct = true; else relay = true;
            }
            return direct && relay ? "mixed" : direct ? "p2p" : relay ? "relay" : "waiting";
        }

        private static string QueryRoomRoutes(Dictionary<string, object> session) => RoomCli(session, "route");

        private static string RoomCli(Dictionary<string, object> session, string command)
        {
            lock (Lifecycle)
            {
            if (shuttingDown) throw new OperationCanceledException("启动器正在退出");
            int port = IntValue(Json.Pick(session, "rpcPort"));
            if (port < 1 || port > 65535) throw new IOException("联机会话缺少有效的管理端口");
            string cli = Path.Combine(EnsureModule(), "tools", "easytier-" + EasyTierVersion, "easytier-cli.exe");
            using (var process = Process.Start(new ProcessStartInfo(cli, "-p 127.0.0.1:" + port + " -o json " + command)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false), StandardErrorEncoding = new UTF8Encoding(false),
            }))
            {
                var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(3000)) { try { process.Kill(); } catch { } throw new IOException("查询超时，请稍后刷新"); }
                string text = output.GetAwaiter().GetResult(); error.GetAwaiter().GetResult();
                if (process.ExitCode != 0) throw new IOException("联机节点暂时无法响应");
                return text;
            }
            }
        }

        private static List<string> RelayArguments(Dictionary<string, object> body)
        {
            var args = new List<string>();
            string relay = body == null ? "" : Json.Str(Json.Pick(body, "relay"), "").Trim();
            if (relay.Length == 0) return args; // Automatic mode keeps failover and deployment overrides.
            Uri uri;
            if (relay.Length > 265 || !Regex.IsMatch(relay, @"^tcp://[a-zA-Z0-9.-]+:[0-9]{1,5}$")
                || !Uri.TryCreate(relay, UriKind.Absolute, out uri) || uri.Port < 1
                || (uri.HostNameType != UriHostNameType.Dns && uri.HostNameType != UriHostNameType.IPv4))
                throw new InvalidOperationException("中转地址无效，请填写域名或 IPv4 地址和端口。");
            args.Add("-Relay");
            args.Add(relay);
            return args;
        }

        private static bool IsShortInvite(string code)
        {
            return Regex.IsMatch(code ?? "", @"\APEL1\.[A-Za-z0-9_-]{60,406}\z");
        }

        internal static object Host(Dictionary<string, object> body)
        {
            int port = ReadPort(body, "minecraftPort", 25565);
            var args = RelayArguments(body);
            args.AddRange(new[] { "-MinecraftPort", port.ToString() });
            var result = Run("host", args, 90000);
            string invite = Json.Str(result.ContainsKey("invite") ? result["invite"] : null, "");
            if (!IsShortInvite(invite))
                throw new InvalidOperationException("联机模块没有返回有效的邀请码，请查看 PEL\\multiplayer\\logs。");
            int actualPort = IntValue(result.ContainsKey("minecraftPort") ? result["minecraftPort"] : null);
            if (actualPort < 1 || actualPort > 65535)
            {
                string address = Json.Str(result.ContainsKey("serverAddress") ? result["serverAddress"] : null, "");
                var match = Regex.Match(address, @"^127\.0\.0\.1:(\d{1,5})$");
                if (match.Success) int.TryParse(match.Groups[1].Value, out actualPort);
            }
            if (actualPort < 1 || actualPort > 65535) actualPort = port;
            result["running"] = true;
            result["role"] = "host";
            result["invite"] = invite;
            result["serverAddress"] = "127.0.0.1:" + actualPort;
            result["minecraftPort"] = actualPort;
            result["message"] = "联机房间已创建，把邀请码发给要加入的好友。";
            return result;
        }

        internal static object Join(Dictionary<string, object> body)
        {
            string invite = Json.Str(body != null && body.ContainsKey("invite") ? body["invite"] : null, "");
            invite = Regex.Replace(invite, @"\s+", "");
            if (!IsShortInvite(invite))
                throw new InvalidOperationException("邀请码有误。请粘贴房主发来的完整邀请码，不要填服务器地址。");
            int port = body == null || !body.ContainsKey("localPort")
                ? FindFreeLocalPort() : ReadPort(body, "localPort", 25565);

            string dataDir = DataDirectory();
            Directory.CreateDirectory(dataDir);
            string inviteFile = Path.Combine(dataDir, "join-" + Guid.NewGuid().ToString("N") + ".txt");
            File.WriteAllText(inviteFile, invite, new UTF8Encoding(false));
            try
            {
                var result = Run("join", new List<string> { "-InviteFile", inviteFile, "-LocalPort", port.ToString() }, 90000);
                string address = Json.Str(result.ContainsKey("serverAddress") ? result["serverAddress"] : null, "");
                if (!Regex.IsMatch(address, @"^127\.0\.0\.1:\d{1,5}$"))
                    throw new InvalidOperationException("没有拿到游戏连接地址。请先点“刷新状态”，再查看房间信息。");
                result["running"] = true;
                result["role"] = "join";
                result["serverAddress"] = address;
                result["localPort"] = port;
                result["message"] = "已加入房间。点“复制连接地址”，在游戏的“多人游戏 → 直接连接”里粘贴。";
                return result;
            }
            finally
            {
                try { if (File.Exists(inviteFile)) File.Delete(inviteFile); } catch { }
            }
        }

        internal static object Stop(Dictionary<string, object> body)
        {
            // Stop directly by the bundled executable's canonical path. Going through
            // PowerShell first could delete session.json even when it failed to verify
            // or actually terminate the EasyTier process, leaving the UI in host mode.
            if (!Operation.Wait(0))
                throw new InvalidOperationException("联机模块正在处理上一个操作，请稍候再结束联机。");
            try
            {
                if (shuttingDown) throw new OperationCanceledException("启动器正在退出，联机操作已取消");
                string session = Path.Combine(DataDirectory(), "session.json");
                string role = "";
                // TakeOwnership, Transfer, Host and Join also hold Operation. Validate
                // the live session after acquiring it, before sending any dissolve signal.
                if (File.Exists(session))
                {
                    Dictionary<string, object> live;
                    lock (SessionGate) live = Json.Obj(Json.Parse(File.ReadAllText(session, Encoding.UTF8)));
                    role = Json.Str(Json.Pick(live, "role"));
                    string sessionId = SessionId(live);
                    if (sessionId.Length == 0 || sessionId != Json.Str(Json.Pick(body, "sessionId"))
                        || (role != "host" && role != "join") || role != Json.Str(Json.Pick(body, "role")))
                        throw new InvalidOperationException("房间或房主变了，请点“刷新状态”后再试。");
                    string module = EnsureModule();
                    // Do not clear room state unless all matching processes are confirmed exited.
                    EndRoomControl(true);
                    StopModuleProcesses(module, true);
                    lock (SessionGate) File.Delete(session);
                }
                return new Dictionary<string, object>
                {
                    { "ok", true }, { "moduleVersion", ModuleVersion }, { "running", false },
                    { "role", "" }, { "invite", "" }, { "serverAddress", "" },
                    { "members", new object[0] }, { "players", new object[0] },
                    { "connectionMode", "offline" },
                    { "message", role == "host" ? "房间已解散。" : role == "join" ? "已退出联机房间。" : "当前没有联机房间" }
                };
            }
            catch (Exception ex)
            {
                throw new IOException("结束联机失败，房间状态已保留，请刷新状态后重试。" + ex.GetBaseException().Message, ex);
            }
            finally { Operation.Release(); }
        }

        internal static object Doctor(Dictionary<string, object> body)
        {
            var result = Run("doctor", RelayArguments(body), 35000);
            bool connected = IsTrue(result.ContainsKey("tcpConnected") ? result["tcpConnected"] : null);
            result["relayReachable"] = connected;
            result["latencyMs"] = IntValue(result.ContainsKey("tcpLatencyMs") ? result["tcpLatencyMs"] : null);
            result["message"] = connected
                ? "中转 TCP 端口可达，建房时还会验证 EasyTier 握手。"
                : "请检查网络，稍后再点“检测中转”。";
            return result;
        }

        private static int ReadPort(Dictionary<string, object> body, string key, int fallback)
        {
            long value = Json.Long(body != null && body.ContainsKey(key) ? body[key] : null, fallback);
            if (value < 1 || value > 65535) throw new InvalidOperationException("端口必须在 1 到 65535 之间。");
            return (int)value;
        }

        private static int FindFreeLocalPort()
        {
            // Pick one port available for both TCP and UDP, matching the relay's port-pair check.
            for (int attempt = 0; attempt < 32; attempt++)
            {
                try
                {
                    var tcp = new TcpListener(IPAddress.Any, 0);
                    try
                    {
                        tcp.Server.ExclusiveAddressUse = true;
                        tcp.Start();
                        int port = ((IPEndPoint)tcp.LocalEndpoint).Port;
                        using (var udp = new UdpClient(AddressFamily.InterNetwork))
                        {
                            udp.Client.ExclusiveAddressUse = true;
                            udp.Client.Bind(new IPEndPoint(IPAddress.Any, port));
                        }
                        return port;
                    }
                    finally { try { tcp.Stop(); } catch { } }
                }
                catch { }
            }
            throw new IOException("无法自动选择可用的本地连接端口，请关闭占用端口的程序后重试。");
        }

        private static Dictionary<string, object> Run(string action, List<string> actionArguments, int timeoutMilliseconds)
        {
            if (!Environment.Is64BitOperatingSystem)
                throw new InvalidOperationException("Minecraft EasyRelay 目前仅支持 64 位 Windows。");
            if (!Operation.Wait(0))
                throw new InvalidOperationException("联机模块正在处理上一个操作，请稍候。");

            string temporaryBridge = null;
            try
            {
                if (shuttingDown) throw new OperationCanceledException("启动器正在退出，联机操作已取消");
                string module = EnsureModule();
                string dataDir = DataDirectory();
                if ((action == "host" || action == "join") && !IsTrue(Json.Pick(ReadLocalStatus(dataDir), "running")))
                    StopModuleProcesses(module); // Recover our orphan core even if no session record was saved.
                string script = Path.Combine(module, "mc-relay.ps1");
                string easyTierDir = Path.Combine(module, "tools", "easytier-" + EasyTierVersion);
                string powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                    "WindowsPowerShell", "v1.0", "powershell.exe");
                if (!File.Exists(powershell)) throw new FileNotFoundException("找不到 Windows PowerShell 5.1。", powershell);
                if (!File.Exists(script) || !File.Exists(Path.Combine(easyTierDir, "easytier-core.exe"))
                    || !File.Exists(Path.Combine(easyTierDir, "easytier-cli.exe")))
                    throw new InvalidDataException("联机模块文件不完整，请重新安装启动器。");
                Directory.CreateDirectory(dataDir);
                string tempDirectory = Path.Combine(dataDir, "powershell-temp");
                Directory.CreateDirectory(tempDirectory);

                // Ship fixes with PEL, leaving installed modules and explicit test fixtures intact.
                if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PEL_MULTIPLAYER_MODULE_DIR")))
                {
                    script = Path.Combine(tempDirectory, "mc-relay-" + Guid.NewGuid().ToString("N") + ".ps1");
                    using (var source = Assembly.GetExecutingAssembly().GetManifestResourceStream("mc-relay.ps1"))
                    using (var file = new FileStream(script, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        temporaryBridge = script;
                        source.CopyTo(file);
                    }
                }
                bool noWindow = SelectPowerShellMode(powershell, module, tempDirectory, easyTierDir, script);
                var args = new List<string>
                {
                    "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                    "-File", QuoteArgument(script), action,
                    "-DataDirectory", QuoteArgument(dataDir),
                    "-EasyTierDirectory", QuoteArgument(easyTierDir),
                };
                if (actionArguments != null)
                    foreach (string argument in actionArguments)
                        args.Add(QuoteArgument(argument));

                var stdout = new StringBuilder();
                var stderr = new StringBuilder();
                using (var process = new Process())
                {
                    process.StartInfo = new ProcessStartInfo
                    {
                        FileName = powershell,
                        Arguments = string.Join(" ", args),
                        WorkingDirectory = module,
                        UseShellExecute = false,
                        CreateNoWindow = noWindow,
                        WindowStyle = ProcessWindowStyle.Hidden,
                        RedirectStandardInput = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        StandardOutputEncoding = new UTF8Encoding(false),
                        StandardErrorEncoding = new UTF8Encoding(false),
                    };
                    // The launcher may run at Low integrity. PowerShell Add-Type
                    // otherwise writes compiler temp files to the user's Medium
                    // integrity %TEMP%, which fails with Access denied.
                    process.StartInfo.EnvironmentVariables["TEMP"] = tempDirectory;
                    process.StartInfo.EnvironmentVariables["TMP"] = tempDirectory;
                    process.OutputDataReceived += (sender, eventArgs) =>
                    {
                        if (eventArgs.Data != null) lock (stdout) stdout.AppendLine(eventArgs.Data);
                    };
                    process.ErrorDataReceived += (sender, eventArgs) =>
                    {
                        if (eventArgs.Data != null) lock (stderr) stderr.AppendLine(eventArgs.Data);
                    };

                    try
                    {
                        StartBridge(process);
                        process.StandardInput.Close();
                        process.BeginOutputReadLine();
                        process.BeginErrorReadLine();
                        if (!process.WaitForExit(timeoutMilliseconds))
                        {
                            try { process.Kill(); process.WaitForExit(3000); } catch { }
                            throw new TimeoutException("联机超时。先点“刷新状态”看是否已经连上。要断开连接，请点“结束联机”。");
                        }
                        process.WaitForExit(); // Drain asynchronous stdout/stderr callbacks.
                    }
                    catch (Exception ex) when (!(ex is TimeoutException))
                    {
                        throw new InvalidOperationException("联机模块启动失败：" + ex.GetBaseException().Message, ex);
                    }

                    string outputText, errorText;
                    lock (stdout) outputText = stdout.ToString();
                    lock (stderr) errorText = stderr.ToString();
                    if (process.ExitCode != 0)
                    {
                        string reason = FirstUsefulError(errorText);
                        if (string.IsNullOrWhiteSpace(reason)) reason = FirstUsefulError(outputText);
                        if (string.IsNullOrWhiteSpace(reason)) reason = "Windows PowerShell 未能正常执行联机模块（退出码 " + process.ExitCode
                            + "）。请确认系统中的 Windows PowerShell 5.1 可以启动，并检查安全软件的拦截记录。详情见启动器综合日志。";
                        WriteBridgeFailure(action, process.ExitCode, "mode=" + (noWindow ? "no-window" : "hidden-window") + Environment.NewLine + errorText);
                        if (process.ExitCode == -1) powershellNoWindow = null;
                        throw new InvalidOperationException(reason);
                    }
                    var result = ParseKeyValues(outputText);
                    result["ok"] = true;
                    result["moduleVersion"] = ModuleVersion;
                    if (!result.ContainsKey("relay")) result["relay"] = DefaultRelay;
                    if (action == "status") NormalizeStatus(result);
                    if (action == "host" || action == "join")
                    {
                        StartRoomControl(dataDir);
                        var room = control;
                        if (room != null) result["sessionId"] = SessionId(room.Session);
                    }
                    try { Geode.Core.Log.Info("[multiplayer] " + action + " completed"); } catch { }
                    return result;
                }
            }
            catch (Exception ex)
            {
                try { Geode.Core.Log.Warn("[multiplayer] " + action + " failed: " + ex.GetBaseException().Message); } catch { }
                throw;
            }
            finally
            {
                Operation.Release();
                if (temporaryBridge != null) try { File.Delete(temporaryBridge); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        private static bool SelectPowerShellMode(string executable, string workingDirectory, string temp, string easyTierDirectory, string script)
        {
            if (powershellNoWindow.HasValue) return powershellNoWindow.Value;
            string lastProbeError = "";
            foreach (bool noWindow in new[] { true, false })
            {
                var output = new StringBuilder(); var error = new StringBuilder();
                try
                {
                    using (var process = new Process())
                    {
                        process.StartInfo = new ProcessStartInfo(executable,
                            "-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "
                            + QuoteArgument(script)
                            + " probe -EasyTierDirectory " + QuoteArgument(easyTierDirectory))
                        {
                            UseShellExecute = false, CreateNoWindow = noWindow, WindowStyle = ProcessWindowStyle.Hidden,
                            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                            WorkingDirectory = workingDirectory,
                        };
                        process.StartInfo.EnvironmentVariables["TEMP"] = temp;
                        process.StartInfo.EnvironmentVariables["TMP"] = temp;
                        process.OutputDataReceived += (sender, args) => { if (args.Data != null) lock (output) output.AppendLine(args.Data); };
                        process.ErrorDataReceived += (sender, args) => { if (args.Data != null) lock (error) error.AppendLine(args.Data); };
                        StartBridge(process); process.StandardInput.Close(); process.BeginOutputReadLine(); process.BeginErrorReadLine();
                        if (!process.WaitForExit(20000))
                        {
                            try { process.Kill(); process.WaitForExit(2000); } catch { }
                            WriteBridgeFailure("probe-" + (noWindow ? "no-window" : "hidden-window"), -2, "PowerShell 启动检查超时");
                            continue;
                        }
                        process.WaitForExit();
                        string stdout, stderr;
                        lock (output) stdout = output.ToString(); lock (error) stderr = error.ToString();
                        lastProbeError = FirstUsefulError(stderr);
                        WriteBridgeFailure("probe-" + (noWindow ? "no-window" : "hidden-window"), process.ExitCode,
                            "scriptStarted=" + stdout.Contains("PEL_BRIDGE_SCRIPT_STARTED")
                            + "；handshake=" + stdout.Contains("PEL_POWERSHELL_OK") + Environment.NewLine + stderr);
                        if (process.ExitCode == 0 && stdout.Contains("PEL_POWERSHELL_OK"))
                        { powershellNoWindow = noWindow; return noWindow; }
                    }
                }
                catch (Exception ex) { WriteBridgeFailure("probe", -3, ex.GetBaseException().Message); }
            }
            throw new InvalidOperationException("[core-start] 联机脚本和核心的启动检查失败，无窗口和隐藏窗口模式均未通过。"
                + (string.IsNullOrWhiteSpace(lastProbeError) ? "请查看启动器综合日志。" : lastProbeError));
        }

        private static void WriteBridgeFailure(string action, int code, string error)
        {
            try
            {
                // Do not record arguments/stdout: they can contain room secrets and invite codes.
                error = DiagnosticLogs.Redact(error ?? "");
                if (error.Length > 8000) error = error.Substring(0, 8000);
                LogPaths.Append("联机", "action=" + action + " exit=" + code + " Windows=" + Environment.OSVersion
                    + " CLR=" + Environment.Version + " process64=" + Environment.Is64BitProcess
                    + Environment.NewLine + error);
            }
            catch { }
        }

        private static void NormalizeStatus(Dictionary<string, object> result)
        {
            bool hasSession = result.ContainsKey("role");
            bool running = IsTrue(result.ContainsKey("running") ? result["running"] : null);
            result["running"] = running;
            if (!hasSession)
            {
                result["role"] = "";
                result["invite"] = "";
                result["serverAddress"] = "";
                result["message"] = "当前没有联机房间。创建房间后，把邀请码发给好友即可加入。";
                return;
            }
            if (string.Equals(Json.Str(result["role"]), "join", StringComparison.OrdinalIgnoreCase))
            {
                result["serverAddress"] = Json.Str(result.ContainsKey("serverAddress") ? result["serverAddress"] : null, "");
                result["message"] = running ? "已加入房间。点“复制连接地址”，在游戏的“多人游戏 → 直接连接”里粘贴。"
                    : "如果还想加入，请重新粘贴房主的邀请码。";
            }
            else
            {
                result["serverAddress"] = "127.0.0.1:" + Json.Str(result.ContainsKey("minecraftPort") ? result["minecraftPort"] : null, "25565");
                result["message"] = running ? "房间运行中。把邀请码发给好友，并保持游戏世界开放。"
                    : "如果还想联机，请重新创建房间。";
            }
        }

        private static Dictionary<string, object> ParseKeyValues(string output)
        {
            var result = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            using (var reader = new StringReader(output ?? ""))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    int split = line.IndexOf('=');
                    if (split <= 0) continue;
                    string key = line.Substring(0, split).Trim();
                    if (!Regex.IsMatch(key, @"^[A-Z][A-Z0-9_]*$")) continue;
                    string value = line.Substring(split + 1).Trim();
                    if (string.Equals(key, "RUNNING", StringComparison.OrdinalIgnoreCase))
                        result["running"] = string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
                    else if (string.Equals(key, "ROLE", StringComparison.OrdinalIgnoreCase)) result["role"] = value;
                    else if (string.Equals(key, "INVITE", StringComparison.OrdinalIgnoreCase)) result["invite"] = value;
                    else if (string.Equals(key, "SERVER_ADDRESS", StringComparison.OrdinalIgnoreCase)) result["serverAddress"] = value;
                    else if (string.Equals(key, "JOIN_ADDRESS", StringComparison.OrdinalIgnoreCase)) result["serverAddress"] = value;
                    else if (string.Equals(key, "MINECRAFT_PORT", StringComparison.OrdinalIgnoreCase)) result["minecraftPort"] = IntValue(value);
                    else if (string.Equals(key, "LOCAL_PORT", StringComparison.OrdinalIgnoreCase)) result["localPort"] = IntValue(value);
                    else if (string.Equals(key, "SESSION_PID", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(key, "PID", StringComparison.OrdinalIgnoreCase)) result["pid"] = IntValue(value);
                    else if (string.Equals(key, "RELAY", StringComparison.OrdinalIgnoreCase)) result["relay"] = value;
                    else if (string.Equals(key, "LAST_ERROR", StringComparison.OrdinalIgnoreCase)) result["lastError"] = value;
                    else if (string.Equals(key, "TCP_CONNECTED", StringComparison.OrdinalIgnoreCase)) result["tcpConnected"] = value;
                    else if (string.Equals(key, "TCP_LATENCY_MS", StringComparison.OrdinalIgnoreCase)) result["tcpLatencyMs"] = IntValue(value);
                    else if (string.Equals(key, "EASYTIER_VERSION", StringComparison.OrdinalIgnoreCase)) result["easyTierVersion"] = value;
                }
            }
            return result;
        }

        private static int IntValue(object value)
        {
            int number;
            return int.TryParse(Convert.ToString(value), out number) ? number : 0;
        }

        private static bool IsTrue(object value)
        {
            return string.Equals(Convert.ToString(value), "true", StringComparison.OrdinalIgnoreCase);
        }

        private static string FirstUsefulError(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";
            foreach (string raw in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!raw.StartsWith("PEL_ERROR=", StringComparison.Ordinal)) continue;
                try
                {
                    string message = Json.Str(Json.Parse(raw.Substring("PEL_ERROR=".Length)));
                    return message.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)[0];
                }
                catch { }
            }
            foreach (string raw in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("At ", StringComparison.OrdinalIgnoreCase)
                    || line.StartsWith("+", StringComparison.Ordinal)
                    || line.StartsWith("CategoryInfo", StringComparison.OrdinalIgnoreCase)
                    || line.StartsWith("FullyQualifiedErrorId", StringComparison.OrdinalIgnoreCase)) continue;
                if (line.Length > 1000) line = line.Substring(0, 1000) + "…";
                return line;
            }
            return "";
        }

        private static string QuoteArgument(string value)
        {
            var result = new StringBuilder("\"");
            int slashes = 0;
            foreach (char c in value ?? "")
            {
                if (c == '\\') { slashes++; continue; }
                if (c == '\"') { result.Append('\\', slashes * 2 + 1).Append('\"'); slashes = 0; continue; }
                result.Append('\\', slashes).Append(c); slashes = 0;
            }
            result.Append('\\', slashes * 2).Append('\"');
            return result.ToString();
        }

        private static string DataDirectory()
        {
            return Path.Combine(Store.AppDir, "multiplayer");
        }

        internal const string ModuleInstallTaskKind = "multiplayer-install";

        private static long ReadArchiveSize(Dictionary<string, object> entry)
        {
            long size = Json.Long(Json.Pick(entry, "size"));
            if (!LauncherUpdater.UpdateSizeAllowed(size)) throw new InvalidDataException("联机模块发布清单无效。");
            return size;
        }

        internal static string QuarkModuleFileName()
        {
            var name = Json.Pick(ReadModuleManifest(), "quarkArchive", "fileName") as string;
            if (string.IsNullOrWhiteSpace(name) || name != name.Trim() || name.Length <= 4 ||
                name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("联机模块发布清单无效。");
            return name;
        }

        internal static long ModuleArchiveSize(ulong reportedTotal = 0)
        {
            var manifest = ReadModuleManifest();
            long quarkSize = ReadArchiveSize(Json.Obj(Json.Pick(manifest, "quarkArchive")));
            long releaseSize = ReadArchiveSize(manifest);
            if (reportedTotal == 0 || reportedTotal == (ulong)quarkSize) return quarkSize;
            return reportedTotal == (ulong)releaseSize ? releaseSize : 0;
        }

        internal static long MaxModuleArchiveSize()
        {
            var manifest = ReadModuleManifest();
            return Math.Max(ReadArchiveSize(manifest), ReadArchiveSize(Json.Obj(Json.Pick(manifest, "quarkArchive"))));
        }

        internal sealed class ModuleDownload
        {
            internal readonly TaskCompletionSource<string> Archive = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            internal long ExpectedSize;
            internal long MaxSize;
            internal long Bytes;
            internal Task<TaskState> Worker;
            internal bool VerifiedQuarkInstall;
        }

        private static void CheckModuleTask()
        {
            if (!Environment.Is64BitOperatingSystem)
                throw new InvalidOperationException("Minecraft EasyRelay 目前仅支持 64 位 Windows。");
            if (shuttingDown) throw new OperationCanceledException("启动器正在退出，联机模块安装已取消");
            if (Tasks.Busy) throw new InvalidOperationException("已有任务正在进行，请等待完成后再安装联机模块。");
        }

        internal static void EnqueueModuleInstall(string localArchive, ModuleDownload download = null)
        {
            CheckModuleTask();
            var worker = Tasks.Run(ModuleInstallTaskKind, "联机模块", async tick =>
            {
                var ct = Tasks.Token;
                string archive = localArchive;
                if (download != null)
                {
                    long size = download.ExpectedSize > 0 ? download.ExpectedSize : ModuleArchiveSize();
                    while (!download.Archive.Task.IsCompleted)
                    {
                        ct.ThrowIfCancellationRequested();
                        long bytes = Math.Max(0, Math.Min(size, Interlocked.Read(ref download.Bytes)));
                        tick(new InstallProgress { Phase = "从夸克下载联机模块", Bytes = bytes,
                            TotalBytes = size, ByteTotalExact = true, OverallPercent = 90.0 * bytes / size, Done = 0, Total = 1 });
                        await Task.WhenAny(download.Archive.Task, Task.Delay(250, ct)).ConfigureAwait(false);
                    }
                    archive = await download.Archive.Task.ConfigureAwait(false);
                }
                return InstallModule(archive, tick, ct, download);
            }, destination: ModuleDirectory());
            if (download != null) download.Worker = worker;
        }

        private static Dictionary<string, object> InstallModule(string archivePath, Action<InstallProgress> tick,
            CancellationToken cancellationToken, ModuleDownload download)
        {
            if (!Environment.Is64BitOperatingSystem)
                throw new InvalidOperationException("Minecraft EasyRelay 目前仅支持 64 位 Windows。");
            if (!Operation.Wait(0)) throw new InvalidOperationException("联机模块或联机房间操作正在进行，请稍候。");
            moduleInstalling = true;
            string staging = null;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (shuttingDown) throw new OperationCanceledException("启动器正在退出，联机模块安装已取消");
                string module = ModuleDirectory();
                if (IsModuleInstalled(module))
                    return new Dictionary<string, object> { { "ok", true }, { "moduleInstalled", true },
                        { "modulePath", module }, { "message", "联机模块已经安装。" } };

                Dictionary<string, object> manifest = ReadModuleManifest();
                var quarkArchive = Json.Obj(Json.Pick(manifest, "quarkArchive"));
                long releaseSize = ReadArchiveSize(manifest);
                long quarkSize = ReadArchiveSize(quarkArchive);
                string moduleVersion = Json.Str(Json.Pick(manifest, "moduleVersion"));
                string releaseHash = ReadArchiveHash(manifest);
                string quarkHash = ReadArchiveHash(quarkArchive);
                if (moduleVersion != ModuleVersion)
                    throw new InvalidDataException("联机模块发布清单无效，已停止安装。");

                string parent = Path.GetDirectoryName(module);
                Directory.CreateDirectory(parent);
                EnsureNormalDirectory(parent);
                EnsureWritableDirectory(parent);
                if (Directory.Exists(module) || File.Exists(module))
                {
                    if (Directory.Exists(module)) EnsureNormalDirectory(module);
                    if (File.Exists(module) || Directory.EnumerateFileSystemEntries(module).Any())
                        throw new IOException("联机模块目标文件夹已存在且不是可识别的 PEL 安装；为保护已有文件，未覆盖。\n" + module);
                    Directory.Delete(module);
                }
                staging = module + ".install-" + Guid.NewGuid().ToString("N");
                Directory.CreateDirectory(staging);
                EnsureNormalDirectory(staging);
                using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    deadline.CancelAfter(TimeSpan.FromMinutes(15));
                    void Report(string phase, long bytes, double percent, int done = 0) => tick(new InstallProgress
                    {
                        Phase = phase, Bytes = bytes, TotalBytes = bytes, ByteTotalExact = true,
                        OverallPercent = percent, Done = done, Total = 1,
                    });
                    try
                    {
                        bool matchesQuark;
                        // Keep writers out from verification through extraction.
                        using (var archiveStream = File.OpenRead(archivePath))
                        {
                            long size = archiveStream.Length;
                            Report("校验联机模块", size, 92, 1);
                            if (size != releaseSize && size != quarkSize)
                                throw new InvalidDataException("联机模块包大小与发布清单不一致，请下载分享中的原始 ZIP。");
                            string hash = HashModuleArchive(archiveStream, deadline.Token);
                            matchesQuark = size == quarkSize && string.Equals(hash, quarkHash, StringComparison.OrdinalIgnoreCase);
                            if (!matchesQuark && (size != releaseSize || !string.Equals(hash, releaseHash, StringComparison.OrdinalIgnoreCase)))
                                throw new InvalidDataException("联机模块包 SHA-256 校验失败，请下载分享中的原始 ZIP。");
                            Report("解压并安装联机模块", size, 96, 1);
                            archiveStream.Position = 0;
                            ExtractModuleArchive(archiveStream, staging,
                                matchesQuark && Json.Pick(quarkArchive, "wrapped") is bool wrapped && wrapped, deadline.Token);
                        }
                        ValidateModuleFiles(staging);
                        File.WriteAllText(Path.Combine(staging, ".pel-module-version"), ModuleCacheRevision, new UTF8Encoding(false));
                        deadline.Token.ThrowIfCancellationRequested();
                        CommitModuleDirectory(staging, module, deadline.Token);
                        // An already-installed module also returns "done", but has not
                        // authenticated this download. Only a fresh commit qualifies.
                        if (download != null && matchesQuark && !deadline.IsCancellationRequested && !shuttingDown)
                            download.VerifiedQuarkInstall = true;
                    }
                    catch (OperationCanceledException ex) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                    {
                        throw new TimeoutException("联机模块安装超时，请检查网络后重试。", ex);
                    }
                }
                staging = null;
                Geode.Core.Log.Info("[multiplayer] 已安装联机模块 " + ModuleVersion + " → " + module);
                return new Dictionary<string, object> { { "ok", true }, { "moduleInstalled", true },
                    { "modulePath", module }, { "moduleVersion", ModuleVersion }, { "message", "联机模块已安装，可以创建或加入房间了。" } };
            }
            catch (Exception ex)
            {
                try { Geode.Core.Log.Warn("[multiplayer] 联机模块安装失败：" + ex.GetBaseException().Message); } catch { }
                throw;
            }
            finally
            {
                if (!string.IsNullOrEmpty(staging)) try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch { }
                moduleInstalling = false;
                Operation.Release();
            }
        }

        private static void CommitModuleDirectory(string staging, string module, CancellationToken ct)
        {
            // Windows 上新解压的文件可能被短暂占用。只重试改名，不重新下载或覆盖目标。
            for (int attempt = 0; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                EnsureNormalDirectory(staging);
                if (Directory.Exists(module) || File.Exists(module))
                    throw new IOException("联机模块安装期间目标路径已被创建，未覆盖：" + module);
                try
                {
                    Directory.Move(staging, module);
                    return;
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException ||
                    (ex is IOException && ((ex.HResult & 0xffff) == 5 ||
                        (ex.HResult & 0xffff) == 32 || (ex.HResult & 0xffff) == 33)))
                {
                    if (attempt >= 5)
                        throw new IOException("联机模块已解压，但无法将临时目录改名为 " + module +
                            "。请关闭占用文件的程序，检查上级目录的修改权限后重试。错误码：0x" + ex.HResult.ToString("X8"));
                    if (ct.WaitHandle.WaitOne(100 << attempt)) ct.ThrowIfCancellationRequested();
                }
            }
        }

        private static string ModuleDirectory()
        {
            string explicitPath = Environment.GetEnvironmentVariable("PEL_MULTIPLAYER_MODULE_DIR");
            if (!string.IsNullOrWhiteSpace(explicitPath)) return Path.GetFullPath(explicitPath);
            if (string.Equals(Environment.GetEnvironmentVariable("PEL_MULTIPLAYER_TEST_MODE"), "1", StringComparison.Ordinal))
                return Path.Combine(Store.ModulesDir, "MinecraftEasyRelay-" + ModuleVersion);
            string systemRoot = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.System));
            if (string.IsNullOrWhiteSpace(systemRoot)) throw new IOException("无法识别 Windows 系统盘。");
            return Path.Combine(systemRoot, "PeacefulEcoLauncher", "联机模块");
        }

        private static bool IsModuleInstalled(string module)
        {
            try
            {
                string marker = Path.Combine(module, ".pel-module-version");
                return File.Exists(marker)
                    && string.Equals(File.ReadAllText(marker), ModuleCacheRevision, StringComparison.Ordinal)
                    && File.Exists(Path.Combine(module, "mc-relay.ps1"))
                    && File.Exists(Path.Combine(module, "tools", "easytier-" + EasyTierVersion, "easytier-core.exe"))
                    && File.Exists(Path.Combine(module, "tools", "easytier-" + EasyTierVersion, "easytier-cli.exe"));
            }
            catch { return false; }
        }

        private static string EnsureModule()
        {
            string module = ModuleDirectory();
            if (!IsModuleInstalled(module))
                throw new InvalidOperationException("联机模块尚未安装，请先在联机页面点击“下载联机模块”或导入 ZIP。");
            return module;
        }

        private static Dictionary<string, object> ReadModuleManifest()
        {
            using (Stream source = Assembly.GetExecutingAssembly().GetManifestResourceStream("multiplayer-module-manifest.json"))
            {
                if (source == null) throw new InvalidDataException("启动器缺少联机模块下载清单，请更新启动器后重试。");
                using (var reader = new StreamReader(source, Encoding.UTF8))
                    return Json.Obj(Json.Parse(reader.ReadToEnd()));
            }
        }

        private static string ReadArchiveHash(Dictionary<string, object> entry)
        {
            string hash = Json.Str(Json.Pick(entry, "sha256"));
            if (hash.Length != 64 || !hash.All(Uri.IsHexDigit)) throw new InvalidDataException("联机模块发布清单无效。");
            return hash;
        }

        private static string HashModuleArchive(Stream stream, CancellationToken ct)
        {
            using (var sha = SHA256.Create())
            {
                var buffer = new byte[65536]; int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) != 0)
                {
                    ct.ThrowIfCancellationRequested();
                    sha.TransformBlock(buffer, 0, read, null, 0);
                }
                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                return BitConverter.ToString(sha.Hash).Replace("-", "");
            }
        }

        private static void ExtractModuleArchive(Stream archiveStream, string destination, bool wrapped, CancellationToken ct)
        {
            string root = Path.GetFullPath(destination).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            using (var archive = new ZipArchive(archiveStream, ZipArchiveMode.Read, true))
            {
                string wrapper = null;
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    string relative = (entry.FullName ?? "").Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
                    while (relative.StartsWith("." + Path.DirectorySeparatorChar, StringComparison.Ordinal)) relative = relative.Substring(2);
                    if (string.IsNullOrWhiteSpace(relative)) continue;
                    if (Path.IsPathRooted(relative) || relative.Split(Path.DirectorySeparatorChar).Any(part => part == ".."))
                        throw new InvalidDataException("联机模块包包含越界路径，已中止解压。");
                    if (wrapped)
                    {
                        int separator = relative.IndexOf(Path.DirectorySeparatorChar);
                        if (separator <= 0) throw new InvalidDataException("联机模块包目录结构无效。");
                        string prefix = relative.Substring(0, separator);
                        if (wrapper == null) wrapper = prefix;
                        if (!string.Equals(prefix, wrapper, StringComparison.Ordinal))
                            throw new InvalidDataException("联机模块包包含多个顶层目录。");
                        relative = relative.Substring(separator + 1);
                        if (relative.Length == 0) continue;
                    }
                    string target = Path.GetFullPath(Path.Combine(destination, relative));
                    if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("联机模块包包含越界路径，已中止解压。");
                    if (entry.FullName.EndsWith("/", StringComparison.Ordinal) || entry.FullName.EndsWith("\\", StringComparison.Ordinal))
                    { Directory.CreateDirectory(target); continue; }
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    entry.ExtractToFile(target, false);
                }
            }
        }

        private static void ValidateModuleFiles(string module)
        {
            string moduleJson = Path.Combine(module, "module.json");
            if (!File.Exists(moduleJson) || !File.Exists(Path.Combine(module, "mc-relay.ps1"))
                || !File.Exists(Path.Combine(module, "tools", "easytier-" + EasyTierVersion, "easytier-core.exe"))
                || !File.Exists(Path.Combine(module, "tools", "easytier-" + EasyTierVersion, "easytier-cli.exe")))
                throw new InvalidDataException("下载的联机模块缺少核心文件，安装已取消。");
            var info = Json.Obj(Json.Parse(File.ReadAllText(moduleJson, Encoding.UTF8)));
            if (Json.Str(Json.Pick(info, "id")) != "minecraft-easyrelay"
                || Json.Str(Json.Pick(info, "version")) != ModuleVersion)
                throw new InvalidDataException("下载的联机模块版本与启动器不匹配，安装已取消。");
        }

        private static void EnsureWritableDirectory(string path)
        {
            Directory.CreateDirectory(path);
            string probe = Path.Combine(path, ".pel-write-test-" + Guid.NewGuid().ToString("N"));
            using (var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None)) stream.WriteByte(1);
            File.Delete(probe);
        }

        private static void EnsureNormalDirectory(string path)
        {
            for (DirectoryInfo item = new DirectoryInfo(Path.GetFullPath(path)); item != null; item = item.Parent)
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("联机模块安装路径包含符号链接或重解析目录，为避免写入非预期位置已停止安装。");
        }
    }
}
