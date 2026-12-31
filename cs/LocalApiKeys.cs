using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Pel
{
    // 与旧版 CurseForge 本地文件格式兼容；不把明文加入通用设置、备份或 WebView 响应。
    internal sealed class LocalApiKeys
    {
        internal static readonly LocalApiKeys CurseForge = new LocalApiKeys("curseforge", "CurseForgeApiKey");
        internal static readonly LocalApiKeys Translation = new LocalApiKeys("translation", "TranslationApiKey");
        private readonly string fileName;
        private readonly byte[] entropy;
        private string FilePath => Path.Combine(Store.AppDir, fileName);

        private LocalApiKeys(string name, string purpose)
        {
            fileName = name + "-api-key.dpapi";
            entropy = Encoding.UTF8.GetBytes("PeacefulEcoLauncher/" + purpose + "/v1");
        }

        internal string Read()
        {
            if (string.IsNullOrEmpty(Store.AppDir)) return "";
            try
            {
                if (!File.Exists(FilePath)) return "";
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(FilePath), entropy,
                    DataProtectionScope.CurrentUser));
            }
            catch (Exception ex) when (ex is IOException || ex is CryptographicException || ex is UnauthorizedAccessException)
            { return ""; }
        }

        internal void Write(string value)
        {
            lock (this)
            {
                string key = (value ?? "").Trim();
                if (key.Length == 0) { File.Delete(FilePath); return; }
                if (key.Length > 512 || Array.Exists(key.ToCharArray(), char.IsControl))
                    throw new ArgumentException("密钥过长或包含控制字符。");
                Directory.CreateDirectory(Store.AppDir);
                byte[] encrypted = ProtectedData.Protect(Encoding.UTF8.GetBytes(key), entropy, DataProtectionScope.CurrentUser);
                string temp = FilePath + ".tmp-" + Guid.NewGuid().ToString("N");
                try
                {
                    File.WriteAllBytes(temp, encrypted);
                    if (File.Exists(FilePath)) File.Replace(temp, FilePath, null);
                    else File.Move(temp, FilePath);
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }
            }
        }
    }
}
