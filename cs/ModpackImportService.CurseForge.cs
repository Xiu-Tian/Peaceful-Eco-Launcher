using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Geode.Core;

namespace Pel
{
    internal static partial class ModpackImportService
    {
        private const long CurseForgeCacheLimit = 32L * 1024 * 1024;
        private static readonly object CurseForgeCacheGate = new object();

        private static bool IsCurseForgeTransient(Exception error)
        {
            int status = FindHttpStatusCode(error);
            return status == 408 || status == 429 || status >= 500 || IsTimeoutError(error)
                || error is System.Net.Http.HttpRequestException;
        }

        private static async Task<object> ReadCurseForgeImportDataAsync(string endpoint, string key, bool official,
            long batchFileId, CurseForgeMetadataGate gate, CancellationToken ct)
        {
            using (await gate.EnterAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    string response = await Downloader.CurseForgeImportMetadataAsync(endpoint, key, official, batchFileId, ct)
                        .ConfigureAwait(false);
                    gate.Success();
                    return Json.Pick(Json.Parse(response), "data");
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    var http = Downloader.FindHttpStatusException(ex);
                    if (http != null && http.Status == 429) gate.RateLimited(http.RetryAfter);
                    else if (IsCurseForgeTransient(ex)) gate.TransientFailure();
                    throw;
                }
            }
        }

        private static async Task<Dictionary<string, object>> ReadCurseForgeImportProjectAsync(long projectId, string key,
            CurseForgeMetadataGate gate, CancellationToken ct)
        {
            foreach (bool official in string.IsNullOrWhiteSpace(key) ? new[] { false } : new[] { true, false })
            {
                try
                {
                    var value = Json.Obj(await ReadCurseForgeImportDataAsync("/v1/mods/" + projectId.ToString(CultureInfo.InvariantCulture),
                        key, official, 0, gate, ct).ConfigureAwait(false));
                    if (Json.Long(Json.Pick(value, "id")) == projectId && Json.Long(Json.Pick(value, "gameId")) == 432)
                        return value;
                }
                catch (Exception) when (!ct.IsCancellationRequested) { }
            }
            return null;
        }

        private static string GetCurseForgeImportFolder(Dictionary<string, object> project, Dictionary<string, object> file, Uri projectPage)
        {
            switch (Json.Long(Json.Pick(project, "classId")))
            {
                case 6: return "mods";
                case 12: return "resourcepacks";
                case 6552: return "shaderpacks";
                case 6945: return "datapacks";
            }
            if (projectPage != null && projectPage.AbsolutePath.StartsWith("/minecraft/data-packs/", StringComparison.OrdinalIgnoreCase))
                return "datapacks";
            var modules = new HashSet<string>(Json.Arr(Json.Pick(file, "modules"))
                .Select(x => Json.Str(Json.Pick(x, "name"))), StringComparer.OrdinalIgnoreCase);
            if (modules.Contains("fabric.mod.json") || modules.Contains("quilt.mod.json") || modules.Contains("mcmod.info")
                || modules.Contains("META-INF/mods.toml") || modules.Contains("META-INF/neoforge.mods.toml")) return "mods";
            if (modules.Contains("shaders")) return "shaderpacks";
            if (modules.Contains("pack.mcmeta") && modules.Contains("assets")) return "resourcepacks";
            if (modules.Contains("pack.mcmeta") && modules.Contains("data")) return "datapacks";
            return null;
        }

        private static bool ExplicitlyFalse(object value) => value is bool flag && !flag;

        private static string ValidCurseForgeImportUrl(string value)
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out Uri uri) || uri.UserInfo.Length != 0 || !uri.IsDefaultPort
                || uri.Fragment.Length != 0 || uri.Host == "api.curseforge.com") return null;
            try { Downloader.ValidateCurseForgeUrl(value); return value; }
            catch (InvalidOperationException) { return null; }
        }

        private static Uri GetCurseForgeProjectPage(Dictionary<string, object> project)
        {
            string site = Json.Str(Json.Pick(Json.Pick(project, "links"), "websiteUrl"));
            if (Uri.TryCreate(site, UriKind.Absolute, out Uri uri) && uri.Scheme == "https" && uri.IsDefaultPort
                && uri.UserInfo.Length == 0 && (uri.Host == "www.curseforge.com" || uri.Host == "curseforge.com")
                && uri.AbsolutePath.StartsWith("/minecraft/", StringComparison.Ordinal)
                && uri.AbsolutePath.Trim('/').Split('/').Length == 3)
                return uri;
            return null;
        }

        private static async Task<CurseForgeResolvedFile> ResolveCurseForgeImportFileAsync(CurseForgeManifestFile entry, string key,
            CurseForgeMetadataGate gate, ConcurrentDictionary<long, Lazy<Task<Dictionary<string, object>>>> projects,
            CancellationToken ct, string failedUrl = null)
        {
            string endpoint = FormattableString.Invariant($"/v1/mods/{entry.ProjectId}/files/{entry.FileId}");
            Exception last = null, transient = null;
            var reasons = new HashSet<string>(StringComparer.Ordinal);
            bool hasKey = !string.IsNullOrWhiteSpace(key);
            bool officialDenied = false;
            // 官方接口明确拒绝（HTTP 403）时置位：这类文件不允许绕道 CDN 直链，仍归手动下载。
            bool apiDenied = false;
            CurseForgeResolvedFile known = null;
            foreach (bool official in hasKey ? new[] { true, false } : new[] { false })
            {
                foreach (long batch in new long[] { 0, entry.FileId })
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        object raw = await ReadCurseForgeImportDataAsync(endpoint, key, official, batch, gate, ct).ConfigureAwait(false);
                        var file = batch == 0 ? Json.Obj(raw) : Json.Arr(raw).Select(Json.Obj).FirstOrDefault(row =>
                            Json.Long(Json.Pick(row, "id")) == entry.FileId && Json.Long(Json.Pick(row, "modId")) == entry.ProjectId);
                        if (Json.Long(Json.Pick(file, "id")) != entry.FileId || Json.Long(Json.Pick(file, "modId")) != entry.ProjectId)
                            throw new IOException("元数据缺失或项目/文件 ID 与清单不符");
                        if (ExplicitlyFalse(Json.Pick(file, "isAvailable"))
                            || ExplicitlyFalse(Json.Pick(file, "allowModDistribution"))) officialDenied = true;
                        string name = Json.Str(Json.Pick(file, "fileName"));
                        ValidateLeafFileName(name);
                        string sha1 = FindCurseForgeHash(Json.Arr(Json.Pick(file, "hashes")).ToList());
                        long size = Json.Long(Json.Pick(file, "fileLength"));
                        if (string.IsNullOrEmpty(sha1) || sha1.Length != 40 || !sha1.All(Uri.IsHexDigit) || size <= 0)
                            throw new IOException("缺少可靠的 SHA-1 或文件大小，无法校验");
                        entry.FileName = name;

                        var projectTask = projects.GetOrAdd(entry.ProjectId, id => new Lazy<Task<Dictionary<string, object>>>(
                            () => ReadCurseForgeImportProjectAsync(id, key, gate, ct)));
                        var project = await projectTask.Value.ConfigureAwait(false);
                        if (project == null)
                            ((ICollection<KeyValuePair<long, Lazy<Task<Dictionary<string, object>>>>>)projects)
                                .Remove(new KeyValuePair<long, Lazy<Task<Dictionary<string, object>>>>(entry.ProjectId, projectTask));
                        Uri projectPage = GetCurseForgeProjectPage(project);
                        if (projectPage != null)
                            entry.FilePage = projectPage.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/files/" + entry.FileId.ToString(CultureInfo.InvariantCulture);
                        string folder = GetCurseForgeImportFolder(project, file, projectPage);
                        if (folder == null) throw new IOException("无法从项目类别或文件元数据确认资源类型");
                        var resolved = new CurseForgeResolvedFile { FileName = name, Sha1 = sha1, Size = size, Folder = folder };
                        if (known != null && (known.Size != size || known.Folder != folder || known.FileName != name
                            || !string.Equals(known.Sha1, sha1, StringComparison.OrdinalIgnoreCase)))
                            continue;
                        string url = ValidCurseForgeImportUrl(Json.Str(Json.Pick(file, "downloadUrl")));
                        // 元数据自己给了可用地址就先用：即使文件被标记 isAvailable=false，
                        // 这个地址也是官方返回的，没有理由跳过（实测这类文件 CDN 上依然 200）。
                        if (url != null && url != failedUrl)
                        {
                            resolved.Url = url;
                            return resolved;
                        }
                        bool restrictedByFlag = ExplicitlyFalse(Json.Pick(file, "allowModDistribution"))
                            || ExplicitlyFalse(Json.Pick(project, "allowModDistribution"));
                        if (officialDenied || ExplicitlyFalse(Json.Pick(file, "isAvailable")) || restrictedByFlag)
                        {
                            // 「禁止第三方分发」或「被标记不可用」时，元数据仍然照常返回文件名、
                            // SHA-1 和大小，官方 CDN 的路径只由「文件 ID + 文件名」决定，可以继续下载
                            // （行为对齐 PCL2）。校验不放松：下载后照样按 SHA-1 与大小逐字节核对。
                            // 排除 apiDenied：官方接口明确 403 的文件不得绕道，仍归手动下载。
                            if (!apiDenied)
                            {
                                // 先向官方要权威地址（带内置 API Key）：这是唯一不会「拼错」的来源。
                                // 只有官方确实不再返回地址时，才按「文件 ID + 文件名」拼 CDN 直链。
                                string authoritative = null;
                                try
                                {
                                    authoritative = CurseForgeSearch.DownloadUrl(
                                        entry.ProjectId.ToString(CultureInfo.InvariantCulture),
                                        entry.FileId.ToString(CultureInfo.InvariantCulture), ct);
                                }
                                catch (OperationCanceledException) { throw; }
                                catch (Exception ex)
                                {
                                    Log.Info("CurseForge 取链接接口未返回地址：" + entry.FileId + " → " + U.Trim(ex.Message, 80));
                                    authoritative = null;
                                }
                                if (!string.IsNullOrEmpty(authoritative) && authoritative != failedUrl)
                                {
                                    resolved.Url = authoritative;
                                    Log.Info("CurseForge 清单文件 " + entry.ProjectId + "/" + entry.FileId
                                        + " 使用官方接口返回的下载地址");
                                    return resolved;
                                }
                                string direct = CurseForgeDirect.Resolve(entry.FileId.ToString(CultureInfo.InvariantCulture), name);
                                if (direct.Length > 0)
                                {
                                    resolved.Url = direct;
                                    Log.Info("CurseForge 清单文件 " + entry.ProjectId + "/" + entry.FileId
                                        + (restrictedByFlag ? " 的作者关闭了第三方分发" : " 被标记为不可用")
                                        + "，改走官方 CDN 直链下载");
                                    return resolved;
                                }
                            }
                            resolved.ManualReason = "CurseForge 标记为不可用或禁止第三方分发";
                            return resolved;
                        }
                        if (official && (url == null || url == failedUrl))
                        {
                            long sourceStarted = Stopwatch.GetTimestamp();
                            bool explicitlyMissing = false;
                            try
                            {
                                var direct = await ReadCurseForgeImportDataAsync(endpoint + "/download-url", key, true, 0, gate, ct)
                                    .ConfigureAwait(false);
                                url = ValidCurseForgeImportUrl(direct as string);
                                explicitlyMissing = url == null;
                            }
                            catch (Exception ex) when (!ct.IsCancellationRequested)
                            {
                                last = ex;
                                reasons.Add(ex.Message);
                                int status = FindHttpStatusCode(ex);
                                explicitlyMissing = status == 403 || status == 404 || status == 410;
                                if (status == 403) apiDenied = true;
                                if (IsCurseForgeTransient(ex)) transient = ex;
                            }
                            finally { entry.Diagnostic.SourceMs += ElapsedMilliseconds(sourceStarted); }
                            if (explicitlyMissing || (failedUrl == null && url == null))
                            {
                                resolved.ManualReason = "官方 API 未提供可用下载地址";
                                return resolved;
                            }
                        }
                        resolved.ManualReason = failedUrl == null ? "没有可确认允许分发的下载地址" : "下载失败，未找到可用备用地址";
                        known = resolved;
                        if (url != null && url != failedUrl && (official || Json.Pick(project, "allowModDistribution") is true))
                        { resolved.Url = url; return resolved; }
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        last = ex;
                        reasons.Add(ex.Message);
                        if (IsCurseForgeTransient(ex)) transient = ex;
                        if (official && FindHttpStatusCode(ex) == 403) { officialDenied = true; apiDenied = true; }
                    }
                }
            }
            if (known != null) return known;
            var pinned = KnownCurseForgeResource(entry.ProjectId, entry.FileId);
            if (pinned != null) { entry.FileName = pinned.FileName; return pinned; }
            throw new IOException("未能解析清单指定的文件，缺少可验证的原文件元数据"
                + (reasons.Count == 0 ? "" : "：" + string.Join("；", reasons)), transient ?? last);
        }

        private static async Task InstallVerifiedCurseForgeFileAsync(CurseForgeManifestFile entry, CurseForgeResolvedFile file,
            string destination, string cache, string manualDir, Job job, CancellationToken ct)
        {
            using (Geode.Core.DownloadPerformance.UseFileTrace(entry.TransferTrace))
            {
                long started = Stopwatch.GetTimestamp();
                long reported = 0;
                try
                {
                    ct.ThrowIfCancellationRequested();
                    Directory.CreateDirectory(Path.GetDirectoryName(destination));
                    string cachePath = cache == null ? null : Path.Combine(cache, file.Sha1.ToLowerInvariant() + "." + file.Size.ToString(CultureInfo.InvariantCulture));
                    string result = "reused";
                    if (File.Exists(destination))
                    {
                        if (!FileTransfer.IsUsable(destination, file.Sha1, file.Size))
                            throw new IOException("同名文件校验不匹配，未覆盖已有文件");
                    }
                    else if (await CopyVerifiedCurseForgeFileAsync(cachePath, destination, file, ct).ConfigureAwait(false))
                    {
                        try { File.SetLastWriteTimeUtc(cachePath, DateTime.UtcNow); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                    }
                    else
                    {
                        string manual = manualDir == null ? null : Path.Combine(ValidateManualDirectory(manualDir), file.FileName);
                        if (await CopyVerifiedCurseForgeFileAsync(manual, destination, file, ct).ConfigureAwait(false))
                            result = "manual";
                        else if (file.Url == null)
                            throw new IOException(file.ManualReason + (manual != null && File.Exists(manual) ? "；手动文件哈希、大小或路径不符合要求" : "；请从官网手动下载清单指定的原文件"));
                        else
                        {
                            // Retain the validated endpoints, without requiring an authenticated client.
                            var candidates = new List<string> { file.Url };
                            if (CurseForgeDirect.IsUsableFileName(file.FileName))
                            {
                                foreach (string extra in CurseForgeDirect.Candidates(
                                    entry.FileId.ToString(CultureInfo.InvariantCulture), file.FileName))
                                    if (!candidates.Contains(extra, StringComparer.OrdinalIgnoreCase)) candidates.Add(extra);
                            }
                            await FileTransfer.DownloadVerifiedArtifactAsync(candidates, destination, file.Sha1, file.Size,
                                ArtifactSizePolicy.Hint, value => { Interlocked.Add(ref reported, value); job.AddBytes(value); }, ct,
                                new Dictionary<string, string>()).ConfigureAwait(false);
                            result = "downloaded";
                        }
                    }
                    ct.ThrowIfCancellationRequested();
                    long actual = U.FileSize(destination);
                    if (actual <= 0 || (result != "downloaded" && !FileTransfer.IsUsable(destination, file.Sha1, file.Size)))
                        throw new IOException("SHA-1 或文件大小校验不匹配");
                    if (result != "reused" && cachePath != null && actual == file.Size)
                        await StoreCurseForgeVerifiedFileAsync(cachePath, destination, file, ct).ConfigureAwait(false);
                    job.AddFileTotalBytes(actual);
                    job.AddFile(actual - Interlocked.Read(ref reported));
                    LogCurseForgeDiagnostic(entry, result, null);
                }
                catch
                {
                    job.AddBytes(-Interlocked.Read(ref reported));
                    throw;
                }
                finally { entry.Diagnostic.DownloadMs += ElapsedMilliseconds(started); }
            }
        }

        private static string ValidateManualDirectory(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            string full = Path.GetFullPath(path);
            if (!Path.IsPathRooted(path) || full.StartsWith(@"\\", StringComparison.Ordinal) || !Directory.Exists(full))
                throw new IOException("手动补齐文件夹必须是已存在的本地目录");
            for (DirectoryInfo parent = new DirectoryInfo(full); parent != null; parent = parent.Parent)
                if ((parent.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("手动补齐文件夹不能经过链接或重解析点");
            return full;
        }

        private static async Task<bool> CopyVerifiedCurseForgeFileAsync(string source, string target, CurseForgeResolvedFile file, CancellationToken ct)
        {
            if (source == null || !File.Exists(source)) return false;
            var sourceInfo = new FileInfo(source);
            if ((sourceInfo.Attributes & FileAttributes.ReparsePoint) != 0 || sourceInfo.Length != file.Size) return false;
            string temp = Path.Combine(Path.GetDirectoryName(target), ".cf-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true))
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                {
                    if (input.Length != file.Size) return false;
                    await input.CopyToAsync(output, 81920, ct).ConfigureAwait(false);
                }
                ct.ThrowIfCancellationRequested();
                if (!FileTransfer.IsUsable(temp, file.Sha1, file.Size)) return false;
                File.Move(temp, target);
                return true;
            }
            finally { TryDeleteFile(temp); }
        }

        private static string PrepareCurseForgeVerifiedCache()
        {
            try
            {
                string path = Path.Combine(Store.CacheDir, "modpacks", "verified-files");
                Directory.CreateDirectory(path);
                path = ValidateManualDirectory(path);
                PruneCurseForgeVerifiedCache(path);
                return path;
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        private static void PruneCurseForgeVerifiedCache(string path)
        {
            if (path == null) return;
            try { lock (CurseForgeCacheGate) TrimCurseForgeCache(ValidateManualDirectory(path), CurseForgeCacheLimit); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static void TrimCurseForgeCache(string dir, long budget)
        {
            long kept = 0;
            foreach (var item in new DirectoryInfo(dir).EnumerateFiles().Where(x =>
                x.Name.Length > 41 && x.Name[40] == '.' && x.Name.Take(40).All(Uri.IsHexDigit)
                && x.Name.Skip(41).All(char.IsDigit) && (x.Attributes & FileAttributes.ReparsePoint) == 0)
                .OrderByDescending(x => x.LastWriteTimeUtc))
            {
                if (item.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-7) || item.Length > budget - kept) TryDeleteFile(item.FullName);
                else kept += item.Length;
            }
        }

        private static async Task StoreCurseForgeVerifiedFileAsync(string path, string source, CurseForgeResolvedFile file, CancellationToken ct)
        {
            if (file.Size > CurseForgeCacheLimit) return;
            try
            {
                // Do not modify the installed file or hard-link it to persistent cache storage.
                if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return;
                if (File.Exists(path) && FileTransfer.IsUsable(path, file.Sha1, file.Size)) return;
                if (File.Exists(path)) TryDeleteFile(path);
                await CopyVerifiedCurseForgeFileAsync(source, path, file, ct).ConfigureAwait(false);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
