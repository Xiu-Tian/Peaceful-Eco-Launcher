using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Geode.Core;
using Microsoft.Win32.SafeHandles;

namespace Pel
{
    internal static class LandlordMusic
    {
        private const int MaxTracks = 64;
        private const long MaxTrackBytes = 64L * 1024 * 1024;
        private const long MaxScanBytes = 256L * 1024 * 1024;
        private static readonly HashSet<string> Extensions = new HashSet<string>(
            new[] { ".mp3", ".wav", ".m4a", ".aac", ".ogg", ".opus", ".flac", ".webm" },
            StringComparer.OrdinalIgnoreCase);

        // No remote catalog lookup: only direct children of the existing WebView
        // music mapping. Never pass local paths or song contents across the bridge.
        internal static object Library()
        {
            var tracks = new List<object>();
            try
            {
                var directory = Path.Combine(HomeMusicCache.MusicDirectory, "斗地主");
                if (directory.StartsWith(@"\\", StringComparison.Ordinal)
                    || new DriveInfo(Path.GetPathRoot(directory)).DriveType == DriveType.Network)
                    throw new IOException();
                using var pinned = new ModpackContentPath.PinnedDirectory(directory, create: true);
                long remaining = MaxScanBytes;
                int inspected = 0;
                foreach (var file in new DirectoryInfo(directory).EnumerateFiles())
                {
                    if (++inspected > 1024 || tracks.Count >= MaxTracks || remaining <= 0) break;
                    if (!Extensions.Contains(file.Extension)) continue;
                    try
                    {
                        string id = ContentId(file, ref remaining);
                        if (id != null) tracks.Add(new { name = file.Name, id });
                    }
                    // Locked or disappearing tracks should not disable the rest of the playlist.
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException)
            {
                throw new IOException("无法访问斗地主本地音乐目录，请检查文件夹权限及是否包含链接。");
            }
            return new { tracks };
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileInfoByHandle
        {
            internal FileAttributes Attributes;
            internal System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Modified;
            internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
            uint mode, uint flags, IntPtr template);
        [DllImport("kernel32.dll")]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfoByHandle info);

        private static string ContentId(FileInfo file, ref long remaining)
        {
            const FileAttributes skip = FileAttributes.Offline | FileAttributes.Directory |
                FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System;
            if ((file.Attributes & skip) != 0 || file.Length <= 0 || file.Length > MaxTrackBytes || file.Length > remaining)
                return null;
            const uint read = 0x80000000, shareRead = 1, openExisting = 3, openReparsePoint = 0x00200000;
            using var handle = CreateFileW(ModpackInstaller.ExtendedArchiveIoPath(file.FullName), read, shareRead,
                IntPtr.Zero, openExisting, openReparsePoint, IntPtr.Zero);
            if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info) || info.Links != 1 ||
                (info.Attributes & skip) != 0) return null;
            ModpackContentPath.VerifyHandle(handle, file.FullName, false);
            using var stream = new FileStream(handle, FileAccess.Read);
            if (stream.Length != file.Length) return null;
            remaining -= stream.Length;
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }
    }
}
