using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Geode.Core;
using Json = Pel.Json;

namespace Pel
{
    internal static partial class GameContent
    {
        private static readonly ConcurrentDictionary<Guid, CancellationTokenSource> DetailRequests = new ConcurrentDictionary<Guid, CancellationTokenSource>();
        private static readonly SemaphoreSlim DetailSlots = new SemaphoreSlim(2);
        private static readonly SemaphoreSlim IconSlots = new SemaphoreSlim(1);

        internal static object CancelInstalledModDetail(Dictionary<string, object> body)
        {
            if (Guid.TryParseExact(Json.Str(Json.Pick(body, "requestId")), "N", out var id)
                && DetailRequests.TryGetValue(id, out var cancellation))
                try { cancellation.Cancel(); } catch (ObjectDisposedException) { }
            return new { ok = true };
        }

        internal static async Task<object> FindInstalledModDetail(Dictionary<string, object> body)
        {
            if (!Guid.TryParseExact(Json.Str(Json.Pick(body, "requestId")), "N", out var requestId))
                throw new ArgumentException("无效的模组详情请求");
            bool iconOnly = Json.Pick(body, "iconOnly") is bool iconRequest && iconRequest;
            var slots = iconOnly ? IconSlots : DetailSlots;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(iconOnly ? 23 : 18));
            using var cancellation = new CancellationTokenSource();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token, deadline.Token);
            if (DetailRequests.Count >= 16 || !DetailRequests.TryAdd(requestId, cancellation))
                throw new InvalidOperationException("当前查询过多，请稍候");
            try
            {
                await slots.WaitAsync(linked.Token).ConfigureAwait(false);
                try
                {
                    var result = await Task.Run(() => ResolveInstalledMod(
                        Json.Str(Json.Pick(body, "id")), Json.Str(Json.Pick(body, "fileName")),
                        Json.Str(Json.Pick(body, "modId"), ""), Json.Str(Json.Pick(body, "modName"), ""),
                        linked.Token)).ConfigureAwait(false);
                    if (!iconOnly || Json.Str(Json.Pick(result, "status")) != "matched") return result;
                    return await ReadInstalledProjectIcon(result, linked.Token).ConfigureAwait(false);
                }
                finally { slots.Release(); }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return new { status = "cancelled" }; }
            catch (OperationCanceledException) { return new { status = "timeout" }; }
            finally { DetailRequests.TryRemove(requestId, out _); }
        }

        private static async Task<object> ReadInstalledProjectIcon(object match, CancellationToken ct)
        {
            string source = Json.Str(Json.Pick(match, "source"));
            string id = Json.Str(Json.Pick(match, "projectId"));
            if (!ValidProject(source, id)) return new { status = "notFound" };
            string cacheKey = "installed-mod-icon-v1/" + source + "-" + id + ".json";
            string url = Json.Str(Json.Pick(Cache.Read(cacheKey, 24 * 7), "iconUrl"));
            if (IsProjectIconUrl(url)) return new { status = "matched", iconUrl = url };
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                if (source == "CurseForge")
                {
                    var project = await Task.Run(() => CurseForgeSearch.Project(id, timeout.Token), timeout.Token).ConfigureAwait(false);
                    if (Json.Str(Json.Pick(project, "id")) == id) url = Json.Str(Json.Pick(project, "logo", "url"));
                }
                else
                {
                    var response = await HttpApi.GetJsonAsync("https://api.modrinth.com/v2/project/" + id, timeout.Token).ConfigureAwait(false);
                    if (response.Ok && Json.Str(Json.Pick(response.Json, "id")) == id)
                        url = Json.Str(Json.Pick(response.Json, "icon_url"));
                }
                if (!IsProjectIconUrl(url)) return new { status = "notFound" };
                Cache.Write(cacheKey, Json.Stringify(new Dictionary<string, object> { { "iconUrl", url } }));
                return new { status = "matched", iconUrl = url };
            }
            catch (OperationCanceledException) { throw; }
            catch { return new { status = "error" }; }
        }

        private static bool IsProjectIconUrl(string url)
            => url != null && url.Length <= 2048 && Uri.TryCreate(url, UriKind.Absolute, out var uri)
                && uri.Scheme == "https" && uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo)
                && (uri.Host == "cdn.modrinth.com" || uri.Host == "media.forgecdn.net"
                    || uri.Host == "mediafilez.forgecdn.net");

        private static async Task<object> ResolveInstalledMod(string id, string fileName, string modId, string modName, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(fileName) || Path.GetFileName(fileName) != fileName
                || !new[] { ".jar", ".jar.disabled", ".jar.pel" }.Any(ext => fileName.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("无效的本地模组文件");
            if (!Store.ListInstalled(Store.LoadSettings()).Any(item => string.Equals(Json.Str(Json.Pick(item, "id")), id, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("实例不存在");
            string path = Target(id, "mods", fileName);
            var initial = new FileInfo(path);
            long size = initial.Length;
            DateTime stamp = initial.LastWriteTimeUtc;
            string sha;
            using (var input = File.OpenRead(path))
            using (var digest = SHA1.Create())
            {
                byte[] buffer = new byte[65536];
                int n;
                while ((n = input.Read(buffer, 0, buffer.Length)) != 0)
                {
                    ct.ThrowIfCancellationRequested();
                    digest.TransformBlock(buffer, 0, n, buffer, 0);
                }
                digest.TransformFinalBlock(buffer, 0, 0);
                sha = U.Hex(digest.Hash);
            }
            string cacheKey = "installed-mod-project-v1/" + sha + ".json";
            object result = Cache.Read(cacheKey, 24 * 14);
            if (!ValidProject(Json.Str(Json.Pick(result, "source")), Json.Str(Json.Pick(result, "projectId")))) result = null;
            bool cacheHit = result != null;
            // Existing records can resolve entirely offline, but only when their
            // original recorded digest matches the actual bytes, not the name.
            if (result == null)
            {
                var records = (Instances.Find(id)?.Mods ?? new List<ModRecord>())
                    .Where(row => string.Equals(row.Sha1, sha, StringComparison.OrdinalIgnoreCase))
                    .Select(row => new { source = IsNumericProject(row.ProjectId) ? "CurseForge" : "Modrinth", id = row.ProjectId, row.Name })
                    .Where(row => ValidProject(row.source, row.id) && row.id != "optifine" && row.id != "optifabric")
                    .ToArray();
                var projects = records.Select(row => row.source + ":" + row.id).Distinct().ToArray();
                if (projects.Length > 1)
                {
                    // Names/IDs may only narrow candidates already proven by
                    // the same digest. They never create a match on their own.
                    projects = records.Where(row => !string.IsNullOrWhiteSpace(row.Name)
                        && (string.Equals(row.Name, modName, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(row.Name, modId, StringComparison.OrdinalIgnoreCase)))
                        .Select(row => row.source + ":" + row.id).Distinct().ToArray();
                }
                if (projects.Length == 1)
                {
                    string[] source = projects[0].Split(':');
                    result = Match(source[0], source[1]);
                }
            }
            string failure = null;
            bool timedOut = false;
            if (result == null)
            {
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(7));
                    var response = await HttpApi.GetJsonAsync("https://api.modrinth.com/v2/version_file/" + sha + "?algorithm=sha1", timeout.Token).ConfigureAwait(false);
                    if (response.Ok && response.Json != null)
                    {
                        string project = Json.Str(Json.Pick(response.Json, "project_id"));
                        if (ValidProject("Modrinth", project) && Json.Arr(Json.Pick(response.Json, "files")).Any(file =>
                            string.Equals(Json.Str(Json.Pick(file, "hashes", "sha1")), sha, StringComparison.OrdinalIgnoreCase)))
                            result = Match("Modrinth", project);
                    }
                    else if (response.Status != 404) failure = "Modrinth 请求失败（HTTP " + response.Status + "）";
                }
                catch (OperationCanceledException) { ct.ThrowIfCancellationRequested(); timedOut = true; }
                catch (Exception) { failure = "无法连接 Modrinth 或读取响应"; }
            }
            if (result == null)
            {
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(8));
                    uint fingerprint;
                    using (var input = File.OpenRead(path)) fingerprint = CurseFingerprint(input, timeout.Token);
                    string json = await Downloader.CurseForgeFingerprintAsync(fingerprint, ModpackImportService.ReadCurseForgeApiKeyForSearch(), timeout.Token).ConfigureAwait(false);
                    var data = Json.Obj(Json.Pick(Json.Parse(json), "data"));
                    if (data == null || !data.ContainsKey("exactMatches")) throw new IOException("响应缺少精确匹配结果");
                    var projects = Json.Arr(data["exactMatches"]).Select(row => Json.Pick(row, "file")).Where(file =>
                        Json.Long(Json.Pick(file, "fileLength"), -1) == size && Json.Arr(Json.Pick(file, "hashes")).Any(hash =>
                            Json.Long(Json.Pick(hash, "algo")) == 1 && string.Equals(Json.Str(Json.Pick(hash, "value")), sha, StringComparison.OrdinalIgnoreCase)))
                        .Select(file => Json.Str(Json.Pick(file, "modId"))).Where(IsNumericProject).Distinct().ToArray();
                    if (projects.Length == 1) result = Match("CurseForge", projects[0]);
                }
                catch (OperationCanceledException) { ct.ThrowIfCancellationRequested(); timedOut = true; }
                catch (HttpStatusException error) { failure = "CurseForge 请求失败（HTTP " + error.Status + "）"; }
                catch (Exception) { failure = "无法连接 CurseForge 或读取响应"; }
            }
            ct.ThrowIfCancellationRequested();
            initial.Refresh();
            if (!initial.Exists || initial.Length != size || initial.LastWriteTimeUtc != stamp)
                throw new IOException("模组文件已变化，请刷新列表后重试");
            if (result != null)
            {
                if (!cacheHit) Cache.Write(cacheKey, Json.Stringify(result));
                return result;
            }
            return new { status = timedOut ? "timeout" : failure != null ? "error" : "notFound", message = failure };
        }

        private static bool IsNumericProject(string id) => !string.IsNullOrEmpty(id) && id.Length <= 10 && id.All(c => c >= '0' && c <= '9');
        private static bool ValidProject(string source, string id) => source == "CurseForge" ? IsNumericProject(id)
            : source == "Modrinth" && id != null && id.Length == 8 && id.All(c => c >= '0' && c <= '9' || c >= 'A' && c <= 'Z' || c >= 'a' && c <= 'z');

        private static Dictionary<string, object> Match(string source, string project)
            => new Dictionary<string, object> { { "status", "matched" }, { "source", source }, { "projectId", project } };

        // CurseForge MurmurHash2 (seed 1), skipping only bytes 9, 10, 13, 32.
        internal static uint CurseFingerprint(Stream input, CancellationToken ct)
        {
            byte[] buffer = new byte[65536];
            uint length = 0;
            int n;
            bool Skip(byte b) => b == 9 || b == 10 || b == 13 || b == 32;
            while ((n = input.Read(buffer, 0, buffer.Length)) != 0)
            {
                ct.ThrowIfCancellationRequested();
                for (int i = 0; i < n; i++) if (!Skip(buffer[i])) length++;
            }
            input.Position = 0;
            const uint m = 0x5bd1e995;
            uint hash = 1 ^ length, word = 0;
            int shift = 0;
            unchecked
            {
                while ((n = input.Read(buffer, 0, buffer.Length)) != 0)
                {
                    ct.ThrowIfCancellationRequested();
                    for (int i = 0; i < n; i++)
                    {
                        byte b = buffer[i];
                        if (Skip(b)) continue;
                        word |= (uint)b << shift;
                        shift += 8;
                        if (shift != 32) continue;
                        word *= m;
                        word ^= word >> 24;
                        hash = (hash * m) ^ (word * m);
                        shift = 0;
                        word = 0;
                    }
                }
                if (shift != 0) hash = (hash ^ word) * m;
                hash ^= hash >> 13;
                hash *= m;
                return hash ^ (hash >> 15);
            }
        }
    }
}
