using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Pel
{
    /// <summary>
    /// 复现 CurseForge 官方网页的媒体 CDN 直链，与 PCL2 的处理方式一致。
    ///
    /// 作者在项目设置里关闭「第三方分发」后，元数据 API 对该项目的文件只返回
    /// downloadUrl = null（取链接接口直接 403），但文件名、SHA-1、大小仍然照常返回，
    /// 而 CDN 路径完全由「文件 ID + 文件名」决定：
    ///     https://mediafilez.forgecdn.net/files/{id / 1000}/{id % 1000}/{fileName}
    /// 也就是官网点击 Download 时浏览器拿到的同一个地址。该 CDN 是静态文件服务，
    /// 不做分发权限校验，所以拼出来的链接可以直接下载。
    ///
    /// 注意：第二段是 id % 1000 的十进制写法，**不能补零**。
    /// 早期这里写成 ToString("000")，凡是 id % 1000 小于 100 的文件（如 8032085 → 85）
    /// 都会拼成 /files/8032/085/ 而被 CDN 回 403，表现为「作者关闭分发的文件下不动」。
    /// 现在拼接只在本类的 <see cref="RelativePath"/> 一处实现，并额外提供多种候选形式 + 探活，
    /// 万一以后 CDN 规则再变，也能靠候选自愈而不必等发版。
    ///
    /// 安全边界：所有调用点都必须保留 API 给出的 SHA-1 与大小，下载完成后逐字节校验。
    /// 因此拼错的链接只可能导致这次下载失败，不可能把「另一个文件」装进实例。
    /// </summary>
    internal static class CurseForgeDirect
    {
        private const string PrimaryHost = "https://mediafilez.forgecdn.net";
        private const string AlternateHost = "https://edge.forgecdn.net";

        /// <summary>已确认可用的地址（key = host|id|文件名），避免每次下载都重新探活。</summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> ProbeCache =
            new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>拼接出的文件名会进 URL 路径，必须先排除目录穿越与查询串注入。</summary>
        internal static bool IsUsableFileName(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName) || fileName.Length > 200 || fileName != Path.GetFileName(fileName))
                return false;
            if (fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
            return fileName.IndexOf('?') < 0 && fileName.IndexOf('#') < 0 && fileName.IndexOf('%') < 0;
        }

        /// <summary>
        /// CDN 相对路径的唯一实现：files/{id / 1000}/{id % 1000}/{文件名}。
        /// 第二段不做补零——这是 CurseForge 的实际规则，补零会让 CDN 回 403。
        /// </summary>
        internal static string RelativePath(long id, string fileName)
        {
            if (id <= 0 || !IsUsableFileName(fileName)) return "";
            return "files/" + (id / 1000L).ToString(CultureInfo.InvariantCulture) + "/"
                + (id % 1000L).ToString(CultureInfo.InvariantCulture) + "/" + Uri.EscapeDataString(fileName);
        }

        internal static string Url(string fileId, string fileName) { return Url(fileId, fileName, PrimaryHost); }

        internal static string Url(string fileId, string fileName, string host)
        {
            long id;
            if (!long.TryParse((fileId ?? "").Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out id) || id <= 0)
                return "";
            string path = RelativePath(id, fileName);
            return path.Length == 0 ? "" : host + "/" + path;
        }

        /// <summary>
        /// 候选地址：不补零（正确形式）优先，其次备用域名；只有余数小于 100 时，
        /// 才把历史补零写法作为兜底候选附在后面——老版本留下的这种地址曾能下载成功。
        /// </summary>
        internal static List<string> Candidates(string fileId, string fileName)
        {
            var urls = new List<string>();
            long id;
            if (!long.TryParse((fileId ?? "").Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out id) || id <= 0)
                return urls;
            string path = RelativePath(id, fileName);
            if (path.Length == 0) return urls;

            urls.Add(PrimaryHost + "/" + path);
            urls.Add(AlternateHost + "/" + path);
            if (id % 1000L < 100L)
            {
                string legacy = "files/" + (id / 1000L).ToString(CultureInfo.InvariantCulture) + "/"
                    + (id % 1000L).ToString("000", CultureInfo.InvariantCulture) + "/" + Uri.EscapeDataString(fileName);
                urls.Add(PrimaryHost + "/" + legacy);
                urls.Add(AlternateHost + "/" + legacy);
            }
            return urls;
        }

        /// <summary>
        /// 选一个确认可用的地址。先查探活缓存，再按候选顺序用 1KB Range 请求试；
        /// 全部失败时返回第一个候选，把真实错误留给下载流程报告。
        /// </summary>
        internal static string Resolve(string fileId, string fileName)
        {
            List<string> urls = Candidates(fileId, fileName);
            if (urls.Count == 0) return "";

            string cacheKey = fileId + "|" + fileName;
            string cached;
            if (ProbeCache.TryGetValue(cacheKey, out cached) && urls.Contains(cached)) return cached;

            int attempts = 0;
            foreach (string candidate in urls)
            {
                // 最多探两个候选：正常情况第一个就通，全都不通时也不该把导入拖成几十秒。
                if (attempts++ >= 2) break;
                if (!LooksReachable(candidate)) continue;
                ProbeCache[cacheKey] = candidate;
                Geode.Core.Log.Info("CurseForge 直链：文件 " + fileId + " 使用官方 CDN 地址（作者关闭了第三方分发）");
                return candidate;
            }
            Geode.Core.Log.Warn("CurseForge 直链：文件 " + fileId + " 的候选地址都未通过探测，改用首个候选继续尝试");
            return urls[0];
        }

        /// <summary>用 1KB Range 请求确认地址真的能出数据（200/206 才算通过）。</summary>
        internal static bool LooksReachable(string url)
        {
            try
            {
                Geode.Core.Downloader.ValidateCurseForgeUrl(url);
            }
            catch (InvalidOperationException) { return false; }
            try
            {
                var request = (System.Net.HttpWebRequest)System.Net.WebRequest.Create(url);
                request.Method = "GET";
                request.Timeout = 4000;
                request.ReadWriteTimeout = 4000;
                request.UserAgent = "PeacefulEcoLauncher";
                request.AddRange(0, 1023);
                using (System.Net.WebResponse response = request.GetResponse())
                {
                    var http = response as System.Net.HttpWebResponse;
                    if (http == null) return false;
                    int status = (int)http.StatusCode;
                    return status == 200 || status == 206;
                }
            }
            catch { return false; }
        }
    }
}
