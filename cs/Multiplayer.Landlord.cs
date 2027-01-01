using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Web.Script.Serialization;

namespace Pel
{
    internal static partial class MultiplayerService
    {
        private static readonly LandlordTable Practice = new LandlordTable();

        private sealed partial class Peer
        {
            internal readonly Peer TableLink;
            internal readonly bool EnvironmentLink;
            private int FrameLimit => EnvironmentLink ? 768 * 1024 : 4096;
            private readonly byte[] tableKey;

            // Each short-lived connection carries one request and one response.
            // Its key belongs to the authenticated control connection, not an IP.
            private byte[] TableTag(byte[] data)
            {
                var signed = new byte[data.Length + 1];
                signed[0] = (byte)sequence++;
                data.CopyTo(signed, 1);
                return mac.ComputeHash(signed);
            }

            internal void SendTable(object value)
            {
                byte[] data = Encoding.UTF8.GetBytes(Json.Stringify(value));
                if (data.Length > FrameLimit) throw new InvalidDataException();
                int prefix = EnvironmentLink ? 4 : 2;
                var packet = new byte[prefix + data.Length + 32];
                Array.Copy(BitConverter.GetBytes(data.Length), packet, prefix);
                data.CopyTo(packet, prefix);
                TableTag(data).CopyTo(packet, prefix + data.Length);
                stream.Write(packet, 0, packet.Length);
            }

            internal Dictionary<string, object> ReadTable()
            {
                var header = new byte[4];
                Read(header, 0, EnvironmentLink ? 4 : 2);
                int size = BitConverter.ToInt32(header, 0);
                if (size < 2 || size > FrameLimit) throw new InvalidDataException();
                var data = new byte[size];
                var tag = new byte[32];
                Read(data, 0, size);
                Read(tag, 0, tag.Length);
                var expected = TableTag(data);
                int diff = 0;
                for (int i = 0; i < tag.Length; i++) diff |= tag[i] ^ expected[i];
                if (diff != 0) throw new InvalidDataException();
                try
                {
                    var json = new JavaScriptSerializer { MaxJsonLength = FrameLimit, RecursionLimit = 6 };
                    return Json.Obj(json.DeserializeObject(Encoding.UTF8.GetString(data))) ?? throw new InvalidDataException();
                }
                catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException)
                {
                    throw new InvalidDataException();
                }
            }
        }

        private static void ServeTable(RoomControl room, Peer peer)
        {
            var body = peer.ReadTable();
            if (room.Closed || !room.Guests.TryGetValue(peer.Ip, out var current) || current != peer.TableLink) return;
            int number = IPAddress.Parse(peer.Ip).GetAddressBytes()[3];
            peer.SendTable(room.Tables.Request(current.Id, number, body));
        }

        internal static object Landlord(Dictionary<string, object> body)
        {
            var room = control;
            if (room == null || room.Closed) return Practice.Request("local", -1, body);
            if (Json.Str(room.Session["role"]) == "host") return room.Tables.Request("host", 1, body);
            var link = room.HostLink;
            if (link == null) throw new IOException("正在连接房主的牌桌。");
            using (var socket = new TcpClient())
            {
                socket.Connect(IPAddress.Loopback, room.Forward);
                using (var peer = new Peer(socket, room, link.Ip, link))
                {
                    // Never forward WebView metadata (paths, account, etc.) to a room.
                    peer.SendTable(new {
                        action = Json.Str(Json.Pick(body, "action"), "poll"), desk = Json.Long(Json.Pick(body, "desk")),
                        id = Json.Str(Json.Pick(body, "id")), revision = Json.Long(Json.Pick(body, "revision"), -1),
                        value = Json.Long(Json.Pick(body, "value"), -1), cards = Json.Arr(Json.Pick(body, "cards"))
                    });
                    var result = peer.ReadTable();
                    if (control != room || room.HostLink != link) throw new IOException("房间已切换。");
                    return result;
                }
            }
        }
    }
}
