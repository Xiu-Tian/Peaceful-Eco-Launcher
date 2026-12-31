using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Pel
{
    /// <summary>Opt-in anonymous online heartbeat. No ID or timer exists before explicit consent.</summary>
    internal static class PrivacyTelemetry
    {
        private static readonly string Endpoint = Environment.GetEnvironmentVariable("PEL_TELEMETRY_URL") ?? "";
        private static readonly object Gate = new object();
        private static readonly HttpClient Client = CreateClient();
        private static Timer _timer;
        private static CancellationTokenSource _activeRequest;
        private static bool _running;
        private static int _sending;

        private static string DataDirectory
        {
            get
            {
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrWhiteSpace(local)) throw new IOException("LOCALAPPDATA 路径不可用");
                return Path.Combine(local, "PEL");
            }
        }

        private static string ConsentPath { get { return Path.Combine(DataDirectory, "privacy.consent"); } }
        private static string DeviceIdPath { get { return Path.Combine(DataDirectory, "device.id"); } }

        private static HttpClient CreateClient()
        {
            try { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; } catch { }
            return new HttpClient(new HttpClientHandler { UseProxy = true }) { Timeout = TimeSpan.FromSeconds(3) };
        }

        private static bool? ReadConsent()
        {
            string path = ConsentPath;
            if (!File.Exists(path)) return null;
            string value = File.ReadAllText(path, Encoding.UTF8).Trim();
            if (value == "1") return true;
            if (value == "0") return false;
            return null;
        }

        internal static Dictionary<string, object> Status()
        {
            bool? consent;
            try { consent = ReadConsent(); }
            catch { Stop(); throw; }
            if (consent == true) StartIfConsented();
            else Stop();
            return new Dictionary<string, object> { { "consent", consent.HasValue ? (object)consent.Value : null } };
        }

        internal static Dictionary<string, object> SetConsent(bool consent)
        {
            string directory = DataDirectory;
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "privacy.consent"), consent ? "1" : "0", new UTF8Encoding(false));
            if (consent) StartIfConsented();
            else Stop();
            return new Dictionary<string, object> { { "consent", consent } };
        }

        private static string GetOrCreateDeviceId()
        {
            string path = DeviceIdPath;
            try
            {
                string value = File.ReadAllText(path, Encoding.UTF8).Trim();
                if (IsDeviceId(value)) return value;
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }

            string id = Guid.NewGuid().ToString("N").ToLowerInvariant();
            File.WriteAllText(path, id, new UTF8Encoding(false));
            return id;
        }

        private static bool IsDeviceId(string value)
        {
            if (value == null || value.Length != 32) return false;
            foreach (char c in value)
                if (!(c >= '0' && c <= '9') && !(c >= 'a' && c <= 'f')) return false;
            return true;
        }

        private static void StartIfConsented()
        {
            if (!Endpoint.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return;
            bool sendNow = false;
            lock (Gate)
            {
                if (_running) return;
                if (ReadConsent() != true) return;
                GetOrCreateDeviceId();
                _running = true;
                _timer?.Dispose();
                _timer = new Timer(_ => { _ = SendHeartbeatAsync(); }, null,
                    TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
                sendNow = true;
            }
            if (sendNow) _ = SendHeartbeatAsync();
        }

        private static void Stop()
        {
            lock (Gate)
            {
                _running = false;
                _timer?.Dispose();
                _timer = null;
                try { _activeRequest?.Cancel(); } catch { }
            }
        }

        private static async Task SendHeartbeatAsync()
        {
            if (Interlocked.Exchange(ref _sending, 1) != 0) return;
            CancellationTokenSource requestCancellation = null;
            try
            {
                string id;
                lock (Gate)
                {
                    if (!_running || ReadConsent() != true) return;
                    id = GetOrCreateDeviceId();
                    requestCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    _activeRequest = requestCancellation;
                }

                var payload = new Dictionary<string, object>
                {
                    { "id", id },
                    { "ver", LauncherUpdater.VersionNumber() },
                    { "consent", true },
                };
                string os = Platform();
                if (os != null) payload["os"] = os;
                using (var content = new StringContent(Json.Stringify(payload), Encoding.UTF8, "application/json"))
                using (var response = await Client.PostAsync(Endpoint, content, requestCancellation.Token).ConfigureAwait(false))
                {
                    // Non-2xx responses, including 5xx, are intentionally ignored without retry.
                }
            }
            catch
            {
                // Connectivity, timeout and server errors are deliberately silent.
            }
            finally
            {
                lock (Gate)
                {
                    if (ReferenceEquals(_activeRequest, requestCancellation)) _activeRequest = null;
                }
                requestCancellation?.Dispose();
                Volatile.Write(ref _sending, 0);
            }
        }

        private static string Platform()
        {
            try
            {
                Version version = Environment.OSVersion.Version;
                if (version.Major != 10) return null;
                return version.Build >= 22000 ? "win11" : "win10";
            }
            catch { return null; }
        }
    }
}
