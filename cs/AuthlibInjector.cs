using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Pel
{
    internal sealed class AuthlibInjectorLaunch
    {
        public string JarPath;
        public string ApiRoot;
        public string PrefetchedMetadata;
    }

    /// <summary>准备 authlib-injector 并生成官方规范要求的 JVM 参数。</summary>
    internal static class AuthlibInjector
    {
        private const string ArtifactApi = "https://authlib-injector.yushi.moe/artifact/latest.json";
        private const string ArtifactHost = "authlib-injector.yushi.moe";
        private const int MaxMetadataChars = 8192;
        private static readonly SemaphoreSlim DownloadGate = new SemaphoreSlim(1, 1);

        public static async Task<AuthlibInjectorLaunch> PrepareAsync(string authServer, CancellationToken cancellationToken)
        {
            string apiRoot = NormalizeApiRoot(authServer);
            string metadata;
            try
            {
                metadata = await Task.Run(
                    () => Geode.Core.Downloader.GetString(apiRoot, null, null, cancellationToken), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new IOException("无法读取外置登录服务器配置（" + apiRoot + "）：" + ex.Message, ex);
            }

            if (string.IsNullOrWhiteSpace(metadata) || metadata.Length > MaxMetadataChars)
                throw new InvalidDataException("外置登录服务器返回的配置为空或过大，无法安全启动。请检查服务器地址后重试。");
            try
            {
                if (Geode.Core.Json.AsObject(Geode.Core.Json.Parse(metadata)) == null)
                    throw new InvalidDataException("服务器配置不是有效的 JSON 对象。");
            }
            catch (Exception ex)
            {
                throw new InvalidDataException("无法解析外置登录服务器配置：" + ex.Message, ex);
            }

            cancellationToken.ThrowIfCancellationRequested();
            string jar = await EnsureInjectorJarAsync(cancellationToken).ConfigureAwait(false);
            return new AuthlibInjectorLaunch
            {
                JarPath = jar,
                ApiRoot = apiRoot,
                PrefetchedMetadata = Convert.ToBase64String(Encoding.UTF8.GetBytes(metadata)),
            };
        }

        /// <summary>接受 API 根地址；兼容历史上误存的 /authserver 后缀，并强制 HTTPS/HTTP URL 结构有效。</summary>
        internal static string NormalizeApiRoot(string authServer)
        {
            if (string.IsNullOrWhiteSpace(authServer))
                throw new InvalidOperationException("外置账号缺少验证服务器地址，请重新登录并确认服务器设置。");

            string raw = Geode.Core.AuthlibAuth.RootOf(authServer.Trim()).TrimEnd('/');
            Uri uri;
            if (!Uri.TryCreate(raw, UriKind.Absolute, out uri)
                || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
                || string.IsNullOrWhiteSpace(uri.Host)
                || !string.IsNullOrEmpty(uri.UserInfo)
                || !string.IsNullOrEmpty(uri.Query)
                || !string.IsNullOrEmpty(uri.Fragment))
                throw new InvalidOperationException("外置账号的验证服务器地址无效，请到「账户」页重新登录。");

            return uri.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/";
        }

        internal static List<string> BuildJvmArguments(string jarPath, string apiRoot, string prefetchedMetadata)
        {
            if (string.IsNullOrWhiteSpace(jarPath) || !Path.IsPathRooted(jarPath))
                throw new InvalidOperationException("authlib-injector 文件路径无效。");
            string root = NormalizeApiRoot(apiRoot);
            if (string.IsNullOrWhiteSpace(prefetchedMetadata))
                throw new InvalidOperationException("外置登录服务器配置尚未准备好，请重试启动。");
            return new List<string>
            {
                "-javaagent:" + jarPath + "=" + root,
                "-Dauthlibinjector.yggdrasil.prefetched=" + prefetchedMetadata,
            };
        }

        private static async Task<string> EnsureInjectorJarAsync(CancellationToken cancellationToken)
        {
            string latestText;
            try
            {
                latestText = await Task.Run(
                    () => Geode.Core.Downloader.GetString(ArtifactApi, null, null, cancellationToken), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new IOException("无法获取 authlib-injector 下载信息：" + ex.Message, ex);
            }
            cancellationToken.ThrowIfCancellationRequested();

            Dictionary<string, object> info;
            try { info = Geode.Core.Json.AsObject(Geode.Core.Json.Parse(latestText)); }
            catch (Exception ex) { throw new InvalidDataException("authlib-injector 下载信息格式错误：" + ex.Message, ex); }
            if (info == null) throw new InvalidDataException("authlib-injector 下载信息不是有效 JSON。");

            long build = Geode.Core.Json.Long(info, "build_number", 0);
            string downloadUrl = Geode.Core.Json.Str(info, "download_url", "");
            string sha256 = Geode.Core.Json.Str(Geode.Core.Json.Obj(info, "checksums"), "sha256", "").Trim().ToLowerInvariant();
            ValidateArtifact(build, downloadUrl, sha256);

            string directory = Path.Combine(Geode.Core.Paths.CacheDir, "authlib-injector");
            Directory.CreateDirectory(directory);
            string jar = Path.Combine(directory, "authlib-injector-" + build + "-" + sha256.Substring(0, 12) + ".jar");

            await DownloadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsValidJar(jar, sha256)) return jar;
                try { if (File.Exists(jar)) File.Delete(jar); } catch { }

                string staged = jar + "." + Guid.NewGuid().ToString("N") + ".part";
                try
                {
                    await Geode.Core.FileTransfer.DownloadAsync(
                        new List<string> { downloadUrl }, staged, null, -1, null, cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!IsValidJar(staged, sha256))
                        throw new InvalidDataException("authlib-injector 下载文件的 SHA-256 校验失败或 JAR 内容无效，请重试。");
                    File.Move(staged, jar);
                }
                finally
                {
                    try { if (File.Exists(staged)) File.Delete(staged); } catch { }
                }
                return jar;
            }
            finally { DownloadGate.Release(); }
        }

        private static void ValidateArtifact(long build, string downloadUrl, string sha256)
        {
            Uri uri;
            if (build <= 0 || !Uri.TryCreate(downloadUrl, UriKind.Absolute, out uri)
                || uri.Scheme != Uri.UriSchemeHttps
                || !string.Equals(uri.Host, ArtifactHost, StringComparison.OrdinalIgnoreCase)
                || !uri.AbsolutePath.StartsWith("/artifact/" + build + "/", StringComparison.Ordinal)
                || sha256.Length != 64 || sha256.Any(c => !Uri.IsHexDigit(c)))
                throw new InvalidDataException("authlib-injector 下载信息不完整或下载地址不受信任，已停止启动。");
        }

        private static bool IsValidJar(string path, string expectedSha256)
        {
            try
            {
                if (!File.Exists(path) || new FileInfo(path).Length < 1024) return false;
                using (var sha = SHA256.Create())
                using (var stream = File.OpenRead(path))
                {
                    string actual = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
                    if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase)) return false;
                }
                using (var archive = ZipFile.OpenRead(path))
                {
                    var manifest = archive.Entries.FirstOrDefault(entry =>
                        string.Equals(entry.FullName, "META-INF/MANIFEST.MF", StringComparison.OrdinalIgnoreCase));
                    if (manifest == null) return false;
                    using (var reader = new StreamReader(manifest.Open(), Encoding.UTF8))
                    {
                        string text = reader.ReadToEnd();
                        return text.IndexOf("Premain-Class:", StringComparison.OrdinalIgnoreCase) >= 0;
                    }
                }
            }
            catch { return false; }
        }
    }
}
