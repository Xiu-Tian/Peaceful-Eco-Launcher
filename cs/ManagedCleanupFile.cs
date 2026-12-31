using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Geode.Core;

namespace Pel
{
    // Callers must scope their own managed root and prove ownership of the file.
    // The final operation never deletes by name or changes file attributes.
    internal static class ManagedCleanupFile
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct FileInfoByHandle
        {
            internal FileAttributes Attributes;
            internal System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Modified;
            internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;

            internal long LastWrite => ((long)Modified.dwHighDateTime << 32) | (uint)Modified.dwLowDateTime;
            internal bool Plain => Links == 1 && (IndexHigh != 0 || IndexLow != 0)
                && (Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                    FileAttributes.ReadOnly | FileAttributes.System | FileAttributes.Offline)) == 0;

            internal bool SameFile(FileInfoByHandle before) => Plain && Volume == before.Volume
                && IndexHigh == before.IndexHigh && IndexLow == before.IndexLow
                && Creation.dwHighDateTime == before.Creation.dwHighDateTime
                && Creation.dwLowDateTime == before.Creation.dwLowDateTime && LastWrite == before.LastWrite
                && SizeHigh == before.SizeHigh && SizeLow == before.SizeLow;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
            uint mode, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfoByHandle info);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int infoClass,
            ref int disposition, uint size);

        internal static bool TryDelete(string absolutePath, DateTime modifiedBeforeUtc, Func<FileStream, bool> isManaged)
        {
            try
            {
                if (string.IsNullOrEmpty(absolutePath) || isManaged == null || !Path.IsPathRooted(absolutePath)
                    || !string.Equals(Path.GetFullPath(absolutePath), absolutePath, StringComparison.OrdinalIgnoreCase)
                    || absolutePath.StartsWith(@"\\", StringComparison.Ordinal) || absolutePath.IndexOf(':', 2) >= 0)
                    return false;
                const uint read = 0x80000000, deleteAndReadAttributes = 0x10080, shareRead = 1;
                const uint openExisting = 3, openReparsePoint = 0x00200000;
                string io = ModpackInstaller.ExtendedArchiveIoPath(absolutePath);
                using (new ModpackContentPath.PinnedDirectory(Path.GetDirectoryName(absolutePath)))
                {
                    FileInfoByHandle before;
                    // Version checks may need a second read handle. Block writes and renames
                    // throughout inspection, then require exclusive access to this exact file.
                    using (var file = CreateFileW(io, read, shareRead, IntPtr.Zero, openExisting, openReparsePoint, IntPtr.Zero))
                    {
                        if (file.IsInvalid || !GetFileInformationByHandle(file, out before) || !before.Plain
                            || before.LastWrite <= 0 || before.LastWrite >= modifiedBeforeUtc.ToFileTimeUtc()) return false;
                        ModpackContentPath.VerifyHandle(file, absolutePath, false);
                        using (var stream = new FileStream(file, FileAccess.Read))
                            if (!isManaged(stream)) return false;
                    }
                    using (var file = CreateFileW(io, deleteAndReadAttributes, 0, IntPtr.Zero, openExisting, openReparsePoint, IntPtr.Zero))
                    {
                        if (file.IsInvalid || !GetFileInformationByHandle(file, out var after) || !after.SameFile(before)) return false;
                        ModpackContentPath.VerifyHandle(file, absolutePath, false);
                        int delete = 1;
                        return SetFileInformationByHandle(file, 4 /* FileDispositionInfo */, ref delete, sizeof(int));
                    }
                }
            }
            catch (Exception) { return false; } // Unsafe, busy or unreadable: leave it for another pass.
        }
    }
}
