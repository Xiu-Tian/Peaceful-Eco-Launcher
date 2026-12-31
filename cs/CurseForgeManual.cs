using System;
using System.IO;
using System.Security.Cryptography;
using System.Collections.Generic;

namespace Pel
{
    internal static class CurseForgeManual
    {
        internal static bool Restricted(Dictionary<string, object> project)
            => Json.Pick(project, "allowModDistribution") != null && !Json.Bool(Json.Pick(project, "allowModDistribution"), true);

        internal static string Official(Dictionary<string, object> project, string fileId = "")
        {
            string slug = Json.Str(Json.Pick(project, "slug"), "");
            const string root = "https://www.curseforge.com/minecraft/mc-mods";
            if (!System.Text.RegularExpressions.Regex.IsMatch(slug, @"^[A-Za-z0-9_-]+$")) return root;
            return root + "/" + slug + (long.TryParse(fileId, out long id) && id > 0 ? "/files/" + id : "");
        }

        internal static FileStream OpenVerified(string local, string name, long length, string sha1)
        {
            if (string.IsNullOrWhiteSpace(local)) throw new IOException("请先从 CurseForge 官方页面下载并选择文件：" + name);
            if (!Path.IsPathRooted(local) || !local.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)
                || length <= 0 || string.IsNullOrEmpty(sha1) || sha1.Length != 40)
                throw new IOException("缺少可验证的 CurseForge 文件信息：" + name);
            var stream = File.Open(local, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                using (var hash = SHA1.Create())
                    if (stream.Length != length || !string.Equals(BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", ""),
                        sha1, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("所选文件与 CurseForge 指定版本不一致，请重新下载：" + name);
                stream.Position = 0;
                return stream;
            }
            catch { stream.Dispose(); throw; }
        }

        internal static void Install(string local, string folder, Geode.Core.ModrinthFile file)
        {
            Directory.CreateDirectory(folder);
            string destination = Path.Combine(folder, Geode.Core.Modrinth.SanitizeFileName(file.Filename));
            string staging = Path.Combine(folder, ".pel-manual-" + Guid.NewGuid().ToString("N"));
            try
            {
                using (var source = OpenVerified(local, file.Filename, file.Size, file.Sha1))
                using (var target = File.Open(staging, FileMode.CreateNew, FileAccess.Write)) source.CopyTo(target);
                Tasks.ThrowIfCancelled();
                File.Move(staging, destination);
            }
            finally { if (File.Exists(staging)) File.Delete(staging); }
        }
    }
}
