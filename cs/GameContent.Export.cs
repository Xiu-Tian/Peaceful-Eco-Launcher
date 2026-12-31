using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Windows.Forms;

namespace Pel
{
    internal static partial class GameContent
    {
        private static object ExportOption(Dictionary<string, object> body, string key)
        {
            return body != null && body.TryGetValue(key, out var value) ? value : null;
        }

        private static bool IsDisabledExportMod(string name)
        {
            return name.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".old", StringComparison.OrdinalIgnoreCase);
        }

        private static string DistributionForExport()
        {
            string path = Environment.GetEnvironmentVariable("PEL_DISTRIBUTION_EXE");
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path)) return path;
            throw new InvalidOperationException("当前运行方式不包含可分发的 PEL 启动器。请用打包后的 PEL 启动，再选择附带启动器。");
        }

        private static IEnumerable<string> ExportEntries(string root, string folder)
        {
            string dir = Path.Combine(root, folder);
            if (!Directory.Exists(dir) || (File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                return Enumerable.Empty<string>();
            return Directory.EnumerateFileSystemEntries(dir)
                .Where(path => (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
                .Select(Path.GetFileName)
                .Where(name => folder != "shaderpacks" || !name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase);
        }

        internal static object ExportChoices(Dictionary<string, object> body)
        {
            string id = Json.Str(ExportOption(body, "id"));
            if (string.IsNullOrWhiteSpace(id)) throw new InvalidOperationException("缺少版本 ID");
            var settings = Store.LoadSettings();
            var instance = Instances.Find(id);
            string dir = VersionLifecycle.CheckedDirectory(settings, id);
            var metadata = Json.Obj(Json.Parse(File.ReadAllText(Path.Combine(dir, id + ".json"), Encoding.UTF8)));
            string root = instance != null ? Store.VersionDir(settings, id)
                : Store.GameRoot(settings, id, Store.ResolveIndie(settings, id, metadata));
            var choices = new Dictionary<string, object>();
            foreach (string folder in new[] { "resourcepacks", "texturepacks", "shaderpacks", "saves" })
                choices[folder] = ExportEntries(root, folder).ToArray();
            choices["canBundleLauncher"] = File.Exists(Environment.GetEnvironmentVariable("PEL_DISTRIBUTION_EXE"));
            return choices;
        }

        internal static object SaveExportConfig(Dictionary<string, object> body)
        {
            var supplied = Json.Obj(ExportOption(body, "options"));
            if (supplied == null) throw new InvalidOperationException("缺少导出选项");
            var options = new Dictionary<string, object>();
            foreach (string key in new[] { "packName", "packVersion", "includeOptions", "includePersonal", "includeMods",
                "includeDisabledMods", "includeConfig", "includeResourcePacks", "includeShaderPacks", "includeShaderSettings",
                "includeScreenshots", "includeSaves", "includeServers", "bundleLauncher", "resourcepacks", "texturepacks", "shaderpacks", "saves" })
                if (supplied.TryGetValue(key, out var value)) options[key] = value;
            var config = Json.Stringify(new Dictionary<string, object> { { "format", "pel-export-config-v1" }, { "options", options } });
            using (var dialog = new SaveFileDialog
            {
                Title = "保存整合包导出配置", FileName = "pel-export-config.json", Filter = "JSON 配置 (*.json)|*.json",
                DefaultExt = "json", AddExtension = true, OverwritePrompt = true
            })
            {
                bool ok = dialog.ShowDialog() == DialogResult.OK;
                if (ok) File.WriteAllText(dialog.FileName, config, new UTF8Encoding(false));
                return new Dictionary<string, object> { { "ok", ok } };
            }
        }

        private static string[] SelectedExportEntries(string root, string folder, object selection)
        {
            var chosen = selection == null ? null : new HashSet<string>(Json.Arr(selection).Select(x => Json.Str(x)),
                StringComparer.OrdinalIgnoreCase);
            return ExportEntries(root, folder).Where(name => chosen == null || chosen.Contains(name)).ToArray();
        }

        private static void AddSelectedExportEntries(ZipArchive archive, string root, string folder, object selection,
            HashSet<string> skips)
        {
            foreach (string name in SelectedExportEntries(root, folder, selection))
            {
                string source = Path.Combine(root, folder, name);
                if (skips.Contains(source)) continue;
                string entry = "overrides/" + folder + "/" + name;
                if (Directory.Exists(source)) AddExportDirectory(archive, Path.Combine(root, folder), name, entry, skips);
                else AddExportFile(archive, source, entry);
            }
        }

        private static void AddSelectedShaderEntries(ZipArchive archive, string root, object selection, bool settings,
            HashSet<string> skips)
        {
            string[] names = SelectedExportEntries(root, "shaderpacks", selection);
            AddSelectedExportEntries(archive, root, "shaderpacks", names, skips);
            if (!settings) return;
            foreach (string name in names)
                AddExportFile(archive, Path.Combine(root, "shaderpacks", name + ".txt"),
                    "overrides/shaderpacks/" + name + ".txt");
        }

        private static void WriteExportBundle(string target, string inner, string launcher)
        {
            using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(output, ZipArchiveMode.Create, false, Encoding.UTF8))
            {
                AddExportFile(zip, launcher, "PeacefulEcoLauncher.exe");
                AddExportFile(zip, inner, "modpack.mrpack");
                using (var writer = new StreamWriter(zip.CreateEntry("安装说明.txt").Open(), new UTF8Encoding(true)))
                    writer.WriteLine("请解压整个 ZIP，启动 PeacefulEcoLauncher.exe，再在启动器中导入同目录的 modpack.mrpack。若已经安装 PEL，可以直接导入 modpack.mrpack。");
            }
        }
    }
}
