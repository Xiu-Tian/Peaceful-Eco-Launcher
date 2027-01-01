using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using Geode.Core;
using Microsoft.Win32.SafeHandles;

namespace Pel
{
    internal static partial class MultiplayerService
    {
        // An authenticated environment side connection carries one range, never an arbitrary path.
        // A separate MAC per block includes its absolute offset, even after 256 blocks.
        private const int JarBlockSize = 64 * 1024;

        private sealed partial class Peer
        {
            internal void SendJar(FileStream input, Func<bool> allowed)
            {
                client.SendTimeout = 10000;
                byte[] buffer = new byte[8 + JarBlockSize + 32];
                while (input.Position < input.Length && allowed())
                {
                    long position = input.Position;
                    int size = (int)Math.Min(JarBlockSize, input.Length - position);
                    BitConverter.GetBytes(position).CopyTo(buffer, 0);
                    for (int done = 0; done < size;)
                    {
                        int read = input.Read(buffer, 8 + done, size - done);
                        if (read == 0) throw new EndOfStreamException();
                        done += read;
                    }
                    mac.ComputeHash(buffer, 0, size + 8).CopyTo(buffer, size + 8);
                    stream.Write(buffer, 8, size + 32);
                }
            }

            internal void ReadJar(FileStream output, long total, Job job, Func<bool> active)
            {
                byte[] buffer = new byte[8 + JarBlockSize + 32];
                while (output.Position < total)
                {
                    job.Pump();
                    if (!active()) throw new InvalidOperationException("房间或共享状态已变更，已保留直传进度。");
                    long position = output.Position;
                    int size = (int)Math.Min(JarBlockSize, total - position);
                    BitConverter.GetBytes(position).CopyTo(buffer, 0);
                    Read(buffer, 8, size + 32);
                    byte[] tag = mac.ComputeHash(buffer, 0, size + 8);
                    int diff = 0;
                    for (int i = 0; i < tag.Length; i++) diff |= tag[i] ^ buffer[size + 8 + i];
                    if (diff != 0) throw new InvalidDataException("房主直传数据块校验失败。");
                    output.Write(buffer, 8, size);
                    job.AddBytes(size);
                    TransferMetrics.Network(size);
                }
            }
        }

        private static void ServeRoomJar(RoomControl room, Peer channel, Peer guest, Dictionary<string, object> request)
        {
            var state = room.EnvironmentState;
            var scan = state.Local;
            var grant = state.Granted;
            string hash = Json.Pick(request, "hash") as string;
            long offset = Json.Long(Json.Pick(request, "offset"), -1);
            bool Allowed() => !room.Closed && !shuttingDown && grant != null && state.Granted == grant
                && state.Allows(scan) && room.Guests.TryGetValue(guest.Ip, out var current) && current == guest;
            if (Json.Str(room.Session["role"]) != "host" || !Allowed() || scan.Revision != Json.Pick(request, "revision") as string)
            {
                channel.SendTable(new { status = "closed" });
                return;
            }
            var mod = scan.Data.mods.FirstOrDefault(m => m.hash == hash && m.id != "" && m.Sha1 != null);
            if (mod == null || mod.LocalName == null || !mod.LocalName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)
                || Path.GetFileName(mod.LocalName) != mod.LocalName || offset < 0 || offset >= mod.Size)
            {
                channel.SendTable(new { status = "missing" });
                return;
            }
            if (Interlocked.CompareExchange(ref guest.Uploading, 1, 0) != 0)
            {
                channel.SendTable(new { status = "busy" });
                return;
            }
            bool acquired = false, started = false;
            try
            {
                acquired = state.Uploads.Wait(0);
                if (!acquired) { channel.SendTable(new { status = "busy" }); return; }
                string folder = Path.Combine(scan.Target.GameDir, "mods");
                string path = Path.Combine(folder, mod.LocalName);
                using var pinned = new ModpackContentPath.PinnedDirectory(folder);
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException();
                using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                ModpackContentPath.VerifyHandle(input.SafeFileHandle, path, false);
                using var sha = SHA512.Create();
                if (input.Length != mod.Size || U.Hex(sha.ComputeHash(input)) != hash || !Allowed())
                    throw new IOException();
                input.Position = offset;
                started = true;
                channel.SendTable(new { status = "ok", hash, offset, size = input.Length });
                channel.SendJar(input, Allowed);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                if (!started) channel.SendTable(new { status = "missing" });
            }
            finally
            {
                if (acquired) state.Uploads.Release();
                Interlocked.Exchange(ref guest.Uploading, 0);
            }
        }

        private static bool CanReceiveJar(RoomControl room, ModUpdates.RoomPlan plan, Peer link)
        {
            var state = room.EnvironmentState;
            var local = state.Local;
            var remote = link?.Inventory;
            return control == room && !shuttingDown && !room.Closed && room.HostLink == link && link?.Id == plan.Peer
                && remote?.Direct == true && remote.Revision == plan.OtherRevision
                && local?.Target.Key == plan.Scan.Target.Key && local.Revision == plan.Scan.Revision;
        }

        private static void RequestRoomJar(RoomControl room, ModUpdates.RoomPlan plan, ModUpdates.RoomFile file,
            FileStream output, Job job)
        {
            var link = room.HostLink;
            if (!CanReceiveJar(room, plan, link)) throw new InvalidOperationException("房主直传已关闭或房间已切换，请重新检测。");
            long offset = output.Position;
            using var socket = new TcpClient();
            using var stop = job.CancellationToken.Register(socket.Close);
            socket.Connect(IPAddress.Loopback, room.Forward);
            using var channel = new Peer(socket, room, link.Ip, link, true);
            socket.ReceiveTimeout = 15000;
            channel.SendTable(new { kind = "room-jar-1", revision = plan.OtherRevision, hash = file.Strong, offset });
            var ack = channel.ReadTable();
            var status = Json.Pick(ack, "status") as string;
            if (status == "busy") throw new IOException("房主直传繁忙。");
            if (status != "ok") throw new InvalidOperationException("房主未开启直传或模组已变化，请重新检测。");
            if (Json.Long(Json.Pick(ack, "offset"), -1) != offset || Json.Long(Json.Pick(ack, "size")) != file.Size
                || Json.Pick(ack, "hash") as string != file.Strong) throw new InvalidDataException("直传文件信息不符。");
            channel.ReadJar(output, file.Size, job, () => CanReceiveJar(room, plan, link));
        }

        // FileStandardInfo.NumberOfLinks: never append to a checkpoint aliased to another file.
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass,
            [Out] byte[] buffer, int length);

        private static void ReceiveRoomJar(RoomControl room, ModUpdates.RoomPlan plan, ModUpdates.RoomFile file,
            string destination, Job job)
        {
            var localPath = Path.Combine(plan.Scan.Target.GameDir, "mods", file.Name);
            string part = DownloadResume.CachePath(localPath, "room-v1:" + file.Strong, file.Size);
            using var pin = new ModpackContentPath.PinnedDirectory(Path.GetDirectoryName(part));
            using var guard = new FileStream(part + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            if (File.Exists(part) && (File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("直传缓存不支持链接文件。");
            using var output = new FileStream(part, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            ModpackContentPath.VerifyHandle(output.SafeFileHandle, part, false);
            byte[] standard = new byte[24];
            if (!GetFileInformationByHandleEx(output.SafeFileHandle, 1, standard, standard.Length) || BitConverter.ToUInt32(standard, 16) != 1)
                throw new IOException("无法验证直传缓存文件。");
            if (output.Length > file.Size) output.SetLength(0);
            bool resumed = output.Length > 0;
            output.Position = output.Length;
            if (resumed)
            {
                var previous = FileTransfer.RestoredProgress.Value;
                try { FileTransfer.RestoredProgress.Value = true; job.AddBytes(output.Length); }
                finally { FileTransfer.RestoredProgress.Value = previous; }
            }
            int failures = 0;
            while (true)
            {
                job.Pump();
                if (output.Length < file.Size)
                {
                    job.Phase = (output.Length == 0 ? "房主直传：" : "房主直传 · 续传：") + file.Id;
                    try { RequestRoomJar(room, plan, file, output, job); }
                    catch (Exception ex) when (ex is SocketException || ex is IOException || ex is ObjectDisposedException)
                    {
                        job.CancellationToken.ThrowIfCancellationRequested();
                        output.Flush();
                        if (++failures > 3) throw new IOException("房主直传中断，进度已保留。重新点击「一键补齐」即可续传。", ex);
                        job.Phase = "正在重新连接房主（" + failures + "/3）：" + file.Id;
                        job.CancellationToken.WaitHandle.WaitOne(750 * failures);
                        continue;
                    }
                }
                job.Pump();
                output.Position = 0;
                using var sha = SHA512.Create();
                if (output.Length == file.Size && U.Hex(sha.ComputeHash(output)) == file.Strong) break;
                job.AddBytes(-output.Length);
                output.SetLength(0);
                if (!resumed) throw new InvalidDataException("房主直传 SHA-512 不匹配，已丢弃文件：" + file.Id);
                resumed = false; // Corrupted old checkpoint: allow one clean transfer.
            }
            job.Pump();
            output.Position = 0;
            using (var staged = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                output.CopyTo(staged);
            file.Checkpoint = part;
            job.AddFile(0);
        }
    }
}
