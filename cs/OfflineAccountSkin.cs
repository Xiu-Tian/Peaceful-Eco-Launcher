using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Geode.Core;

namespace Pel
{
    internal static class OfflineAccountSkin
    {
        private static readonly object Gate = new object();
        private static string FilePath(Account account)
        {
            if (account == null || account.Type != AccountKind.Offline || string.IsNullOrEmpty(account.Id))
                throw new InvalidOperationException("仅支持有效的离线账号");
            using (var sha = SHA256.Create())
            {
                string key = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(account.Id))).Replace("-", "");
                return Path.Combine(Store.AppDir, "offline-skins", key + ".png");
            }
        }
        internal static System.Drawing.Bitmap Face(Account account)
        {
            lock (Gate)
            {
                string path = FilePath(account);
                if (!File.Exists(path)) return null;
                using (var skin = new System.Drawing.Bitmap(path)) return Skins.CropFace(skin);
            }
        }
        internal static void Save(Account account, byte[] bytes)
        {
            // Check the PNG header before decoding to bound memory usage.
            if (bytes == null || bytes.Length < 24 || bytes[0] != 137 || bytes[1] != 80
                || bytes[2] != 78 || bytes[3] != 71 || bytes[4] != 13 || bytes[5] != 10
                || bytes[6] != 26 || bytes[7] != 10)
                throw new InvalidOperationException("请选择有效的 PNG 皮肤");
            int width = (bytes[16] << 24) | (bytes[17] << 16) | (bytes[18] << 8) | bytes[19];
            int height = (bytes[20] << 24) | (bytes[21] << 16) | (bytes[22] << 8) | bytes[23];
            if (width != 64 || (height != 64 && height != 32))
                throw new InvalidOperationException("离线皮肤尺寸必须为 64×64 或 64×32");
            MinecraftSkinLibrary.MakePreview(bytes);
            lock (Gate)
            {
                string path = FilePath(account);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllBytes(path, bytes);
            }
        }
    }
}
