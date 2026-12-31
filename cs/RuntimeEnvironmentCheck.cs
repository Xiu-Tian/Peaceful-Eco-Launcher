using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace Pel
{
    // Optional, read-only checks for the first-run wizard. No downloads, repairs
    // or Java process launches; the normal launch path still validates the JVM.
    internal static class RuntimeEnvironmentCheck
    {
        internal static string WebViewVersion { get; set; }

        private static int ReadMachineNumber(string subKey, string name)
        {
            int value = 0;
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using (var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view))
                    using (var key = machine.OpenSubKey(subKey))
                        if (int.TryParse(Convert.ToString(key?.GetValue(name)), out var number))
                            value = Math.Max(value, number);
                }
                catch { /* The other registry view may still be readable. */ }
            }
            return value;
        }

        private static (int Build, string Name, string Release) WindowsInfo(int build, string productName, string displayVersion, string releaseId)
        {
            // ProductName can still say Windows 10 on Windows 11. Use the build
            // to disambiguate the family, never as a user-facing release number.
            var name = Regex.Match(productName ?? "", @"\bWindows (?:Server(?: [0-9]{4}(?: R2)?)?|[0-9]{1,2}(?:\.[0-9]+)?)\b",
                RegexOptions.IgnoreCase).Value;
            if (name.Length == 0) name = build >= 10240 ? "Windows 10" : "Windows";
            if (build >= 22000 && name.Equals("Windows 10", StringComparison.OrdinalIgnoreCase)) name = "Windows 11";

            string version = (displayVersion ?? "").Trim().ToUpperInvariant();
            // ReleaseId stopped tracking the actual release after Windows 10
            // 2004. A missing DisplayVersion must not turn a new PC into "2009".
            if (version.Length == 0 && build >= 10240 && build <= 19041) version = (releaseId ?? "").Trim();
            if (!Regex.IsMatch(version, @"\A[0-9]{2}(?:H[12]|[0-9]{2})\z") || version == "2009") version = "";
            return (build, name, version);
        }

        private static (int Build, string Name, string Release) ReadWindowsInfo()
        {
            int build = Environment.OSVersion.Version.Build;
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using (var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view))
                    using (var key = machine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                    {
                        if (key == null) continue;
                        if (int.TryParse(Convert.ToString(key.GetValue("CurrentBuildNumber")), out int number) && number > 0) build = number;
                        return WindowsInfo(build, key.GetValue("ProductName") as string,
                            key.GetValue("DisplayVersion") as string, key.GetValue("ReleaseId") as string);
                    }
                }
                catch { /* Try the other registry view before omitting the release. */ }
            }
            return WindowsInfo(build, null, null, null);
        }

        // Microsoft assigns different Release keys to the same .NET Framework
        // version on different Windows releases. Only label known keys exactly.
        private static string FrameworkVersion(int release)
        {
            switch (release)
            {
                case 533320: case 533325: case 533509: return "4.8.1";
                case 528040: case 528049: case 528372: case 528449: return "4.8";
                case 461808: case 461814: return "4.7.2";
                case 461308: case 461310: return "4.7.1";
                case 460798: case 460805: return "4.7";
                case 394802: case 394806: return "4.6.2";
                case 394254: case 394271: return "4.6.1";
                case 393295: case 393297: return "4.6";
                case 379893: return "4.5.2";
                case 378675: case 378758: return "4.5.1";
                case 378389: return "4.5";
                default: return "";
            }
        }

        internal static object Platform()
        {
            var windows = ReadWindowsInfo();
            int release = ReadMachineNumber(@"SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full", "Release");
            return new
            {
                windowsBuild = windows.Build,
                windowsLabel = windows.Name,
                windowsRelease = windows.Release,
                architecture = RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant(),
                frameworkVersion = FrameworkVersion(release),
                // Same minimum as netInstalled() in native/bootstrap.c.
                frameworkReady = release > 0 ? (bool?)(release >= 528040) : null,
                webViewVersion = WebViewVersion,
            };
        }

        internal static object GamingServices()
        {
            // A failed AppX query must not look like a missing package.
            using (var timeout = new CancellationTokenSource(5000))
            {
                BedrockGame.Query(requireGamingStatus: true, ct: timeout.Token);
                return new { version = BedrockGame.GamingServicesVersion };
            }
        }

        private static bool HasJvm(string bin)
        {
            foreach (var vm in new[] { "server", "client", "default", "compressedrefs" })
            {
                var dll = new FileInfo(Path.Combine(bin, vm, "jvm.dll"));
                if (dll.Exists && dll.Length > 0) return true;
            }
            return false;
        }

        private static Geode.Core.JavaInfo ReadJavaMetadata(string exe)
        {
            try
            {
                string bin = Path.GetDirectoryName(exe);
                if (!string.Equals(Path.GetFileName(bin), "bin", StringComparison.OrdinalIgnoreCase)
                    || new FileInfo(exe).Length == 0) return null;
                string home = Path.GetDirectoryName(bin);
                // A partial download can already have a launcher and release file.
                // JDK 8 keeps the VM inside its nested jre, newer JDKs do not.
                if (!HasJvm(bin) && !HasJvm(Path.Combine(home, "jre", "bin"))) return null;
                var file = new FileInfo(Path.Combine(home, "release"));
                var java = new Geode.Core.JavaInfo { Path = exe };
                if (file.Exists && file.Length <= 65536)
                {
                    foreach (var line in File.ReadLines(file.FullName))
                    {
                        int separator = line.IndexOf('=');
                        if (separator < 1) continue;
                        string value = line.Substring(separator + 1).Trim().Trim('"');
                        if (value.Length > 128) continue;
                        switch (line.Substring(0, separator).Trim())
                        {
                            case "JAVA_VERSION": java.Version = value; break;
                            case "OS_ARCH": java.Arch = value; break;
                            case "IMPLEMENTOR": java.Vendor = value; break;
                        }
                    }
                }
                // Some older Windows JREs only carry a version resource.
                if (string.IsNullOrEmpty(java.Version))
                {
                    var info = FileVersionInfo.GetVersionInfo(exe);
                    java.Version = info.ProductVersion;
                    java.Vendor = info.CompanyName;
                }
                java.Major = Geode.Core.Java.ParseMajor(java.Version);
                return java.Major > 0 ? java : null;
            }
            catch { return null; }
        }

        private static object JavaInventory()
        {
            var candidates = Geode.Core.JavaDiscovery.InstalledCandidates(Instances.Load().Select(i => i.JavaPath)).ToList();
            var javas = candidates.Select(ReadJavaMetadata).Where(j => j != null)
                .OrderByDescending(j => j.Major).ThenBy(j => j.Path, StringComparer.OrdinalIgnoreCase)
                .Select(j => new { path = j.Path, major = j.Major, version = j.Version, arch = j.Arch, vendor = j.Vendor }).ToArray();
            return new { javas, unverified = candidates.Count - javas.Length };
        }

        private static readonly object JavaGate = new object();
        private static Task<object> pendingJava;
        internal static Task<object> JavaInventoryAsync()
        {
            // If an IO request outlives the UI timeout, retries must not pile up.
            lock (JavaGate)
            {
                if (pendingJava == null || pendingJava.IsCompleted) pendingJava = Task.Run(JavaInventory);
                return pendingJava;
            }
        }
    }
}
