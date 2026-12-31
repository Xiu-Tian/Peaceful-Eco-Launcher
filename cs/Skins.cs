using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;

namespace Geode.Core
{
    /// <summary>
    /// 拉取正版 / 外置账号的皮肤，并裁出「脸」当头像用。
    ///
    /// 流程：会话服务器 profile → textures 属性（base64）→ 皮肤 PNG → 裁 (8,8,8,8) 的脸
    /// 叠加 (40,8,8,8) 的帽子层 → 缩放。结果按 UUID 缓存在本地。
    /// </summary>
    public static class Skins
    {
        private static readonly Dictionary<string, Bitmap> _cache =
            new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, DateTime> _retryAfter =
            new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private static readonly object _lock = new object();

        /// <summary>取账号的脸部头像；失败返回 null（调用方退回首字母）。</summary>
        public static Bitmap Face(Account account)
        {
            Guid uuid;
            if (account == null || !Guid.TryParse(account.Uuid, out uuid)) return null;
            string key = uuid.ToString("N") + "|" + account.Kind + "|" + account.AuthServer + "|" + account.MinecraftSkinUrl;
            lock (_lock)
            {
                Bitmap cached;
                if (_cache.TryGetValue(key, out cached)) return cached;
                DateTime until;
                if (_retryAfter.TryGetValue(key, out until) && until > DateTime.UtcNow) return null;
            }

            Bitmap face = Load(account);
            lock (_lock)
            {
                if (face == null) _retryAfter[key] = DateTime.UtcNow.AddMinutes(1);
                else
                {
                    _retryAfter.Remove(key);
                    _cache[key] = face;
                }
            }
            return face;
        }

        /// <summary>皮肤上传/手动刷新后清掉头像缓存，下一次 Face 会重新获取。</summary>
        public static void Invalidate(string uuid)
        {
            Guid id;
            if (!Guid.TryParse(uuid, out id)) return;
            string prefix = id.ToString("N") + "|";
            lock (_lock)
            {
                foreach (string key in new List<string>(_cache.Keys))
                    if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) _cache.Remove(key);
                foreach (string key in new List<string>(_retryAfter.Keys))
                    if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) _retryAfter.Remove(key);
            }
        }

        /// <summary>
        /// 内置默认皮肤的脸（离线账号用）。
        /// 图来自官方 1.8.9 客户端 jar 里的原版 steve.png / alex.png，作为资源内嵌，
        /// 所以离线也能显示，不需要联网。
        /// </summary>
        public static Bitmap DefaultFace(bool slim)
        {
            string key = slim ? "@alex" : "@steve";
            lock (_lock)
            {
                Bitmap hit;
                if (_cache.TryGetValue(key, out hit)) return hit;
            }

            Bitmap face = null;
            try
            {
                var asm = System.Reflection.Assembly.GetExecutingAssembly();
                string res = slim ? "alex.png" : "steve.png";
                using (Stream stream = asm.GetManifestResourceStream(res))
                {
                    if (stream != null)
                    {
                        using (var skin = new Bitmap(stream))
                            face = CropFace(skin);
                    }
                    else Log.Warn("内置皮肤资源缺失：" + res);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("加载内置皮肤失败：" + ex.Message);
            }

            lock (_lock) _cache[key] = face;
            return face;
        }

        private static Bitmap Load(Account account)
        {
            try
            {
                string skinUrl = account.Type == AccountKind.Microsoft ? account.MinecraftSkinUrl : "";
                Dictionary<string, object> profile;
                // 旧账号没有保存皮肤地址时，优先用已登录的游戏档案补查，不为头像触发重新授权。
                if (string.IsNullOrEmpty(skinUrl) && account.Type == AccountKind.Microsoft
                    && MicrosoftAuth.TryFetchSkinProfile(account, out profile))
                {
                    var copy = account.Clone();
                    MicrosoftAuth.UpdateSkinFromProfile(copy, profile);
                    skinUrl = copy.MinecraftSkinUrl;
                }
                if (string.IsNullOrEmpty(skinUrl)) skinUrl = ResolveSessionSkinUrl(account);
                if (string.IsNullOrEmpty(skinUrl)) return null;

                string dir = Path.Combine(Paths.CacheDir, "skins");
                U.EnsureDir(dir);
                // 新皮肤地址对应新缓存文件，不会复用同一 UUID 下的旧 PNG。
                string file = Path.Combine(dir, U.Sha1Hex(skinUrl) + ".png");
                if (!File.Exists(file) || U.FileSize(file) < 100)
                {
                    Downloader.DownloadFile(new List<string> { skinUrl }, file, null, -1, null, true, null);
                }
                if (!File.Exists(file)) return null;

                using (var skin = new Bitmap(file))
                    return CropFace(skin);
            }
            catch (Exception ex)
            {
                Log.Warn("获取皮肤失败：" + ex.Message);
                return null;
            }
        }

        /// <summary>从会话服务器拿皮肤地址。</summary>
        private static string ResolveSessionSkinUrl(Account account)
        {
            string uuid = account.Uuid.Replace("-", "");
            string url;
            if (account.Type == AccountKind.Authlib && !string.IsNullOrEmpty(account.AuthServer))
            {
                // 外置登录（如 LittleSkin）：走该服务器自己的会话接口
                string root = AuthlibAuth.RootOf(account.AuthServer);
                url = root + "/sessionserver/session/minecraft/profile/" + uuid;
            }
            else
            {
                url = "https://sessionserver.mojang.com/session/minecraft/profile/" + uuid;
            }

            string text = Downloader.GetString(url, null, null);
            var profile = Json.AsObject(Json.Parse(text));
            if (profile == null) return null;
            var props = Json.Arr(profile, "properties");   // properties 是数组
            if (props == null) return null;
            foreach (object item in props)
            {
                var d = Json.AsObject(item);
                if (d == null) continue;
                if (!string.Equals(Json.Str(d, "name"), "textures", StringComparison.OrdinalIgnoreCase)) continue;
                string b64 = Json.Str(d, "value");
                if (string.IsNullOrEmpty(b64)) continue;
                string decoded = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(b64));
                var tex = Json.AsObject(Json.Parse(decoded));
                var skins = Json.Obj(tex, "textures");
                var skin = Json.Obj(skins, "SKIN");
                string skinUrl = Json.Str(skin, "url");
                if (account.Type == AccountKind.Microsoft) return MicrosoftAuth.NormalizeSkinUrl(skinUrl);
                // Mojang 返回的皮肤地址是 http，改成 https 更稳（也要过镜像）
                if (!string.IsNullOrEmpty(skinUrl)
                    && skinUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                    skinUrl = "https://" + skinUrl.Substring(7);
                return skinUrl;
            }
            return null;
        }

        /// <summary>
        /// 裁出脸并叠加帽子层，放大到 64x64。
        /// 注意两种皮肤格式：
        ///   64x32 旧版：只有脸，没有帽子层（硬取 (40,8) 会拿到不透明黑块，把脸盖黑）
        ///   64x64 及更高清（128x128）：脸在 (8,8)，帽子层在 (40,8)，需按比例缩放
        /// </summary>
        public static Bitmap CropFace(Bitmap skin)
        {
            const int outSize = 64;
            var result = new Bitmap(outSize, outSize);
            using (var g = Graphics.FromImage(result))
            {
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.SmoothingMode = SmoothingMode.None;
                g.Clear(Color.Transparent);

                if (skin.Width < 16 || skin.Height < 16) return result;

                // 皮肤可能是 64 / 128 / 256 宽，按比例换算坐标
                int scale = Math.Max(1, skin.Width / 64);
                int unit = 8 * scale;

                // 脸
                g.DrawImage(skin,
                    new Rectangle(0, 0, outSize, outSize),
                    new Rectangle(scale * 8, scale * 8, unit, unit),
                    GraphicsUnit.Pixel);

                // 帽子层：只有 64x64 及以上格式才有
                if (skin.Height >= 64 * scale && skin.Width >= 64 * scale)
                {
                    g.DrawImage(skin,
                        new Rectangle(0, 0, outSize, outSize),
                        new Rectangle(scale * 40, scale * 8, unit, unit),
                        GraphicsUnit.Pixel);
                }
            }
            return result;
        }
    }
}
