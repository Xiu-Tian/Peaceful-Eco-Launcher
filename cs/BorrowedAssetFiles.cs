using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using Geode.Core;

namespace Pel
{
    // Keep verified immutable objects in the live game directory. The file
    // and its parent are read-pinned until the installation commits or rolls back.
    internal sealed class BorrowedAssetFiles : IDisposable
    {
        private const int MaxPinnedFiles = 8192;
        private readonly string sourceRoot, stageRoot;
        private readonly Dictionary<string, FileStream> files = new Dictionary<string, FileStream>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, ModpackContentPath.PinnedDirectory> directories =
            new Dictionary<string, ModpackContentPath.PinnedDirectory>(StringComparer.OrdinalIgnoreCase);
        private readonly object gate = new object();

        internal BorrowedAssetFiles(string source, string stage)
        {
            sourceRoot = Path.Combine(source, "assets", "objects");
            stageRoot = Path.Combine(stage, "assets", "objects");
        }

        internal long TryBorrow(string destination, string digest, long size, CancellationToken ct)
        {
            if (!LaunchDependencies.HasDigest(digest)) return -1;
            string relative = Path.Combine(digest.Substring(0, 2), digest);
            if (!string.Equals(Path.GetFullPath(destination), Path.Combine(stageRoot, relative),
                StringComparison.OrdinalIgnoreCase)) return -1;
            lock (gate)
            {
                ct.ThrowIfCancellationRequested();
                if (files.TryGetValue(relative, out var existing))
                    return size < 0 || existing.Length == size ? existing.Length : -1;
                if (files.Count >= MaxPinnedFiles) return -1;
                string source = Path.Combine(sourceRoot, relative);
                if (!File.Exists(U.IoPath(source))) return -1;
                FileStream input = null;
                try
                {
                    string parent = Path.GetDirectoryName(source);
                    if (!directories.ContainsKey(parent))
                        directories.Add(parent, new ModpackContentPath.PinnedDirectory(parent));
                    input = new FileStream(U.IoPath(source), FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
                    ModpackContentPath.VerifyHandle(input.SafeFileHandle, source, false);
                    long length = input.Length;
                    if ((size >= 0 && length != size) || length <= 0) return -1;
                    using (var sha1 = SHA1.Create())
                        if (!string.Equals(U.Hex(sha1.ComputeHash(input)), digest, StringComparison.OrdinalIgnoreCase)) return -1;
                    ct.ThrowIfCancellationRequested();
                    files.Add(relative, input);
                    input = null;
                    DownloadPerformance.Count("file.installed-in-place|assets", length);
                    return length;
                }
                catch (IOException) { return -1; }
                catch (UnauthorizedAccessException) { return -1; }
                finally { input?.Dispose(); }
            }
        }

        // Only the old/external loader paths require a standalone game root.
        internal void Materialize(Job job)
        {
            lock (gate)
            {
                foreach (var pair in files)
                {
                    job.Pump();
                    string destination = Path.Combine(stageRoot, pair.Key);
                    using var pinned = new ModpackContentPath.PinnedDirectory(Path.GetDirectoryName(destination), create: true);
                    string temp = U.IoPath(Path.Combine(Path.GetDirectoryName(destination), ".pel-asset-" + Guid.NewGuid().ToString("N")));
                    try
                    {
                        pair.Value.Position = 0;
                        using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                            TransferMetrics.CopyAsync(pair.Value, output, job.CancellationToken).GetAwaiter().GetResult();
                        job.CancellationToken.ThrowIfCancellationRequested();
                        if (!File.Exists(U.IoPath(destination))) File.Move(temp, U.IoPath(destination));
                        else if (!FileTransfer.IsUsable(destination, Path.GetFileName(pair.Key), pair.Value.Length))
                            throw new IOException("暂存资源与原版校验值不一致：" + pair.Key);
                    }
                    finally { U.TryDelete(temp); }
                }
                Release();
            }
        }

        private void Release()
        {
            foreach (var file in files.Values) file.Dispose();
            files.Clear();
            foreach (var directory in directories.Values) directory.Dispose();
            directories.Clear();
        }

        public void Dispose() { lock (gate) Release(); }
    }
}
