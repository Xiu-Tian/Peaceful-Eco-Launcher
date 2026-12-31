using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Linq;

namespace Pel
{
    // Configure WinForms before its first type initialization or HWND creation.
    // Keep the entry point free of WinForms/WebView2 references for that reason.
    internal static class DpiBootstrap
    {
        [STAThread]
        private static void Main()
        {
            StartupTrace.Mark("进入托管入口");
            var args = Environment.GetCommandLineArgs();
            if (args.Length == 2 && args[1] == "--offline-identity-selftest")
            {
                IdentitySelfTest.Run();
                return;
            }
            if (args.Length >= 3 && (args[1] == "--memory-clean" || args[1] == "--open-folder" || args[1] == "--open-url"))
            {
                RunLauncher();
                return;
            }
            var assembly = Assembly.GetExecutingAssembly();
            byte[] configuration;
            using (var input = assembly.GetManifestResourceStream("launcher.config"))
            using (var output = new MemoryStream())
            {
                if (input == null) throw new InvalidOperationException("缺少内嵌 DPI 配置");
                input.CopyTo(output);
                configuration = output.ToArray();
            }
            // .NET Framework reads this section from a file. Keep the tiny runtime
            // config outside both the install folder and the quota-limited cache.
            string configPath;
            try
            {
                configPath = CacheConfiguration(Distribution.RuntimeConfigRoot, configuration);
            }
            catch (IOException)
            {
                configPath = CacheFallback(configuration);
            }
            catch (UnauthorizedAccessException)
            {
                configPath = CacheFallback(configuration);
            }
            AppDomain.CurrentDomain.SetData("APP_CONFIG_FILE", configPath);
            RunLauncher();
        }

        private static string CacheFallback(byte[] bytes)
        {
            return CacheConfiguration(Path.Combine(Path.GetTempPath(), "PEL", "RuntimeConfig"), bytes);
        }

        private static string CacheConfiguration(string directory, byte[] bytes)
        {
            ulong hash = 14695981039346656037UL;
            foreach (byte b in bytes) hash = unchecked((hash ^ b) * 1099511628211UL);
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, "dpi-" + hash.ToString("x16") + ".config");
            if (File.Exists(path) && File.ReadAllBytes(path).SequenceEqual(bytes)) return path;
            string staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(staging, bytes);
                if (File.Exists(path)) File.Replace(staging, path, null);
                else
                {
                    try { File.Move(staging, path); }
                    catch (IOException)
                    {
                        if (!File.Exists(path) || !File.ReadAllBytes(path).SequenceEqual(bytes)) throw;
                    }
                }
            }
            finally { if (File.Exists(staging)) File.Delete(staging); }
            return path;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RunLauncher() { Program.Run(); }
    }
}
