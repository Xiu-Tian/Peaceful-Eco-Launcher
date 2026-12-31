using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Diagnostics;
using System.Threading.Tasks;

namespace Pel
{
    internal static class FolderAccess
    {
        public static async Task<object> RevealAsync(System.Collections.Generic.Dictionary<string, object> body)
        {
            string target = Json.Str(Json.Pick(body, "path"));
            try
            {
                string kind = Json.Str(Json.Pick(body, "folderKind"));
                if (!string.IsNullOrEmpty(kind)) target = PrepareVersionFolder(Json.Str(Json.Pick(body, "versionId")), kind);
                target = ValidateTarget(target);
                await OpenAsync(target).ConfigureAwait(false);
                return new { ok = true, path = target };
            }
            catch (Exception ex)
            {
                return new { ok = false, missing = ex is FileNotFoundException || ex is DirectoryNotFoundException,
                    path = target, reason = ex.GetBaseException().Message };
            }
        }
        internal static string ValidateTarget(string target)
        {
            if (string.IsNullOrWhiteSpace(target) || !Path.IsPathRooted(target) || target.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
                throw new ArgumentException("无效路径：请提供完整的文件或目录路径");
            target = Path.GetFullPath(target);
            try
            {
                var attributes = File.GetAttributes(target);
                if ((attributes & FileAttributes.Directory) != 0)
                { using (var entries = Directory.EnumerateFileSystemEntries(target).GetEnumerator()) entries.MoveNext(); }
                else { using (File.Open(target, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) { } }
            }
            catch (UnauthorizedAccessException) { throw new UnauthorizedAccessException("没有权限访问目标路径：" + target); }
            catch (FileNotFoundException) { throw new FileNotFoundException("目标文件或目录不存在：" + target); }
            catch (DirectoryNotFoundException) { throw new DirectoryNotFoundException("目标文件或目录不存在：" + target); }
            return target;
        }
        public static Task OpenAsync(string target) { return RunShellHelper(target, "--open-folder"); }
        public static Task OpenUrlAsync(string target) { return RunShellHelper(target, "--open-url"); }
        private static async Task RunShellHelper(string target, string mode)
        {
            // Keep Shell activation outside the WebView2 host, using this EXE's
            // small STA helper mode. The encoded argument contains data, not code.
            var info = new ProcessStartInfo(Assembly.GetExecutingAssembly().Location,
                mode + " " + Convert.ToBase64String(Encoding.UTF8.GetBytes(target)))
            {
                UseShellExecute = false, CreateNoWindow = true,
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                RedirectStandardError = true,
            };
            Process helper;
            try { helper = Process.Start(info); }
            catch (Exception ex) { throw new IOException("启动目录助手失败：" + ex.Message); }
            using (var process = helper)
            {
                var error = process.StandardError.ReadToEndAsync();
                if (!await Task.Run(() => process.WaitForExit(15000)).ConfigureAwait(false))
                {
                    try { process.Kill(); } catch { }
                    throw new IOException("打开目录超时，请确认资源管理器是否正常响应");
                }
                var message = await error.ConfigureAwait(false);
                if (process.ExitCode != 0) throw new IOException(string.IsNullOrWhiteSpace(message)
                    ? "Windows 无法打开目录（错误码 " + process.ExitCode + "）" : "目录助手：" + message.Trim());
            }
        }
        public static string PrepareVersionFolder(string id, string kind)
        {
            if (string.IsNullOrWhiteSpace(id) || id == "." || id == ".." || id != id.Trim() || id.EndsWith(".") || id != Path.GetFileName(id) || id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new InvalidOperationException("无效的游戏版本名称");
            var settings = Store.LoadSettings();
            var version = Store.VersionDir(settings, id);
            var manifest = Path.Combine(version, id + ".json");
            if (!Directory.Exists(version) || !File.Exists(manifest))
                throw new DirectoryNotFoundException("当前游戏版本已不存在，请刷新游戏列表");
            var data = Json.Obj(Json.Parse(File.ReadAllText(manifest, Encoding.UTF8)));
            var root = Store.GameRoot(settings, id, Store.ResolveIndie(settings, id, data));
            string target;
            switch (kind)
            {
                case "game": target = root; break;
                case "versions": target = Store.VersionsDir(settings); break;
                case "logs": case "crash-reports": case "mods": case "saves": case "resourcepacks":
                    target = Path.Combine(root, kind); break;
                default: throw new InvalidOperationException("不支持的游戏目录类型");
            }
            // Reveal never creates game directories.
            return Path.GetFullPath(target);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHParseDisplayName(string name, IntPtr bindContext, out IntPtr pidl, uint attributes, out uint resultAttributes);
        [DllImport("shell32.dll")]
        private static extern int SHOpenFolderAndSelectItems(IntPtr pidl, uint count, IntPtr children, uint flags);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr ShellExecuteW(IntPtr hwnd, string operation, string file, string parameters, string directory, int showCommand);

        [DllImport("ole32.dll")] private static extern int CoInitializeEx(IntPtr reserved, uint mode);
        [DllImport("ole32.dll")] private static extern void CoUninitialize();

        public static void Open(string target)
        {
            target = Path.GetFullPath(target);
            bool directory = Directory.Exists(target);
            if (!directory && !File.Exists(target)) throw new FileNotFoundException("目标路径不存在", target);
            if (directory)
            {
                // Ask the Windows Shell to open this folder. Do not launch
                // explorer.exe directly: on some systems that creates a second
                // Explorer process and fails during its initialization (0xc0000142).
                int folderInitialized = CoInitializeEx(IntPtr.Zero, 2);
                Marshal.ThrowExceptionForHR(folderInitialized);
                try
                {
                    IntPtr result = ShellExecuteW(IntPtr.Zero, "open", target, null, null, 1);
                    long shellResult = result.ToInt64();
                    if (shellResult <= 32)
                        throw new IOException("Windows Shell 无法打开目录（错误码 " + shellResult + "）");
                }
                finally { CoUninitialize(); }
                return;
            }
            int initialized = CoInitializeEx(IntPtr.Zero, 2);
            Marshal.ThrowExceptionForHR(initialized);
            IntPtr pidl = IntPtr.Zero;
            try
            {
                uint attributes;
                Marshal.ThrowExceptionForHR(SHParseDisplayName(target, IntPtr.Zero, out pidl, 0, out attributes));
                Marshal.ThrowExceptionForHR(SHOpenFolderAndSelectItems(pidl, 0, IntPtr.Zero, 0));
            }
            finally
            {
                if (pidl != IntPtr.Zero) Marshal.FreeCoTaskMem(pidl);
                CoUninitialize();
            }
        }
    }
}
