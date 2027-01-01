using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Pel
{
    internal static partial class MultiplayerService
    {
        private sealed class RoomEnvironment
        {
            internal readonly SemaphoreSlim Wake = new SemaphoreSlim(0, 1);
            internal readonly Dictionary<string, RoomScan.Cached> Cache = new Dictionary<string, RoomScan.Cached>(StringComparer.OrdinalIgnoreCase);
            internal volatile ConfigurationTarget[] Targets = Array.Empty<ConfigurationTarget>();
            internal volatile RoomScan Local;
            internal volatile string Message;
            internal volatile string Selection;
            internal volatile int Generation;
            internal bool Started;
            internal ModUpdates.RoomPlan Plan;
            internal volatile RoomScan Granted;
            internal readonly SemaphoreSlim Uploads = new SemaphoreSlim(3, 3);

            internal bool Allows(RoomScan scan)
            {
                var granted = Granted;
                return granted != null && scan != null && Selection != null
                    && granted.Target.Key == scan.Target.Key && granted.Revision == scan.Revision;
            }
        }

        private sealed class SharedInventory
        {
            internal RoomInventory Data;
            internal string Revision;
            internal DateTime Received;
            internal bool Direct;
        }

        private sealed partial class Peer
        {
            internal volatile SharedInventory Inventory;
            internal string Acknowledged;
            internal int Uploading;
            internal SharedInventory Recent
            {
                get
                {
                    var value = Inventory;
                    return value != null && (DateTime.UtcNow - value.Received).TotalSeconds < 35 ? value : null;
                }
            }

            internal void AcceptInventory(Dictionary<string, object> frame)
            {
                string revision = Json.Pick(frame, "revision") as string;
                if (string.IsNullOrEmpty(revision)) { Inventory = null; return; }
                var old = Inventory;
                RoomInventory data;
                if (Json.Pick(frame, "inventory") != null)
                {
                    data = RoomInventory.Parse(frame["inventory"]);
                    if (data.Revision() != revision) throw new InvalidDataException();
                }
                else if (old != null && old.Revision == revision) data = old.Data;
                else { Inventory = null; return; }
                Inventory = new SharedInventory { Data = data, Revision = revision, Received = DateTime.UtcNow,
                    Direct = Json.Pick(frame, "direct") is bool enabled && enabled };
            }
        }

        // One authenticated side request per interval. Unchanged inventories cost only two digests.
        private static object InventoryFrame(RoomScan scan, string acknowledged, string seen, bool direct = false)
            => new { revision = scan?.Revision, inventory = scan?.Revision == acknowledged ? null : scan?.Data.Wire(), seen, direct };

        private static void ServeEnvironment(RoomControl room, Peer peer)
        {
            var frame = peer.ReadTable();
            if (room.Closed || !room.Guests.TryGetValue(peer.Ip, out var current) || current != peer.TableLink) return;
            var state = room.EnvironmentState;
            if (Json.Pick(frame, "kind") as string == "room-jar-1")
            {
                ServeRoomJar(room, peer, current, frame);
                return;
            }
            if (state.Selection != null) current.AcceptInventory(frame);
            else current.Inventory = null;
            var local = state.Local;
            peer.SendTable(InventoryFrame(local, Json.Pick(frame, "seen") as string, current.Inventory?.Revision, state.Allows(local)));
        }

        private static void ExchangeEnvironment(RoomControl room, Peer link)
        {
            using var socket = new TcpClient();
            socket.Connect(IPAddress.Loopback, room.Forward);
            using var peer = new Peer(socket, room, link.Ip, link, true);
            peer.SendTable(InventoryFrame(room.EnvironmentState.Local, link.Acknowledged, link.Inventory?.Revision));
            var result = peer.ReadTable();
            if (room.Closed || room.HostLink != link) return;
            link.Acknowledged = Json.Pick(result, "seen") as string;
            if (room.EnvironmentState.Selection != null) link.AcceptInventory(result);
            else link.Inventory = null;
        }

        private static ConfigurationTarget SelectTarget(ConfigurationTarget[] targets, string selection, string previousKey)
        {
            if (!string.IsNullOrEmpty(selection)) return targets.FirstOrDefault(t => t.Key == selection);
            lock (Launcher.Running)
            {
                var running = targets.Where(t => Launcher.Running.Values.Any(g =>
                    string.Equals(g.Version, t.Id, StringComparison.OrdinalIgnoreCase)
                    && ConfigurationTargets.SameDirectory(g.GameDir, t.StorageRoot)
                    && ConfigurationTargets.SameDirectory(g.WorkingDir, t.GameDir))).ToArray();
                if (Launcher.Running.Count != 0) return running.Length == 1 ? running[0] : null;
            }
            // Keep the identified instance when the player quits to apply the missing mods.
            if (!string.IsNullOrEmpty(previousKey)) return targets.FirstOrDefault(t => t.Key == previousKey);
            if (targets.Length == 1) return targets[0];
            var last = Store.LoadSettings().LastVersion;
            var candidates = targets.Where(t => t.Id == last).ToArray();
            return candidates.Length == 1 ? candidates[0] : null;
        }

        private static async Task MonitorEnvironment(RoomControl room)
        {
            var state = room.EnvironmentState;
            DateTime refresh = DateTime.MinValue;
            int previous = -1;
            string automaticKey = null;
            while (!room.Closed && control == room)
            {
                int generation = state.Generation;
                var selection = state.Selection;
                if (selection != null)
                {
                    RoomScan scan = null;
                    string message = "";
                    try
                    {
                        if (previous != generation || DateTime.UtcNow >= refresh)
                        {
                            if (previous != generation) state.Cache.Clear();
                            state.Targets = ConfigurationTargets.ReadAll().ToArray();
                            refresh = DateTime.UtcNow.AddSeconds(60);
                            previous = generation;
                        }
                        var target = SelectTarget(state.Targets, selection, automaticKey);
                        if (target == null) message = state.Targets.Length == 0 ? "没有可检测的 Java 实例" : "请指定联机实例";
                        else
                        {
                            scan = RoomScan.Read(target, state.Cache, () => room.Closed || state.Generation != generation);
                            if (selection == "" && scan.Running) automaticKey = target.Key;
                        }
                    }
                    catch (Exception ex) { message = "本机环境读取失败：" + ex.Message; }
                    lock (state)
                    {
                        if (generation != state.Generation || room.Closed) continue;
                        if (!state.Allows(scan)) state.Granted = null;
                        state.Local = scan;
                        state.Message = message;
                    }
                }
                else state.Cache.Clear();
                var link = room.HostLink;
                if (link != null && (selection != null || link.Acknowledged != null))
                {
                    try { ExchangeEnvironment(room, link); }
                    catch (Exception) { /* Legacy peers have no inventory channel. Do not interrupt the heartbeat. */ }
                }
                await state.Wake.WaitAsync(6500).ConfigureAwait(false);
            }
        }

        private static RoomControl CurrentRoom(Dictionary<string, object> body)
        {
            var room = control;
            if (room == null || room.Closed || SessionId(room.Session) != Json.Str(Json.Pick(body, "sessionId")))
                throw new InvalidOperationException("房间已变更或控制连接未就绪，请刷新状态。");
            return room;
        }

        private static Peer SelectedPeer(RoomControl room, Dictionary<string, object> body)
        {
            string id = Json.Str(Json.Pick(body, "peer"));
            return room.HostLink ?? room.Guests.Values.FirstOrDefault(p => p.Id == id);
        }

        internal static object EnvironmentRequest(Dictionary<string, object> body)
        {
            var room = CurrentRoom(body);
            var state = room.EnvironmentState;
            string selection = Json.Bool(Json.Pick(body, "share")) ? Json.Str(Json.Pick(body, "target"), "") : null;
            bool host = Json.Str(room.Session["role"]) == "host";
            lock (state)
            {
                if (state.Selection != selection || Json.Bool(Json.Pick(body, "refresh")))
                {
                    state.Local = null;
                    state.Granted = null;
                    state.Plan = null;
                    state.Selection = selection;
                    if (selection == null)
                    {
                        foreach (var guest in room.Guests.Values) guest.Inventory = null;
                        var link = room.HostLink;
                        if (link != null) link.Inventory = null;
                    }
                    state.Generation++;
                    state.Message = null;
                    if (!state.Started && selection != null)
                    {
                        state.Started = true;
                        _ = Task.Run(() => MonitorEnvironment(room));
                    }
                    else if (state.Wake.CurrentCount == 0) state.Wake.Release();
                }
                // An ordinary poll must never re-enable sharing after a rescan, handoff or instance change.
                if (host && Json.Pick(body, "setDirect") is bool grant)
                {
                    var active = state.Local;
                    if (grant && (active == null || active.Target.Key != Json.Str(Json.Pick(body, "key"))
                        || active.Revision != Json.Str(Json.Pick(body, "revision"))))
                        throw new InvalidOperationException("本机实例已变更，请重新确认房主直传。");
                    state.Granted = grant ? active : null;
                }
            }
            if (selection == null) return new { sharing = false };
            var local = state.Local;
            var peer = SelectedPeer(room, body);
            var remote = peer?.Recent;
            return new {
                targets = state.Targets.Select(t => new { key = t.Key, label = t.Id + " · " + t.StorageRoot }).ToArray(),
                message = state.Message ?? "正在检测本机环境…", scanning = state.Message == null,
                target = local?.Target.Key, name = local?.Target.Id, running = local?.Running,
                local = local?.Data, remote = remote?.Data, peer = peer?.Id,
                direct = host ? state.Allows(local) : remote?.Direct == true,
                revision = local?.Revision, otherRevision = remote?.Revision,
                diff = local == null || remote == null ? null : new RoomDifference(local, remote.Data)
            };
        }

        private static RoomScan CheckComparison(RoomControl room, Dictionary<string, object> body, out RoomDifference diff)
        {
            var local = room.EnvironmentState.Local;
            var peer = SelectedPeer(room, body);
            var remote = peer?.Recent;
            if (control != room || room.Closed || local == null || remote == null || peer.Id != Json.Str(Json.Pick(body, "peer"))
                || local.Target.Key != Json.Str(Json.Pick(body, "key")) || local.Revision != Json.Str(Json.Pick(body, "revision"))
                || remote.Revision != Json.Str(Json.Pick(body, "otherRevision")))
                throw new InvalidOperationException("联机环境已变化，请重新检测。");
            diff = new RoomDifference(local, remote.Data);
            if (diff.blocked != null || diff.missing.Count == 0) throw new InvalidOperationException(diff.blocked ?? "没有可补齐的模组。");
            return local;
        }

        internal static object PrepareEnvironment(Dictionary<string, object> body)
        {
            var room = CurrentRoom(body);
            var local = CheckComparison(room, body, out var diff);
            var plan = ModUpdates.ResolveRoom(local, diff.missing, room.HostLink?.Recent?.Direct == true);
            var state = room.EnvironmentState;
            lock (state)
            {
                CheckComparison(room, body, out _);
                plan.Peer = Json.Str(body["peer"]);
                plan.OtherRevision = Json.Str(body["otherRevision"]);
                if (plan.UsesDirect && room.HostLink?.Recent?.Direct != true)
                    throw new InvalidOperationException("房主已关闭直传，请重新核对清单。");
                state.Plan = plan;
            }
            return plan.Preview();
        }

        internal static object InstallEnvironment(Dictionary<string, object> body)
        {
            var room = CurrentRoom(body);
            var state = room.EnvironmentState;
            lock (state)
            {
                var local = CheckComparison(room, body, out _);
                var plan = state.Plan;
                if (plan == null || plan.Token != Json.Str(Json.Pick(body, "token")) || !Json.Bool(Json.Pick(body, "confirmed"))
                    || plan.Peer != Json.Str(body["peer"]) || plan.OtherRevision != Json.Str(body["otherRevision"])
                    || plan.Scan.Target.Key != local.Target.Key || plan.Scan.Revision != local.Revision
                    || DateTime.UtcNow > plan.Expires) throw new InvalidOperationException("补齐清单已失效，请重新确认。");
                if (plan.UsesDirect && (room.HostLink?.Recent?.Direct != true || Json.Pick(body, "acceptDirect") as bool? != true))
                    throw new InvalidOperationException("需要房主开启直传并由你确认接收房主文件。");
                state.Plan = null;
                ModUpdates.InstallRoom(plan, (file, path, job) => ReceiveRoomJar(room, plan, file, path, job));
                return new { started = true };
            }
        }
    }
}
