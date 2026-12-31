using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Pel
{
    internal static class GameCrashArtifacts
    {
        private static readonly Regex ReportPath = new Regex(
            @"(?im)^.*?(?:Crash report saved to(?: file)?|Crash report has been saved to|This crash report has been saved to):?\s*(?<path>[^\r\n]+?\.txt)\s*[""']?\s*$",
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(120));

        internal static string ReadLog(string path, int headBytes, int tailBytes)
        {
            if (string.IsNullOrWhiteSpace(path)) return "";
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    long length = stream.Length;
                    var result = new StringBuilder();
                    using (var reader = new StreamReader(stream, Encoding.UTF8, true, 4096, true))
                    {
                        int count = length <= headBytes + tailBytes ? headBytes + tailBytes : headBytes;
                        var buffer = new char[count];
                        result.Append(buffer, 0, reader.ReadBlock(buffer, 0, count));
                    }
                    if (length > headBytes + tailBytes)
                    {
                        stream.Position = length - tailBytes;
                        using (var reader = new StreamReader(stream, Encoding.UTF8))
                        {
                            reader.ReadLine();
                            var buffer = new char[tailBytes];
                            int read = reader.ReadBlock(buffer, 0, buffer.Length);
                            result.Append("\n[中间日志已截断]\n").Append(buffer, 0, read);
                        }
                    }
                    return result.ToString();
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException || e is NotSupportedException)
            { return ""; }
        }

        internal static string ReadRelated(string log, string gameDir, long startedAt, int pid)
        {
            if (string.IsNullOrWhiteSpace(gameDir) || startedAt <= 0) return "";
            try
            {
                string root = Path.GetFullPath(gameDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                DateTime start = DateTimeOffset.FromUnixTimeMilliseconds(startedAt).UtcDateTime;
                var artifacts = new StringBuilder();
                // Only accept a Minecraft report explicitly named by this launch, not the newest
                // report in a shared directory. A second process may have crashed there.
                var candidates = (log ?? "").Split('\n').Where(line => line.Length <= 4096 &&
                    line.IndexOf("crash report", StringComparison.OrdinalIgnoreCase) >= 0)
                    .Reverse().Take(12);
                var matches = candidates.Select(line => ReportPath.Match(line)).Where(match => match.Success).ToArray();
                foreach (var match in matches)
                {
                    string path = match.Groups["path"].Value.Trim().Trim('"', '\'');
                    path = path.Replace("#@!@#", "").Trim().Trim('"', '\'');
                    if (!Path.IsPathRooted(path))
                        path = Path.Combine(root, path);
                    path = Path.GetFullPath(path);
                    if (!string.Equals(Path.GetDirectoryName(path), Path.Combine(root, "crash-reports"), StringComparison.OrdinalIgnoreCase)
                        || !Path.GetFileName(path).StartsWith("crash-", StringComparison.OrdinalIgnoreCase)) continue;
                    var text = ReadCurrent(path, root, start);
                    if (!text.TrimStart().StartsWith("---- Minecraft Crash Report ----", StringComparison.Ordinal)) continue;
                    artifacts.Append("\n--- 本次 Minecraft 崩溃报告 ---\n").Append(text);
                    break;
                }
                if (pid > 0)
                {
                    string file = Path.Combine(root, "hs_err_pid" + pid.ToString(CultureInfo.InvariantCulture) + ".log");
                    string text = ReadCurrent(file, root, start);
                    if (text.IndexOf("A fatal error has been detected by the Java Runtime Environment", StringComparison.OrdinalIgnoreCase) >= 0
                        || text.IndexOf("There is insufficient memory for the Java Runtime Environment", StringComparison.OrdinalIgnoreCase) >= 0)
                        artifacts.Append("\n--- 本次 JVM 原生错误报告 ---\n").Append(text);
                }
                return artifacts.ToString();
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException
                || e is NotSupportedException || e is RegexMatchTimeoutException) { return ""; }
        }

        private static string ReadCurrent(string path, string root, DateTime start)
        {
            // Don't follow reparse points, or read files predating or unrelated to this run.
            var file = new FileInfo(path);
            if (!file.Exists || file.LastWriteTimeUtc < start || (file.Attributes & FileAttributes.ReparsePoint) != 0)
                return "";
            for (var directory = file.Directory; directory != null; directory = directory.Parent)
            {
                if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) return "";
                if (string.Equals(directory.FullName.TrimEnd(Path.DirectorySeparatorChar), root, StringComparison.OrdinalIgnoreCase))
                    return ReadLog(path, 96 * 1024, 48 * 1024);
            }
            return "";
        }
    }
}
