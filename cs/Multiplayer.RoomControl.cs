using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Pel
{
    internal static partial class MultiplayerService
    {
        // Guests connect out through their existing EasyTier tunnel to the room's
        // fixed host address. No LAN listener, relay extension or WebView timer.
        private const string HostIp = "10.144.144.1";
        private static volatile RoomControl control;
        private static volatile string roomNotice;

        private sealed class RoomControl
        {
            internal readonly Dictionary<string, object> Session;
            internal readonly string FileName;
            internal readonly int Pid, Port;
            internal readonly byte[] Key;
            internal readonly ConcurrentDictionary<string, Peer> Guests = new ConcurrentDictionary<string, Peer>();
            internal volatile bool Closed;
            internal TcpListener Listener;
            internal int Connections;
            internal readonly LandlordRoom Tables = new LandlordRoom();
            internal volatile Peer HostLink;
            internal readonly RoomEnvironment EnvironmentState = new RoomEnvironment();
            internal int Forward;

            internal RoomControl(Dictionary<string, object> session, string path)
            {
                Session = session;
                FileName = path;
                Pid = IntValue(session["pid"]);
                var room = Json.Obj(session["room"]);
                using (var sha = SHA256.Create())
                    Key = sha.ComputeHash(Encoding.UTF8.GetBytes("PEL-room-1:" + room["room"] + ":" + room["secret"]));
                Port = 30000 + BitConverter.ToUInt16(Key, 0) % 15000;
                if (Port == IntValue(room["port"])) Port++;
            }
        }

        private enum Signal : byte { Ping, Pong, Dissolve, Promote, Ready, Commit, Done, Failed }

        // Fixed-size, authenticated messages bound to this connection and order.
        // Only the guest dials .1; an inbound guest can never issue host commands.
        private sealed partial class Peer : IDisposable
        {
            internal readonly string Id = Guid.NewGuid().ToString("N");
            internal readonly string Ip;
            private readonly TcpClient client;
            private readonly NetworkStream stream;
            private readonly HMACSHA256 mac;
            private int sequence;

            internal Peer(TcpClient socket, RoomControl room, string guest = null, Peer tableLink = null, bool environment = false)
            {
                client = socket;
                client.NoDelay = true;
                client.SendTimeout = 1500;
                client.ReceiveTimeout = 6000;
                stream = socket.GetStream();
                byte[] challenge = new byte[33];
                using (var random = RandomNumberGenerator.Create())
                {
                    if (guest == null)
                    {
                        Read(challenge, 0, 17);
                        // Reserved tags: 0 = card table, 255 = environment. Both
                        // use the same forward but never the heartbeat stream.
                        if (challenge[0] == 0 || challenge[0] == 255)
                        {
                            if (!room.Guests.TryGetValue("10.144.144." + challenge[1], out tableLink))
                                throw new InvalidDataException();
                        }
                        random.GetBytes(challenge, 17, 16);
                        stream.Write(challenge, 17, 16);
                    }
                    else
                    {
                        random.GetBytes(challenge);
                        challenge[0] = IPAddress.Parse(guest).GetAddressBytes()[3];
                        if (tableLink != null) { challenge[1] = challenge[0]; challenge[0] = environment ? (byte)255 : (byte)0; }
                        stream.Write(challenge, 0, 17);
                        Read(challenge, 17, 16);
                    }
                }
                TableLink = tableLink;
                EnvironmentLink = challenge[0] == 255;
                if (tableLink == null && (challenge[0] < 2 || challenge[0] > 254)) throw new InvalidDataException();
                Ip = tableLink?.Ip ?? "10.144.144." + challenge[0];
                using (var derive = new HMACSHA256(tableLink?.tableKey ?? room.Key))
                    mac = new HMACSHA256(derive.ComputeHash(challenge));
                tableKey = mac.ComputeHash(Encoding.ASCII.GetBytes("PEL-landlord-v2"));
            }

            private void Read(byte[] bytes, int offset, int count)
            {
                while (count > 0)
                {
                    int n = stream.Read(bytes, offset, count);
                    if (n == 0) throw new EndOfStreamException();
                    offset += n;
                    count -= n;
                }
            }

            private byte[] Sign(byte command) => mac.ComputeHash(BitConverter.GetBytes(((long)sequence++ << 8) | command));

            internal void Send(Signal message)
            {
                byte[] packet = new byte[33];
                packet[0] = (byte)message;
                Sign(packet[0]).CopyTo(packet, 1);
                stream.Write(packet, 0, packet.Length);
            }

            internal Signal Receive(int timeout = 6000)
            {
                client.ReceiveTimeout = timeout;
                byte[] packet = new byte[33];
                Read(packet, 0, packet.Length);
                byte[] tag = Sign(packet[0]);
                int diff = 0;
                for (int i = 0; i < tag.Length; i++) diff |= tag[i] ^ packet[i + 1];
                if (diff != 0) throw new IOException("联机控制消息验证失败。");
                return (Signal)packet[0];
            }

            public void Dispose() { client.Close(); mac.Dispose(); }
        }

        private static string TransferId(int pid, string ip)
        {
            var room = control;
            Peer peer;
            return room != null && !room.Closed && room.Pid == pid && room.Guests.TryGetValue(ip, out peer)
                ? peer.Id : "";
        }

        // Called with Operation held. Repeated Host/Join calls reuse the same channel.
        private static void StartRoomControl(string directory)
        {
            roomNotice = null;
            try
            {
                string path = Path.Combine(directory, "session.json");
                var session = Json.Obj(Json.Parse(File.ReadAllText(path)));
                var current = control;
                if (current != null && current.Pid == IntValue(session["pid"]) && !current.Closed) return;
                EndRoomControl(false);
                var room = new RoomControl(session, path);
                control = room;
                if (Json.Str(session["role"]) == "host") _ = ServeRoom(room);
                else _ = Task.Run(() => WatchHost(room));
            }
            catch (Exception ex) { Geode.Core.Log.Warn("[multiplayer] 房间控制未启动：" + ex.GetType().Name); }
        }

        private static void EndRoomControl(bool dissolve)
        {
            var room = control;
            control = null;
            if (room == null) return;
            if (dissolve && !room.Guests.IsEmpty)
            {
                // Notify before the heartbeat loop closes its sockets. Keep exit
                // bounded even when an individual route is already dead.
                var notices = room.Guests.Values.Select(peer => Task.Run(() =>
                {
                    lock (peer) { try { peer.Send(Signal.Dissolve); } catch { } }
                })).ToArray();
                Task.WaitAll(notices, 700);
                Thread.Sleep(150);
            }
            room.Closed = true;
            room.Listener?.Stop();
        }

        private static async Task ServeRoom(RoomControl room)
        {
            while (!room.Closed)
            {
                var listener = new TcpListener(IPAddress.Loopback, room.Port);
                room.Listener = listener;
                try
                {
                    listener.Start(32);
                    while (!room.Closed)
                    {
                        var socket = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                        if (room.Closed || Volatile.Read(ref room.Connections) >= 254) { socket.Close(); continue; }
                        Interlocked.Increment(ref room.Connections);
                        _ = Task.Run(() => ServeGuest(room, socket));
                    }
                }
                catch (Exception ex) when (ex is SocketException || ex is ObjectDisposedException)
                {
                    if (!room.Closed) await Task.Delay(1500).ConfigureAwait(false);
                }
                finally { listener.Stop(); }
            }
        }

        private static async Task ServeGuest(RoomControl room, TcpClient socket)
        {
            try
            {
                using (socket)
                using (var peer = new Peer(socket, room))
                {
                    if (peer.EnvironmentLink) { ServeEnvironment(room, peer); return; }
                    if (peer.TableLink != null) { ServeTable(room, peer); return; }
                    peer.Send(Signal.Ping);
                    if (peer.Receive() != Signal.Pong || room.Closed || !room.Guests.TryAdd(peer.Ip, peer)) return;
                    try
                    {
                        while (!room.Closed)
                        {
                            await Task.Delay(1800).ConfigureAwait(false);
                            lock (peer)
                            {
                                if (room.Closed) break;
                                peer.Send(Signal.Ping);
                                if (peer.Receive() != Signal.Pong) break;
                            }
                        }
                    }
                    finally { Peer removed; room.Guests.TryRemove(peer.Ip, out removed); }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is SocketException || ex is ObjectDisposedException) { }
            finally { Interlocked.Decrement(ref room.Connections); }
        }

        internal static object Transfer(Dictionary<string, object> body)
        {
            if (!Operation.Wait(0)) throw new InvalidOperationException("联机操作进行中，请稍候。");
            try
            {
                var room = control;
                string id = Json.Str(Json.Pick(body, "transferId"));
                if (shuttingDown || room == null || room.Closed || Json.Str(room.Session["role"]) != "host")
                    throw new InvalidOperationException("仅当前房主可以转移房间。");
                var target = room.Guests.Values.FirstOrDefault(p => p.Id == id);
                var status = ReadLocalStatus(DataDirectory());
                if (target == null || !Json.Arr(status["players"]).Any(m => Json.Str(Json.Pick(Json.Obj(m), "transferId")) == id))
                    throw new InvalidOperationException("该房客已离线或不支持转移，请重新选择。");
                lock (target)
                {
                    if (shuttingDown || TransferId(room.Pid, target.Ip) != id)
                        throw new InvalidOperationException("房间状态已变化，请刷新后重试。");
                    try
                    {
                        target.Send(Signal.Promote);
                        if (target.Receive(16000) != Signal.Ready || shuttingDown) throw new IOException();
                        target.Send(Signal.Commit);
                        if (target.Receive() != Signal.Done) throw new IOException();
                    }
                    catch (Exception e) when (e is IOException || e is ObjectDisposedException || e is SocketException)
                    {
                        throw new InvalidOperationException("未收到接任确认，请检查对方的联机状态。");
                    }
                }
                EndRoomControl(false);
                StopModuleProcesses(EnsureModule(), true);
                lock (SessionGate) File.Delete(room.FileName);
                roomNotice = "房主已转移，你已退出房间。";
                return Status();
            }
            finally { Operation.Release(); }
        }

        private static async Task WatchHost(RoomControl room)
        {
            int forward = 0;
            var missing = new Stopwatch();
            while (!room.Closed && !shuttingDown)
            {
                try
                {
                    if (forward == 0)
                    {
                        int port = FindFreeLocalPort();
                        RoomCli(room.Session, "port-forward add tcp 127.0.0.1:" + port + " " + HostIp + ":" + room.Port);
                        forward = port;
                    }
                    using (var socket = new TcpClient())
                    {
                        await socket.ConnectAsync(IPAddress.Loopback, forward).ConfigureAwait(false);
                        using (var peer = new Peer(socket, room, Json.Str(room.Session["guestIp"])))
                        {
                            room.Forward = forward;
                            room.HostLink = peer;
                            while (!room.Closed && !shuttingDown)
                            {
                                var signal = peer.Receive(9500);
                                missing.Reset();
                                if (signal == Signal.Ping) peer.Send(Signal.Pong);
                                else if (signal == Signal.Dissolve)
                                {
                                    await LeaveClosedRoom(room).ConfigureAwait(false);
                                    return;
                                }
                                else if (signal == Signal.Promote)
                                {
                                    if (TakeOwnership(room, peer)) return;
                                    break;
                                }
                                else break;
                            }
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is SocketException || ex is ObjectDisposedException) { }
                finally { room.HostLink = null; }
                if (room.Closed || shuttingDown) return;
                // On abrupt exit or an older host, require sustained absence of .1,
                // not a single dropped heartbeat or a failed CLI query.
                try
                {
                    bool present = Json.Arr(Json.Parse(QueryRoomRoutes(room.Session))).Any(raw =>
                        Json.Str(Json.Pick(Json.Obj(raw), "ipv4")).Split('/')[0] == HostIp);
                    if (present) missing.Reset();
                    else if (!missing.IsRunning) missing.Start();
                    else if (missing.Elapsed.TotalSeconds >= 25)
                    {
                        await LeaveClosedRoom(room).ConfigureAwait(false);
                        return;
                    }
                }
                catch (Exception) { missing.Reset(); }
                await Task.Delay(2000).ConfigureAwait(false);
            }
        }

        private static async Task LeaveClosedRoom(RoomControl room)
        {
            await Operation.WaitAsync().ConfigureAwait(false);
            try
            {
                if (shuttingDown || room != control) return;
                StopModuleProcesses(EnsureModule(), true);
                lock (SessionGate) File.Delete(room.FileName);
                EndRoomControl(false);
                roomNotice = "房主已离开，房间已解散。";
            }
            catch (Exception ex) { Geode.Core.Log.Warn("[multiplayer] 解散房间清理失败：" + ex.GetType().Name); }
            finally { Operation.Release(); }
        }

        // The module's "host" command always generates a new network. Start its
        // same packaged core with the original room instead, keeping the invite
        // and the other guests' .1 forwarding rules valid. Never accept arguments
        // or a process path from a control packet.
        private static Process StageHost(Dictionary<string, object> session, out string connector)
        {
            var room = Json.Obj(session["room"]);
            string name = Json.Str(room["room"]), secret = Json.Str(room["secret"]);
            Uri relay;
            if (!Regex.IsMatch(name, @"^mc-[a-f0-9]{16}$") || !Regex.IsMatch(secret, @"^[a-f0-9]{64}$")
                || !Uri.TryCreate(Json.Str(room["relay"]), UriKind.Absolute, out relay)
                || relay.Scheme != "tcp" || relay.Port < 1 || relay.UserInfo.Length != 0)
                throw new InvalidDataException("房间信息无效。");
            connector = QuoteArgument(relay.GetLeftPart(UriPartial.Authority));
            string core = Path.Combine(EnsureModule(), "tools", "easytier-" + EasyTierVersion, "easytier-core.exe");
            int port = FindFreeLocalPort(), rpc;
            do { rpc = FindFreeLocalPort(); } while (rpc == port);
            var args = new List<string> {
                "--network-name", name, "--network-secret", secret, "--ipv4", HostIp, "--no-tun", "true",
                "--listeners", "tcp://0.0.0.0:" + port, "udp://0.0.0.0:" + port,
                "--disable-ipv6", "true", "--bind-device", "false", "--stun-servers-v6",
                "--latency-first", "true",
                "--hostname", Environment.MachineName, "--rpc-portal", "127.0.0.1:" + rpc,
                "--console-log-level", "warn", "--file-log-level", "warn", "--file-log-dir", Path.Combine(DataDirectory(), "logs")
            };
            if (IsTrue(Json.Pick(room, "relayOnly"))) args.AddRange(new[] { "--disable-p2p", "true" });
            session["role"] = "host";
            session["rpcPort"] = rpc;
            session["listenPort"] = port;
            session["corePath"] = core;
            session.Remove("guestIp");
            session.Remove("localPort");
            return Process.Start(new ProcessStartInfo(core, string.Join(" ", args.Select(QuoteArgument)))
            {
                WorkingDirectory = DataDirectory(), UseShellExecute = false, CreateNoWindow = true
            });
        }

        private static bool TakeOwnership(RoomControl room, Peer peer)
        {
            if (!Operation.Wait(0)) { peer.Send(Signal.Failed); return false; }
            Process staged = null;
            string temp = room.FileName + ".next";
            bool committed = false;
            try
            {
                if (shuttingDown || control != room) return false;
                var session = new Dictionary<string, object>(room.Session);
                // Do not advertise a second .1 during negotiation: it could
                // redirect our own acknowledgement away from the outgoing host.
                string connector;
                staged = StageHost(session, out connector);
                session["pid"] = staged.Id;
                session["startedAt"] = DateTime.UtcNow.ToString("o");
                session["processStartedAt"] = staged.StartTime.ToUniversalTime().Ticks.ToString();
                var wait = Stopwatch.StartNew();
                bool ready = false;
                while (!staged.HasExited && !shuttingDown && wait.ElapsedMilliseconds < 10000)
                {
                    Thread.Sleep(250);
                    try
                    {
                        ready = Json.Arr(Json.Parse(QueryRoomRoutes(session))).Any(raw =>
                            Json.Str(Json.Pick(Json.Obj(raw), "ipv4")).Split('/')[0] == HostIp);
                        if (ready) break;
                    }
                    catch (IOException) { }
                }
                if (!ready || shuttingDown) throw new IOException("房主网络暂未就绪");
                File.WriteAllText(temp, Json.Stringify(session), new UTF8Encoding(false));
                peer.Send(Signal.Ready);
                if (peer.Receive() != Signal.Commit || shuttingDown || staged.HasExited) return false;
                RoomCli(session, "connector add " + connector);
                lock (SessionGate) File.Replace(temp, room.FileName, null);
                committed = true;
                peer.Send(Signal.Done);
                Thread.Sleep(400);
            }
            catch (Exception ex)
            {
                Geode.Core.Log.Warn("[multiplayer] 接任房主：" + ex.GetType().Name);
                if (!committed) try { peer.Send(Signal.Failed); } catch { }
            }
            finally
            {
                try
                {
                    if (committed)
                    {
                        EndRoomControl(false);
                        using (var old = Process.GetProcessById(room.Pid))
                        {
                            if (!old.HasExited && old.StartTime.ToUniversalTime().Ticks.ToString() == Json.Str(room.Session["processStartedAt"])
                                && string.Equals(old.MainModule.FileName, staged.MainModule.FileName, StringComparison.OrdinalIgnoreCase))
                                old.Kill();
                        }
                    }
                    else if (staged != null && !staged.HasExited) staged.Kill();
                }
                catch (Exception ex) { Geode.Core.Log.Warn("[multiplayer] 清理交接进程：" + ex.GetType().Name); }
                staged?.Dispose();
                if (committed) StartRoomControl(DataDirectory());
                try { File.Delete(temp); } catch { }
                Operation.Release();
            }
            return committed;
        }
    }
}
