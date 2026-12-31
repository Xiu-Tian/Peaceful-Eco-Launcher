using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace Geode.Core
{
    // Only launcher-owned paths are reserved: mod-specific root folders remain supported.
    internal static class ModpackContentPath
    {
        internal const string DownloadDirectory = ".pel-pack-downloads";

        private static readonly HashSet<string> Reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".installing", ".pel", DownloadDirectory, "PEL", "Launcher", "instances", "versions",
            "libraries", "assets", "natives",
            "launcher_profiles.json", "launcher_accounts.json"
        };
        private static readonly Regex ShortName = new Regex(@"^(?=[^.]{1,8}(?:\.|$))[^.]+~[0-9]+(?:\.[^.]{1,3})?$", RegexOptions.CultureInvariant);

        internal static string Resolve(string root, string relative)
        {
            string normalized = (relative ?? "").Replace('\\', '/');
            var parts = normalized.Split('/');
            foreach (string part in parts)
            {
                var stem = part.Split('.')[0].TrimEnd().ToUpperInvariant();
                if (part.Length == 0 || part.EndsWith(".") || part.EndsWith(" ")
                    || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || ShortName.IsMatch(part)
                    || stem == "CON" || stem == "PRN" || stem == "AUX" || stem == "NUL"
                    || stem == "CONIN$" || stem == "CONOUT$"
                    || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
                        && "123456789¹²³".IndexOf(stem[3]) >= 0))
                    throw new IOException("整合包包含无效或含路径别名的文件名：" + relative);
            }
            var first = parts[0];
            string versionId = Path.GetFileName(Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar));
            if (Reserved.Contains(first) || first.StartsWith(".pel-", StringComparison.OrdinalIgnoreCase)
                || string.Equals(first, versionId + ".json", StringComparison.OrdinalIgnoreCase)
                || string.Equals(first, versionId + ".jar", StringComparison.OrdinalIgnoreCase)
                || string.Equals(first, versionId + "-natives", StringComparison.OrdinalIgnoreCase))
                throw new IOException("整合包不可写入启动器保留位置：" + relative);

            string prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string result = Path.GetFullPath(Path.Combine(root, normalized.Replace('/', Path.DirectorySeparatorChar)));
            if (!result.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                throw new IOException("整合包文件路径超出实例目录：" + relative);
            return result;
        }

        internal static void PublishDownload(string stagedFile, string destination)
        {
            using (var input = new FileStream(stagedFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                VerifyHandle(input.SafeFileHandle, stagedFile, false);
            using (var pinnedParent = new PinnedDirectory(Path.GetDirectoryName(destination), create: true))
            {
                File.Move(stagedFile, destination); // Never replace existing files.
                using (var output = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read))
                    VerifyHandle(output.SafeFileHandle, destination, false);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AttributeTag { public uint Attributes, Tag; }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
            uint mode, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass,
            out AttributeTag info, uint size);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint size, uint flags);

        internal static void VerifyHandle(SafeFileHandle handle, string expected, bool directory)
        {
            if (!GetFileInformationByHandleEx(handle, 9, out var tag, 8))
                throw new IOException("无法验证整合包文件属性", new Win32Exception(Marshal.GetLastWin32Error()));
            var attrs = (FileAttributes)tag.Attributes;
            if ((attrs & FileAttributes.ReparsePoint) != 0 || ((attrs & FileAttributes.Directory) != 0) != directory)
                throw new IOException("整合包目标包含重解析点或类型不匹配：" + expected);
            var buffer = new StringBuilder(Math.Min(32768, Math.Max(512, expected.Length + 24)));
            uint length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
            if (length == 0 || length >= buffer.Capacity
                || !string.Equals(buffer.ToString().TrimEnd('\\'), ModpackInstaller.ExtendedArchiveIoPath(expected).TrimEnd('\\'),
                    StringComparison.OrdinalIgnoreCase))
                throw new IOException("整合包文件实际位置与预期位置不一致：" + expected);
        }

        // Open one component at a time, without following reparse points or
        // sharing DELETE. A verified ancestor stays pinned until the write ends.
        internal sealed class PinnedDirectory : IDisposable
        {
            private readonly List<SafeFileHandle> handles = new List<SafeFileHandle>();

            internal PinnedDirectory(string directory, bool create = false)
            {
                try
                {
                    string full = Path.GetFullPath(directory);
                    var ancestors = new Stack<string>();
                    for (string p = full; !string.IsNullOrEmpty(p); p = Path.GetDirectoryName(p)) ancestors.Push(p);
                    while (ancestors.Count > 0)
                    {
                        string p = ancestors.Pop();
                        string io = ModpackInstaller.ExtendedArchiveIoPath(p);
                        if (create) Directory.CreateDirectory(p.Length >= 248 ? io : p);
                        var handle = CreateFileW(io, 0x80, 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
                        handles.Add(handle);
                        if (handle.IsInvalid)
                            throw new IOException("无法打开整合包目标目录：" + p, new Win32Exception(Marshal.GetLastWin32Error()));
                        VerifyHandle(handle, p, true);
                    }
                }
                catch { Dispose(); throw; }
            }

            public void Dispose()
            {
                for (int i = handles.Count - 1; i >= 0; i--) handles[i].Dispose();
                handles.Clear();
            }
        }
    }
}
