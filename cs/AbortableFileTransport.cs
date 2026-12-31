using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Geode.Core
{
    // .NET Framework HttpClient's streamed body can ignore ReadAsync cancellation
    // after headers arrive. Own the underlying request so its documented Abort
    // operation can end the pending I/O without racing disposal of the stream.
    internal sealed class AbortableFileTransport : DelegatingHandler
    {
        internal const string FileRequest = "pel.abortable-file-request";
        internal const string CachedResponse = "pel.local-http-cache";
        private readonly bool useProxy, allowRedirect;

        internal AbortableFileTransport(HttpMessageHandler inner, bool useProxy, bool allowRedirect) : base(inner)
        { this.useProxy = useProxy; this.allowRedirect = allowRedirect; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken ct)
        {
            if (!message.Properties.ContainsKey(FileRequest))
                return await base.SendAsync(message, ct).ConfigureAwait(false);

            var request = WebRequest.CreateHttp(message.RequestUri);
            request.Method = "GET";
            request.Proxy = useProxy ? WebRequest.DefaultWebProxy : null;
            request.AllowAutoRedirect = allowRedirect;
            request.AutomaticDecompression = DecompressionMethods.None;
            foreach (var header in message.Headers)
            {
                if (string.Equals(header.Key, "Range", StringComparison.OrdinalIgnoreCase)) continue;
                string value = string.Join(", ", header.Value);
                if (string.Equals(header.Key, "User-Agent", StringComparison.OrdinalIgnoreCase)) request.UserAgent = value;
                else request.Headers[header.Key] = value;
            }
            if (message.Headers.Range != null)
                foreach (var range in message.Headers.Range.Ranges)
                {
                    if (!range.From.HasValue) throw new IOException("文件请求不支持后缀 Range");
                    if (range.To.HasValue) request.AddRange(range.From.Value, range.To.Value);
                    else request.AddRange(range.From.Value);
                }

            HttpWebResponse web;
            using (ct.Register(() => Abort(request)))
            {
                try { web = (HttpWebResponse)await request.GetResponseAsync().ConfigureAwait(false); }
                catch (WebException ex)
                {
                    if (ct.IsCancellationRequested) { ex.Response?.Close(); ct.ThrowIfCancellationRequested(); }
                    web = ex.Response as HttpWebResponse;
                    if (web == null) throw;
                }
            }
            if (ct.IsCancellationRequested) { web.Close(); ct.ThrowIfCancellationRequested(); }
            if (web.IsFromCache) message.Properties[CachedResponse] = true;

            HttpResponseMessage response = null;
            try
            {
                response = new HttpResponseMessage(web.StatusCode)
                {
                    ReasonPhrase = web.StatusDescription,
                    RequestMessage = web.ResponseUri == message.RequestUri ? message : new HttpRequestMessage(HttpMethod.Get, web.ResponseUri),
                    Content = new StreamContent(new Body(web, request)),
                };
                foreach (var name in web.Headers.AllKeys)
                    if (!response.Headers.TryAddWithoutValidation(name, web.Headers.GetValues(name)))
                        response.Content.Headers.TryAddWithoutValidation(name, web.Headers.GetValues(name));
                return response;
            }
            catch { response?.Dispose(); web.Close(); throw; }
        }

        private static void Abort(HttpWebRequest request)
        { try { request.Abort(); } catch { /* Cancellation must not escape to the timer thread. */ } }

        private sealed class Body : Stream
        {
            private readonly HttpWebResponse response;
            private readonly HttpWebRequest request;
            private readonly Stream stream;
            internal Body(HttpWebResponse response, HttpWebRequest request)
            { this.response = response; this.request = request; stream = response.GetResponseStream() ?? Stream.Null; }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override int Read(byte[] b, int offset, int count) => stream.Read(b, offset, count);
            public override async Task<int> ReadAsync(byte[] b, int offset, int count, CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                using (ct.Register(() => Abort(request)))
                {
                    try
                    {
                        int length = await stream.ReadAsync(b, offset, count, ct).ConfigureAwait(false);
                        ct.ThrowIfCancellationRequested();
                        return length;
                    }
                    catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
                }
            }
            protected override void Dispose(bool disposing) { if (disposing) response.Close(); base.Dispose(disposing); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
