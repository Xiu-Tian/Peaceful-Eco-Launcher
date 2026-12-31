using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

namespace Pel
{
    // Some older game hosts still explicitly grant Flash access to www.4399.com
    // in crossdomain.xml, but do not implement fetch CORS. Honor only that
    // narrow grant, on the public, cookie-free SWF tree. No redirects or disk cache.
    internal static class FlashSiteMovie
    {
        internal const string Origin = "https://www.4399.com";

        internal static bool ValidPath(string path) => path != null && path.Length <= 512 &&
            Regex.IsMatch(path, @"\As[a-z0-9-]{1,24}\.4399\.com/4399swf/upload_swf/(?:[a-zA-Z0-9_-]+/)*[a-zA-Z0-9_-][a-zA-Z0-9._-]*\.swf\z",
                RegexOptions.CultureInvariant);

        internal static bool AllowsSite(byte[] policy)
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null };
            using var reader = XmlReader.Create(new MemoryStream(policy, false), settings);
            if (reader.MoveToContent() != XmlNodeType.Element || reader.Name != "cross-domain-policy") return false;
            bool allowed = false;
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element || reader.Depth != 1) continue;
                if (reader.Name == "site-control" && reader.GetAttribute("permitted-cross-domain-policies") == "none")
                    return false;
                if (reader.Name != "allow-access-from") continue;
                string domain = reader.GetAttribute("domain");
                if (domain == "www.4399.com" || domain == "*.4399.com") allowed = true;
            }
            return allowed;
        }

        internal static async Task<byte[]> ReadAsync(string path, CancellationToken token)
        {
            if (!ValidPath(path)) return null;
            var movie = new Uri("https://" + path);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            using var client = new HttpClient(new HttpClientHandler {
                AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false,
                UseProxy = Geode.Core.Downloader.UseSystemProxy
            });
            client.DefaultRequestHeaders.Referrer = new Uri(Origin + "/");
            client.MaxResponseContentBufferSize = 32768;
            var policy = await client.GetAsync(new Uri(movie, "/crossdomain.xml"), timeout.Token).ConfigureAwait(false);
            using (policy)
            {
                if (policy.StatusCode != HttpStatusCode.OK ||
                    !AllowsSite(await policy.Content.ReadAsByteArrayAsync().ConfigureAwait(false))) return null;
            }
            using var response = await client.GetAsync(movie, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            var type = response.Content.Headers.ContentType?.MediaType;
            if (response.StatusCode != HttpStatusCode.OK || (type != "application/x-shockwave-flash" &&
                type != "application/octet-stream")) return null;
            long size = response.Content.Headers.ContentLength ?? 0;
            if (size < 8 || size > 32 * 1024 * 1024) return null;
            using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var abort = timeout.Token.Register(stream.Dispose);
            var data = new byte[(int)size];
            for (int pos = 0; pos < data.Length;)
            {
                int read = await stream.ReadAsync(data, pos, data.Length - pos, timeout.Token).ConfigureAwait(false);
                if (read == 0) return null;
                pos += read;
            }
            return (data[0] == 'F' || data[0] == 'C' || data[0] == 'Z') && data[1] == 'W' && data[2] == 'S' ? data : null;
        }
    }
}
