using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Geode.Core;

namespace Pel
{
    // Named indexes remain the default. The digest alias is used only when
    // the same name is occupied by another revision.
    internal static class AssetIndexPaths
    {
        internal sealed class Selection
        {
            internal string Id, Path;
            internal bool Usable;
        }

        internal static Selection Resolve(string directory, string id, string sha1, long size)
        {
            var path = IndexPath(directory, id);
            if (!File.Exists(U.IoPath(path))) return new Selection { Id = id, Path = path };
            if (FileTransfer.IsUsable(path, sha1, size)) return new Selection { Id = id, Path = path, Usable = true };
            if (!LaunchDependencies.HasDigest(sha1))
                throw new IOException("已有共享资源索引与当前版本不一致，且版本清单缺少有效 SHA-1，未覆盖原文件：" + path);
            var alias = "pel-" + sha1.ToLowerInvariant();
            var isolated = IndexPath(directory, alias);
            if (File.Exists(U.IoPath(isolated)))
            {
                // A digest alias already names this very content. Repairing
                // damage at an explicitly declared alias is safe; a conflicting
                // alternate alias is not silently accepted or overwritten.
                if (string.Equals(id, alias, StringComparison.OrdinalIgnoreCase))
                    return new Selection { Id = id, Path = path };
                if (!FileTransfer.IsUsable(isolated, sha1, size))
                    throw new IOException("资源索引隔离文件已存在但内容不一致，未覆盖：" + isolated);
                return new Selection { Id = alias, Path = isolated, Usable = true };
            }
            return new Selection { Id = alias, Path = isolated };
        }

        private static string IndexPath(string directory, string id)
        {
            if (string.IsNullOrWhiteSpace(id) || id == "." || id == ".." ||
                id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || id.EndsWith(".") || id.EndsWith(" "))
                throw new InvalidDataException("无效的资源索引 ID");
            return Path.Combine(directory, id + ".json");
        }

        internal static void Apply(Dictionary<string, object> profile, Dictionary<string, object> index, string id)
        {
            if (index != null)
                profile["assetIndex"] = new Dictionary<string, object>(index) { ["id"] = id };
            profile["assets"] = id;
        }

        internal static void WriteProfile(string path, Dictionary<string, object> profile)
        {
            string temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(U.IoPath(temp), Json.Stringify(profile), new UTF8Encoding(false));
                if (File.Exists(U.IoPath(path))) File.Replace(U.IoPath(temp), U.IoPath(path), null);
                else File.Move(U.IoPath(temp), U.IoPath(path));
            }
            finally { U.TryDelete(temp); }
        }

        // Keep the transfer engine unchanged. For a shared name, download to
        // a private file and publish without replacement, then resolve again
        // if a different installer populated the name while we downloaded.
        internal static async Task<Selection> DownloadAsync(Selection selected,
            string url, string sha1, long size, CancellationToken ct)
        {
            if (selected.Usable) return selected;
            if (string.IsNullOrWhiteSpace(url))
                throw new IOException("资源索引缺失或校验失败，且版本清单未提供下载地址：" + selected.Path);
            string directory = Path.GetDirectoryName(selected.Path);
            Directory.CreateDirectory(U.IoPath(directory));
            bool isDigestAlias = LaunchDependencies.HasDigest(sha1) &&
                selected.Id.Equals("pel-" + sha1, StringComparison.OrdinalIgnoreCase);
            if (isDigestAlias && File.Exists(U.IoPath(selected.Path)))
            {
                await Net.DownloadAsync(url, selected.Path, size, sha1, null, ct).ConfigureAwait(false);
                selected.Usable = true;
                return selected;
            }

            string temp = Path.Combine(directory, ".pel-index-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                await Net.DownloadAsync(url, temp, size, sha1, null, ct).ConfigureAwait(false);
                ReadVerified(temp);
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        File.Move(U.IoPath(temp), U.IoPath(selected.Path));
                        selected.Usable = true;
                        return selected;
                    }
                    catch (IOException) when (File.Exists(U.IoPath(selected.Path)))
                    {
                        selected = Resolve(directory, selected.Id, sha1, size);
                        if (selected.Usable) return selected;
                    }
                }
                throw new IOException("资源索引发布时目标发生变更，未覆盖已有文件：" + selected.Path);
            }
            finally { U.TryDelete(temp); }
        }

        internal static Dictionary<string, object> ReadVerified(string path)
        {
            var index = Json.Obj(Json.Parse(File.ReadAllText(U.IoPath(path), Encoding.UTF8)));
            if (index == null || Json.Obj(Json.Pick(index, "objects")) == null)
                throw new InvalidDataException("资源索引无效：" + path);
            return index;
        }
    }
}
