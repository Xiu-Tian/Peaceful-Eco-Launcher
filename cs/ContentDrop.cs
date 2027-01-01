using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;

namespace Pel
{
    // Only native drop paths reach this importer. Publish complete files/directories
    // by a non-overwriting move on the same volume as the instance.
    internal static class ContentDrop
    {
        private static readonly HashSet<string> PackMarkers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "modrinth.index.json", "mmc-pack.json", "manifest.json", "mcbbs.packmeta", "modpack.json" };

        internal sealed class Preview
        {
            public string name, kind = "", error = "";
        }

        // Read archive directories only. Never extract or execute dropped files for detection.
        internal static Preview Inspect(string source)
        {
            var item = new Preview { name = Path.GetFileName(source.TrimEnd(Path.DirectorySeparatorChar)) };
            try
            {
                RejectLink(source);
                if (Directory.Exists(source))
                {
                    if (Directory.Exists(Path.Combine(source, "shaders"))) item.kind = "shaderpacks";
                    else if (File.Exists(Path.Combine(source, "pack.mcmeta")) &&
                        (!Directory.Exists(Path.Combine(source, "data")) || Directory.Exists(Path.Combine(source, "assets"))))
                        item.kind = "resourcepacks";
                    else item.error = "未找到材质包或光影的根目录";
                    return item;
                }
                string ext = Path.GetExtension(source).ToLowerInvariant();
                if (ext != ".jar" && ext != ".zip") { item.error = "请选择 JAR 或 ZIP"; return item; }
                using (var zip = ZipFile.OpenRead(source))
                {
                    if (ext == ".jar")
                    {
                        string[] markers = { "fabric.mod.json", "quilt.mod.json", "META-INF/mods.toml",
                            "META-INF/neoforge.mods.toml", "mcmod.info", "optifine/Installer.class", "litemod.json" };
                        if (markers.Any(key => zip.GetEntry(key) != null) ||
                            zip.Entries.Any(e => e.Name.StartsWith("mod_", StringComparison.Ordinal) && e.Name.EndsWith(".class", StringComparison.Ordinal)))
                            item.kind = "mods";
                        else item.error = "未识别到模组信息，请确认不是普通 Java 程序";
                    }
                    else if (zip.Entries.Any(e => e.FullName.StartsWith("shaders/", StringComparison.Ordinal) && e.Name.Length > 0))
                        item.kind = "shaderpacks";
                    else if (zip.GetEntry("pack.mcmeta") != null)
                    {
                        if (zip.Entries.Any(e => e.FullName.StartsWith("data/", StringComparison.Ordinal)) &&
                            !zip.Entries.Any(e => e.FullName.StartsWith("assets/", StringComparison.Ordinal)))
                            item.error = "这是数据包，不是材质包";
                        else item.kind = "resourcepacks";
                    }
                    else if (zip.Entries.Any(e => PackMarkers.Contains(e.Name)))
                        item.kind = "modpack";
                    else item.error = "ZIP 根目录缺少 pack.mcmeta 或 shaders，请检查是否多套了一层目录";
                }
            }
            catch (Exception ex) { item.error = "无法读取文件：" + ex.Message; }
            return item;
        }

        internal sealed class Result
        {
            public string name;
            public bool ok;
            public string error = "";
            public string[] added = new string[0];
        }

        internal static List<Result> Import(string destination, string kind, string[] paths, int dataVersion)
        {
            if (paths == null || paths.Length == 0 || paths.Length > 100)
                throw new InvalidOperationException("每次请拖入 1–100 项");
            var results = new List<Result>();
            foreach (string source in paths)
            {
                var result = new Result();
                results.Add(result);
                try
                {
                    result.name = Path.GetFileName(source.TrimEnd(Path.DirectorySeparatorChar));
                    result.added = ImportOne(destination, kind, source, result.name, dataVersion);
                    result.ok = true;
                }
                catch (Exception ex) { result.error = ex.Message; }
            }
            return results;
        }

        private static void RejectLink(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("不能导入链接或联接目录");
        }

        internal static void CopyDirectory(string source, string target)
        {
            RejectLink(source);
            Directory.CreateDirectory(target);
            foreach (string file in Directory.EnumerateFiles(source))
            {
                RejectLink(file);
                File.Copy(file, Path.Combine(target, Path.GetFileName(file)), false);
            }
            foreach (string folder in Directory.EnumerateDirectories(source))
                CopyDirectory(folder, Path.Combine(target, Path.GetFileName(folder)));
        }

        private static string[] ImportOne(string destination, string kind, string source, string name, int dataVersion)
        {
            if (string.IsNullOrWhiteSpace(name) || name.StartsWith(".pel-", StringComparison.OrdinalIgnoreCase))
                throw new IOException("不支持此名称");
            bool folder = Directory.Exists(source);
            if (!folder && !File.Exists(source)) throw new IOException("文件不存在或无法访问");
            RejectLink(source);
            string root = Path.GetFullPath(destination).TrimEnd('\\');
            string full = Path.GetFullPath(source).TrimEnd('\\');
            if (string.Equals(Path.GetDirectoryName(full), root, StringComparison.OrdinalIgnoreCase))
                throw new IOException("已在目标目录中");
            if (folder && (root + "\\").StartsWith(full + "\\", StringComparison.OrdinalIgnoreCase))
                throw new IOException("不能将文件夹复制到自身");
            string ext = folder ? "" : Path.GetExtension(name).ToLowerInvariant();
            if (kind == "mods" && ext != ".jar") throw new IOException("模组需要 JAR 文件");
            if (kind == "screenshots" && !new[] { ".png", ".jpg", ".jpeg", ".webp" }.Contains(ext))
                throw new IOException("截图需要 PNG、JPG 或 WebP 文件");
            if (kind != "mods" && kind != "screenshots" && !folder && ext != ".zip")
                throw new IOException("请拖入 ZIP 或解压后的文件夹");

            Directory.CreateDirectory(root);
            RejectLink(root);
            if (kind == "saves" && !folder)
                return MapInstaller.Install(source, root, true, CancellationToken.None, null, dataVersion)
                    .Select(path => Path.GetFileName(path)).ToArray();

            string target = Path.Combine(root, name);
            if (kind == "mods" && (File.Exists(target) || Directory.Exists(target) ||
                File.Exists(target + ".disabled") || File.Exists(target + ".pel")))
                throw new IOException("同名模组已存在（含已禁用），已跳过");

            if (folder)
            {
                if (kind == "saves") MapInstaller.ValidateWorld(source, dataVersion, false);
                if (kind == "resourcepacks" && !File.Exists(Path.Combine(source, "pack.mcmeta")))
                    throw new IOException("材质包根目录缺少 pack.mcmeta");
                if (kind == "shaderpacks" && !Directory.Exists(Path.Combine(source, "shaders")))
                    throw new IOException("光影包根目录缺少 shaders 文件夹");
            }
            string stage = Path.Combine(root, ".pel-import-" + Guid.NewGuid().ToString("N"));
            try
            {
                if (folder) CopyDirectory(source, stage);
                else
                {
                    File.Copy(source, stage, false);
                    if (kind != "screenshots")
                    {
                        using (var zip = ZipFile.OpenRead(stage))
                        {
                            if (kind == "resourcepacks" && zip.GetEntry("pack.mcmeta") == null)
                                throw new IOException("材质包 ZIP 根目录缺少 pack.mcmeta");
                            if (kind == "shaderpacks" && !zip.Entries.Any(e => e.FullName.StartsWith("shaders/", StringComparison.Ordinal) && e.Name.Length > 0))
                                throw new IOException("光影包 ZIP 根目录缺少 shaders 内容");
                        }
                    }
                }
                int number = 2;
                string stem = folder ? name : Path.GetFileNameWithoutExtension(name);
                while (File.Exists(target) || Directory.Exists(target))
                {
                    if (kind == "mods") throw new IOException("同名模组已存在，已跳过");
                    target = Path.Combine(root, stem + " (" + number++ + ")" + (folder ? "" : Path.GetExtension(name)));
                }
                if (folder) Directory.Move(stage, target);
                else File.Move(stage, target);
                return new[] { Path.GetFileName(target) };
            }
            finally
            {
                if (Directory.Exists(stage)) Directory.Delete(stage, true);
                else if (File.Exists(stage)) File.Delete(stage);
            }
        }
    }
}
