using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Geode.Core;

namespace Pel
{
    // Keep downloads outside Java instances and the cache: Minecraft opens the file asynchronously.
    internal static class BedrockResourceInstall
    {
        private const string Kind = "bedrock-resource";
        internal static string DownloadDirectory => Path.Combine(Store.AppDir, "BedrockResources");

        internal static bool IsSupportedFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Length > 200 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || name != Path.GetFileName(name) || string.IsNullOrWhiteSpace(Path.GetFileNameWithoutExtension(name).Trim('.'))
                || Regex.IsMatch(name, @"\A(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[1-9¹²³]|LPT[1-9¹²³]) *\.",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return false;
            string ext = Path.GetExtension(name);
            return BedrockContent.IsImportExtension(ext) || ext.Equals(".zip", StringComparison.OrdinalIgnoreCase);
        }

        internal static object Start(Dictionary<string, object> body)
        {
            // The client chooses only the two IDs and whether to import. Never accept its URL, digest or path.
            var file = BedrockResourceCatalog.ResolveFile(Json.Str(Json.Pick(body, "projectId"), ""),
                Json.Str(Json.Pick(body, "fileId"), ""));
            string name = Json.Str(Json.Pick(file, "fileName"), "");
            string url = Json.Str(Json.Pick(file, "url"), "");
            string sha1 = Json.Str(Json.Pick(file, "sha1"), "");
            long size = Json.Long(Json.Pick(file, "size"));
            if (!IsSupportedFileName(name)) throw new InvalidDataException("不支持此基岩版资源的文件名或格式");
            if (string.IsNullOrWhiteSpace(url) || !LaunchDependencies.HasDigest(sha1) || size <= 0)
                return new { started = false, manualDownload = true, officialUrl = Json.Pick(file, "projectUrl"), fileName = name };
            Downloader.ValidateCurseForgeUrl(url);
            string title = Json.Str(Json.Pick(file, "title"), name);
            bool downloadOnly = Json.Bool(Json.Pick(body, "downloadOnly"));
            string destination = downloadOnly
                ? Json.Str(Json.Pick(body, "savePath"), "")
                : DownloadDirectory;
            if (string.IsNullOrWhiteSpace(destination) || !Path.IsPathRooted(destination))
                throw new InvalidDataException("请选择有效的资源保存文件夹");
            destination = Path.GetFullPath(destination);
            object Begin()
            {
                _ = Tasks.Run(Kind, title, tick => Download(name, url, sha1, size, downloadOnly, destination, tick, BedrockContent.OpenFile),
                    destination: destination, displayName: title);
                return new { started = true, task = Tasks.Current.ToJson() };
            }
            if (!Tasks.Busy) return Begin();
            int position = InstallQueue.Add(Kind, title, Begin);
            InstallQueue.Pump();
            return new { started = false, queued = true, position, task = Tasks.Current.ToJson() };
        }

        // Reuse only matching bytes. Preserve differently named versions and any user-edited file.
        private static string Destination(string folder, string name, string sha1, long size, out bool reuse)
        {
            string stem = Path.GetFileNameWithoutExtension(name);
            string ext = Path.GetExtension(name);
            for (int i = 1; i <= 100; i++)
            {
                Tasks.ThrowIfCancelled();
                string path = Path.Combine(folder, i == 1 ? name : stem + " (" + i + ")" + ext);
                if (Directory.Exists(path)) continue;
                reuse = File.Exists(path);
                if (!reuse || ((File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0
                    && FileTransfer.IsUsable(path, sha1, size))) return path;
            }
            throw new IOException("下载目录中存在过多同名文件，请先整理：" + name);
        }

        private static async Task<Dictionary<string, object>> Download(string name, string url, string sha1, long size,
            bool downloadOnly, string folder, Action<InstallProgress> tick, Action<string> open)
        {
            Directory.CreateDirectory(folder);
            if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("基岩版资源下载目录不能是符号链接");
            if (folder.Length + name.Length > 240) name = sha1 + Path.GetExtension(name);
            var job = new JavaProgressJob(name, tick);
            job.BeginPhase("校验基岩版资源", 1, size);
            string output = Destination(folder, name, sha1, size, out bool reuse);
            bool zip = name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
            if (zip && !downloadOnly)
            {
                // A previous automatic import may already have saved these bytes with the game extension.
                foreach (string ext in BedrockContent.ImportExtensions)
                {
                    string candidate = Destination(folder, Path.ChangeExtension(name, ext), sha1, size, out bool matched);
                    if (matched) { output = candidate; reuse = true; break; }
                }
            }
            string stage = Path.Combine(folder, ".pel-bedrock-" + sha1 + ".tmp");
            if (File.Exists(stage) || Directory.Exists(stage)) stage = Path.Combine(folder, ".pel-bedrock-" + Guid.NewGuid().ToString("N") + ".tmp");
            string warning = "";
            bool opened = false;
            try
            {
                if (!reuse)
                {
                    job.BeginPhase("下载基岩版资源 " + name, 1, size);
                    using (Tasks.Token.Register(job.Cancel))
                        await Downloader.DownloadFileAsync(new[] { url }, stage, sha1, size, job, true, null,
                            cancellationToken: Tasks.Token).ConfigureAwait(false);
                }
                Tasks.ThrowIfCancelled();
                tick(new InstallProgress { Phase = downloadOnly ? "保存基岩版资源" : "检查基岩版资源格式",
                    Done = 1, Total = 1, Bytes = size, TotalBytes = size, ByteTotalExact = true, OverallPercent = 99 });
                string source = reuse ? output : stage;
                if (!downloadOnly)
                {
                    string detected = DetectExtension(source, Tasks.Token);
                    if (detected == "")
                        warning = "文件已保存，未识别出可直接导入的基岩版资源，请按作者说明手动安装。";
                    else if (zip && !detected.Equals(Path.GetExtension(output), StringComparison.OrdinalIgnoreCase))
                        output = Destination(folder, Path.ChangeExtension(name, detected), sha1, size, out _);
                }
                Tasks.ThrowIfCancelled();
                if (!reuse) File.Move(stage, output); // Atomic, never overwrite an existing file.
                else if (source != output) File.Copy(source, output); // Keep the user's previously saved ZIP.
                Tasks.ThrowIfCancelled();
                Tasks.Current.Log("基岩版资源已保存：" + output);
                if (!downloadOnly && warning.Length == 0)
                {
                    try { open(output); opened = true; }
                    catch (Exception ex) { warning = "文件已保存，但未能交给 Minecraft 导入，请检查基岩版安装和文件关联：" + ex.Message; }
                }
                return new Dictionary<string, object> { { "id", opened ? "opened" : "saved" }, { "warning", warning } };
            }
            finally { if (!reuse) U.TryDelete(stage); }
        }

        // Inspect only; never unpack third-party entries into the game directory. A recognized ZIP
        // needs only the corresponding extension, so its original size and SHA-1 stay valid.
        private static string DetectExtension(string file, CancellationToken token)
        {
            try
            {
                using var zip = ZipFile.OpenRead(file);
                if (zip.Entries.Count > 200000) return "";
                long remaining = 20L * 1024 * 1024 * 1024;
                bool level = false, db = false, pack = false, template = false, addon = false;
                var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in zip.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    string path = MapInstaller.SafeRelative(entry.FullName).ToLowerInvariant();
                    if ((entry.ExternalAttributes >> 16 & 0xF000) == 0xA000
                        || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0
                        || !paths.Add(path) || entry.Length < 0 || entry.Length > remaining) return "";
                    remaining -= entry.Length;
                    if (entry.Length == 0) continue;
                    if (path == "level.dat") level = true;
                    else if (path.StartsWith("db/", StringComparison.Ordinal)) db = true;
                    else if (path == "manifest.json")
                    {
                        string type = ModuleType(entry);
                        pack = type.Length > 0;
                        template = type == "world_template";
                    }
                    else if (!addon && path.EndsWith("/manifest.json", StringComparison.Ordinal)
                        && path.IndexOf('/') == path.LastIndexOf('/')) addon = ModuleType(entry).Length > 0;
                    else if (!addon && !path.Contains("/") && (path.EndsWith(".mcpack") || path.EndsWith(".mcworld")))
                    {
                        using var nested = entry.Open();
                        addon = nested.ReadByte() == 'P' && nested.ReadByte() == 'K' && nested.ReadByte() == 3 && nested.ReadByte() == 4;
                    }
                }
                if (template) return ".mctemplate";
                if (level && db) return ".mcworld";
                if (pack) return ".mcpack";
                return addon ? ".mcaddon" : "";
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is NotSupportedException) { return ""; }
        }

        private static string ModuleType(ZipArchiveEntry entry)
        {
            if (entry.Length > 256 * 1024) return "";
            using var reader = new StreamReader(entry.Open());
            var buffer = new char[entry.Length + 1];
            int read = reader.ReadBlock(buffer, 0, buffer.Length);
            if (read == buffer.Length) return "";
            try
            {
                object data = Json.Parse(new string(buffer, 0, read));
                if (Json.Obj(Json.Pick(data, "header")) == null) return "";
                return Json.Str(Json.Pick(Json.Arr(Json.Pick(data, "modules")).FirstOrDefault(), "type"), "");
            }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException) { return ""; }
        }
    }
}
