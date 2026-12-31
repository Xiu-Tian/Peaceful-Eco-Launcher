using System;
using System.Collections.Generic;
using System.Globalization;
using System.Management;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Pel
{
    // On-demand onboarding check. Keep WMI out of the live temperature sampler.
    internal static class GpuDriverCheck
    {
        private const string Query = "SELECT Name, DriverVersion, DriverDate, ConfigManagerErrorCode, InfFilename, PNPDeviceID FROM Win32_VideoController";
        private static readonly object Gate = new object();
        private static Task<object[]> pending;

        internal static async Task<object> CheckAsync()
        {
            Task<object[]> probe;
            lock (Gate)
            {
                // A stuck WMI provider may outlive the caller's timeout. Reuse the
                // actual worker until it finishes, rather than stacking new queries.
                if (pending == null || pending.IsCompleted) pending = Task.Run(ReadAdapters);
                probe = pending;
            }
            var finished = await Task.WhenAny(probe, Task.Delay(4000)).ConfigureAwait(false);
            return new { gpus = finished == probe ? await probe.ConfigureAwait(false) : Array.Empty<object>() };
        }

        private static object[] ReadAdapters()
        {
            var adapters = new List<object>();
            try
            {
                var options = new EnumerationOptions { Rewindable = false, ReturnImmediately = true, Timeout = TimeSpan.FromSeconds(3) };
                using (var search = new ManagementObjectSearcher(@"root\CIMV2", Query, options))
                using (var devices = search.Get())
                foreach (ManagementObject device in devices)
                using (device)
                {
                    try
                    {
                        string Field(string key) => Convert.ToString(device[key], CultureInfo.InvariantCulture).Trim();
                        adapters.Add(Describe(Field("Name"), Field("DriverVersion"), Field("DriverDate"),
                            Field("ConfigManagerErrorCode"), Field("InfFilename"), Field("PNPDeviceID")));
                    }
                    catch (ManagementException) { /* One removed device need not hide other adapters. */ }
                }
            }
            catch { /* WMI unavailable or restricted. A missing response is not a missing driver. */ }
            return adapters.ToArray();
        }

        internal static object Describe(string name, string version, string driverDate, string rawCode, string inf, string deviceId)
        {
            int? code = int.TryParse(rawCode, NumberStyles.None, CultureInfo.InvariantCulture, out int number) ? number : (int?)null;
            // DriverDate is a CIM timestamp. Keep the manufacturer's calendar day, without a timezone conversion.
            string date = driverDate.Length >= 8 && DateTime.TryParseExact(driverDate.Substring(0, 8), "yyyyMMdd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                ? day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "";
            string label = name.ToLowerInvariant();
            string file = inf.ToLowerInvariant();
            bool simulated = ContainsAny(label, "virtual", "vmware", "hyper-v", "remote display", "remote desktop",
                "basic render", "citrix", "parallels", "virtio", "qxl", "indirect display", "spacedesk", "parsec",
                "虚拟", "虛擬", "远程", "遠端", "基本呈现", "基本轉譯")
                || ContainsAny(file, "rdpidd.inf", "hypervideo.inf", "vboxvideo.inf");
            bool basic = ContainsAny(label, "basic display", "基本显示", "基本顯示", "standard vga graphics", "标准 vga 图形")
                || file.EndsWith("basicdisplay.inf", StringComparison.Ordinal);
            bool hasVersion = Version.TryParse(version, out var parsed)
                && (parsed.Major > 0 || parsed.Minor > 0 || parsed.Build > 0 || parsed.Revision > 0);
            string state = simulated ? "virtual" : code == 22 ? "disabled" : code == 28 ? "missing"
                : code.HasValue && code != 0 ? "error" : basic ? "basic"
                : code == 0 && hasVersion ? "installed" : "unknown";
            // Do not serialize hardware instance IDs or the full WMI object.
            string vendor = simulated ? "" : Vendor(deviceId, label);
            return new { name, version, date, vendor, state, code };
        }

        private static string Vendor(string deviceId, string label)
        {
            var match = Regex.Match(deviceId, @"(?:^|[\\&])VEN_([A-F0-9]{4})(?:[\\&]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            switch (match.Groups[1].Value.ToUpperInvariant())
            {
                case "10DE": return "nvidia";
                case "1002": return "amd";
                case "8086": return "intel";
            }
            if (match.Success) return "";
            if (label.Contains("nvidia")) return "nvidia";
            if (ContainsAny(label, "amd ", "radeon")) return "amd";
            if (label.Contains("intel")) return "intel";
            return "";
        }

        private static bool ContainsAny(string value, params string[] parts)
        {
            foreach (string part in parts) if (value.Contains(part)) return true;
            return false;
        }
    }
}
