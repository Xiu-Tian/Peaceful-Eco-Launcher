using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Geode.Core;

namespace Pel
{
    internal static class InstanceLogs
    {
        private const int PreviewBytes = 192 * 1024;

        private static bool IsCapture(string name, string id, string gameDir)
        {
            if (string.IsNullOrEmpty(id)) return false;
            return Regex.IsMatch(name, "^" + Regex.Escape(id + "-" + GameLogClipboard.RootToken(gameDir))
                + @"-\d{4}-\d{2}-\d{2}-\d{6}(?:-[0-9a-f]{8})?\.log\z", RegexOptions.IgnoreCase);
        }

        private static bool IsAllowed(string name, string kind, string id, string gameDir)
        {
            if (string.IsNullOrEmpty(name) || name != Path.GetFileName(name) || name.EndsWith(".") ||
                name != name.Trim() || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
            if (kind == "capture") return IsCapture(name, id, gameDir);
            if (kind == "crash") return name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
                && name.StartsWith("crash-", StringComparison.OrdinalIgnoreCase);
            return kind == "game" && (name.EndsWith(".log", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".log.gz", StringComparison.OrdinalIgnoreCase));
        }

        private static string Folder(string root, string kind)
        {
            switch (kind)
            {
                case "game": return Path.Combine(root, "logs");
                case "crash": return Path.Combine(root, "crash-reports");
                case "capture": return LogPaths.Games;
                default: throw new IOException("未知的日志类型");
            }
        }

        private static bool NormalDirectory(string path)
        {
            for (string current = path; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            {
                string io = U.IoPath(current);
                if (!Directory.Exists(io) || (File.GetAttributes(io) & FileAttributes.ReparsePoint) != 0) return false;
            }
            return true;
        }

        internal static object List(string id)
        {
            string root = FolderAccess.PrepareVersionFolder(id, "game"), gameDir = Store.McDir;
            var files = new[] { "game", "crash", "capture" }.SelectMany(kind =>
            {
                string folder = Folder(root, kind);
                IEnumerable<FileInfo> entries = NormalDirectory(folder)
                    ? new DirectoryInfo(U.IoPath(folder)).EnumerateFiles() : Enumerable.Empty<FileInfo>();
                return entries.Where(f => IsAllowed(f.Name, kind, id, gameDir) && (f.Attributes & FileAttributes.ReparsePoint) == 0)
                    .Select(f => new { kind, name = f.Name, size = f.Length, modified = f.LastWriteTime.ToString("s") });
            }).OrderByDescending(f => f.modified, StringComparer.Ordinal).Take(200).ToArray();
            return new { files, hasGameFolder = NormalDirectory(Folder(root, "game")),
                hasCrashFolder = NormalDirectory(Folder(root, "crash")) };
        }

        internal static object Read(string id, string kind, string name)
        {
            string root = FolderAccess.PrepareVersionFolder(id, "game"), gameDir = Store.McDir;
            if (!IsAllowed(name, kind, id, gameDir)) throw new IOException("无效的日志文件");
            string folder = Folder(root, kind);
            if (!NormalDirectory(folder)) throw new DirectoryNotFoundException("日志目录不存在或不可访问");
            string path = U.IoPath(Path.Combine(folder, name));
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                throw new IOException("该日志文件不可读取");

            bool compressed = name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase);
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (!compressed) file.Position = Math.Max(0, file.Length - PreviewBytes);
                long start = file.Position;
                using (var data = compressed ? (Stream)new GZipStream(file, CompressionMode.Decompress) : file)
                {
                    var buffer = new byte[PreviewBytes + 1];
                    int length = 0, read;
                    while (length < buffer.Length && (read = data.Read(buffer, length, buffer.Length - length)) != 0) length += read;
                    int offset = 0;
                    if (start > 0)
                    {
                        int line = Array.IndexOf(buffer, (byte)'\n', 0, Math.Min(length, PreviewBytes));
                        offset = line >= 0 ? line + 1 : Math.Min(length, PreviewBytes);
                    }
                    string text = Encoding.UTF8.GetString(buffer, offset, Math.Min(length, PreviewBytes) - offset).TrimStart('\uFEFF');
                    return new { text = GameLogClipboard.Redact(text), truncated = start > 0 || length > PreviewBytes, compressed };
                }
            }
        }
    }
}

