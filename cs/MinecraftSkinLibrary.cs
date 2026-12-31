using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using Geode.Core;

namespace Pel
{
    // 用户保存的皮肤不是下载缓存；它们需要在清理缓存后仍可使用。
    internal sealed class MinecraftSkinLibrary
    {
        internal const int MaxSkinBytes = 8 * 1024 * 1024;
        private static readonly ConcurrentDictionary<Guid, object> Gates = new ConcurrentDictionary<Guid, object>();
        private static readonly Regex EntryId = new Regex(@"\A[0-9a-f]{64}-(classic|slim)\z", RegexOptions.CultureInvariant);
        private static readonly HttpClient Textures = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        private readonly string directory;

        internal MinecraftSkinLibrary(string uuid)
        {
            Guid id;
            if (!Guid.TryParse(uuid, out id)) throw new InvalidOperationException("正版账号缺少有效的 Minecraft UUID");
            directory = Path.Combine(Store.AppDir, "skins", id.ToString("N"));
            Gate = Gates.GetOrAdd(id, _ => new object());
        }

        internal object Gate { get; private set; }

        internal sealed class Entry
        {
            internal string Id, Name, Preview, Texture;
            internal long SavedAt;
            internal string Variant { get { return Id.Substring(65); } }
        }

        internal static string Variant(string value)
        {
            return string.Equals(value, "slim", StringComparison.OrdinalIgnoreCase) ? "slim" : "classic";
        }

        internal static string ActiveTexture(string uuid, Dictionary<string, object> profile, out string variant)
        {
            variant = "classic";
            Guid actual, expected;
            if (!Guid.TryParse(uuid, out expected) || !Guid.TryParse(Field(profile, "id"), out actual) || actual != expected)
                return "";
            object skins;
            if (!profile.TryGetValue("skins", out skins)) return "";
            foreach (var raw in Json.Arr(skins))
            {
                var skin = Json.Obj(raw);
                if (!string.Equals(Field(skin, "state"), "ACTIVE", StringComparison.OrdinalIgnoreCase)) continue;
                string url = MicrosoftAuth.NormalizeSkinUrl(Field(skin, "url"));
                if (url.Length == 0) continue;
                variant = Variant(Field(skin, "variant"));
                return url.ToLowerInvariant();
            }
            return "";
        }

        private static string Field(Dictionary<string, object> row, string key)
        {
            object value;
            return row != null && row.TryGetValue(key, out value) ? Json.Str(value, "") : "";
        }

        private static string Hash(byte[] bytes)
        {
            using (var hash = SHA256.Create()) return BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }

        internal static string MakePreview(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0 || bytes.Length > MaxSkinBytes)
                throw new InvalidOperationException("皮肤文件不能超过 8 MB，也不能为空");
            try
            {
                using (var input = new MemoryStream(bytes))
                using (var bitmap = new Bitmap(input))
                {
                    if (bitmap.RawFormat.Guid != ImageFormat.Png.Guid || bitmap.Width < 64 || bitmap.Height < 32)
                        throw new InvalidOperationException("请选择有效的 Minecraft 皮肤 PNG");
                    using (var face = Skins.CropFace(bitmap))
                    using (var output = new MemoryStream())
                    {
                        face.Save(output, ImageFormat.Png);
                        return "data:image/png;base64," + Convert.ToBase64String(output.ToArray());
                    }
                }
            }
            catch (ArgumentException) { throw new InvalidOperationException("无法解析皮肤 PNG 文件"); }
        }

        private string PngPath(string id) { return Path.Combine(directory, id.Substring(0, 64) + ".png"); }

        private Entry Read(string id)
        {
            if (string.IsNullOrEmpty(id) || !EntryId.IsMatch(id)) return null;
            try
            {
                string path = Path.Combine(directory, id + ".json");
                var info = new FileInfo(path);
                if (!info.Exists || info.Length > 64 * 1024 || !File.Exists(PngPath(id))) return null;
                var row = Json.Obj(Json.Parse(File.ReadAllText(path)));
                if (row == null) return null;
                object savedAt;
                row.TryGetValue("savedAt", out savedAt);
                return new Entry
                {
                    Id = id, Name = Field(row, "name"), Preview = Field(row, "preview"),
                    Texture = Field(row, "texture"), SavedAt = Json.Long(savedAt)
                };
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException || e is InvalidOperationException) { return null; }
        }

        internal List<Entry> List()
        {
            if (!Directory.Exists(directory)) return new List<Entry>();
            return Directory.EnumerateFiles(directory, "*.json")
                .Select(path => Read(Path.GetFileNameWithoutExtension(path))).Where(entry => entry != null)
                .OrderByDescending(entry => entry.SavedAt).ThenBy(entry => entry.Id).ToList();
        }

        internal Entry Get(string id, out byte[] bytes)
        {
            var entry = Read(id);
            if (entry == null) throw new InvalidOperationException("这款皮肤不在当前账号的皮肤库中");
            string path = PngPath(id);
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxSkinBytes) throw new InvalidOperationException("皮肤文件已损坏，请重新上传");
            bytes = File.ReadAllBytes(path);
            if (!id.StartsWith(Hash(bytes) + "-", StringComparison.Ordinal))
                throw new InvalidOperationException("皮肤文件已损坏，请重新上传");
            return entry;
        }

        internal Entry Save(byte[] bytes, string variant, string name, string preview, string texture)
        {
            string id = Hash(bytes) + "-" + Variant(variant);
            var existing = Read(id);
            var entry = existing ?? new Entry { Id = id, SavedAt = DateTime.UtcNow.Ticks };
            if (!string.IsNullOrEmpty(name)) entry.Name = name.Length > 160 ? name.Substring(0, 160) : name;
            entry.Preview = preview;
            if (!string.IsNullOrEmpty(texture)) entry.Texture = MicrosoftAuth.NormalizeSkinUrl(texture);
            string png = PngPath(id);
            var info = new FileInfo(png);
            if (!info.Exists || info.Length != bytes.Length || Hash(File.ReadAllBytes(png)) != id.Substring(0, 64))
                U.WriteAllBytes(png, bytes);
            U.WriteAllText(Path.Combine(directory, id + ".json"), Json.Stringify(new Dictionary<string, object>
            {
                { "name", entry.Name }, { "preview", entry.Preview }, { "texture", entry.Texture },
                { "savedAt", entry.SavedAt },
            }));
            return entry;
        }

        internal Entry Capture(string uuid, Dictionary<string, object> profile, Func<string, byte[]> download = null)
        {
            string variant;
            string url = ActiveTexture(uuid, profile, out variant);
            if (url.Length == 0) return null;
            var existing = List().FirstOrDefault(item => item.Variant == variant && item.Texture == url);
            if (existing != null) return existing;
            byte[] bytes = (download ?? Download)(url);
            return Save(bytes, variant, "", MakePreview(bytes), url);
        }

        private static byte[] Download(string url)
        {
            // 只从官方纹理主机下载，不发送令牌，不跟随重定向。
            string official = MicrosoftAuth.NormalizeSkinUrl(url);
            if (official.Length == 0) throw new InvalidOperationException("不是有效的官方皮肤地址");
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            using (var response = Textures.GetAsync(official, HttpCompletionOption.ResponseHeadersRead, timeout.Token).GetAwaiter().GetResult())
            using (var output = new MemoryStream())
            {
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength > MaxSkinBytes) throw new IOException("皮肤纹理过大");
                using (var stream = response.Content.ReadAsStreamAsync().GetAwaiter().GetResult())
                {
                    var buffer = new byte[8192];
                    int n;
                    while ((n = stream.ReadAsync(buffer, 0, buffer.Length, timeout.Token).GetAwaiter().GetResult()) != 0)
                    {
                        if (output.Length + n > MaxSkinBytes) throw new IOException("皮肤纹理过大");
                        output.Write(buffer, 0, n);
                    }
                }
                return output.ToArray();
            }
        }
    }
}
