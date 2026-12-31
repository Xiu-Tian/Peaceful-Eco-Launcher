using System;
using System.IO;
using System.Threading;
using Geode.Core;

namespace Pel
{
    // Read-only access to the owning game's verified files. Use independent
    // copies: a loader installer can open the staged files for writing.
    internal sealed class StagedDownloadReuse : IDisposable
    {
        private static readonly AsyncLocal<StagedDownloadReuse> current = new AsyncLocal<StagedDownloadReuse>();
        private readonly StagedDownloadReuse previous;
        private readonly string workspacePrefix, gameRoot;
        private readonly BorrowedAssetFiles borrowedAssets;
        internal static bool IsActive => current.Value != null;

        internal StagedDownloadReuse(string workspace, string gameRoot, BorrowedAssetFiles borrowedAssets)
        {
            workspacePrefix = Path.GetFullPath(workspace).TrimEnd('\\') + "\\";
            this.gameRoot = Path.GetFullPath(gameRoot);
            this.borrowedAssets = borrowedAssets;
            previous = current.Value;
            current.Value = this;
        }

        internal static long TryBorrowAsset(string destination, string sha1, long size, CancellationToken ct) =>
            current.Value?.borrowedAssets.TryBorrow(destination, sha1, size, ct) ?? -1;

        internal static void MaterializeBorrowedAssets(Job job) => current.Value?.borrowedAssets.Materialize(job);

        internal static bool TryCopy(string destination, string sha1, long size, CancellationToken ct)
            => TryCopyRelativeToStage(destination, destination, sha1, size, ct, false);

        internal static bool TryCopyLibraryToScratch(string libraryPath, string scratch, string sha1, long size, CancellationToken ct)
            => TryCopyRelativeToStage(libraryPath, scratch, sha1, size, ct, true);

        private static bool TryCopyRelativeToStage(string stagedPath, string destination, string sha1, long size, CancellationToken ct, bool libraryOnly)
        {
            var scope = current.Value;
            if (scope == null || !LaunchDependencies.HasDigest(sha1)) return false;
            string dest = Path.GetFullPath(destination);
            string staged = Path.GetFullPath(stagedPath);
            if (!staged.StartsWith(scope.workspacePrefix, StringComparison.OrdinalIgnoreCase)) return false;
            string relative = staged.Substring(scope.workspacePrefix.Length);
            if (libraryOnly && !relative.StartsWith(@"libraries\", StringComparison.OrdinalIgnoreCase)) return false;
            if (!relative.StartsWith(@"assets\objects\", StringComparison.OrdinalIgnoreCase)
                && !relative.StartsWith(@"assets\indexes\", StringComparison.OrdinalIgnoreCase)
                && !relative.StartsWith(@"libraries\", StringComparison.OrdinalIgnoreCase))
            {
                string[] parts = relative.Split('\\');
                if (parts.Length != 3 || !parts[0].Equals("versions", StringComparison.OrdinalIgnoreCase)
                    || !parts[2].Equals(parts[1] + ".jar", StringComparison.OrdinalIgnoreCase)) return false;
            }

            string source = Path.Combine(scope.gameRoot, relative);
            if (!File.Exists(U.IoPath(source)) || File.Exists(U.IoPath(dest))) return false;
            string temp = null;
            try
            {
                ct.ThrowIfCancellationRequested();
                using (var sourceParent = new ModpackContentPath.PinnedDirectory(Path.GetDirectoryName(source)))
                using (var input = new FileStream(U.IoPath(source), FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    ModpackContentPath.VerifyHandle(input.SafeFileHandle, source, false);
                    if (input.Length <= 0 || (size > 0 && input.Length != size)) return false;
                    using var destParent = new ModpackContentPath.PinnedDirectory(Path.GetDirectoryName(dest), create: true);
                    temp = U.IoPath(Path.Combine(Path.GetDirectoryName(dest), ".pel-reuse-" + Guid.NewGuid().ToString("N")));
                    using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        // Hash the very same bytes copied into the private stage.
                        using var hash = System.Security.Cryptography.SHA1.Create();
                        byte[] buffer = new byte[64 * 1024];
                        int read;
                        while ((read = input.Read(buffer, 0, buffer.Length)) != 0)
                        {
                            ct.ThrowIfCancellationRequested();
                            hash.TransformBlock(buffer, 0, read, null, 0);
                            output.Write(buffer, 0, read);
                        }
                        hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                        if (!string.Equals(U.Hex(hash.Hash), sha1, StringComparison.OrdinalIgnoreCase)) return false;
                    }
                    ct.ThrowIfCancellationRequested();
                    // The foreground processor may have completed the same
                    // scratch file while the speculative copy was hashing.
                    File.Move(temp, U.IoPath(dest));
                    temp = null;
                    DownloadPerformance.Count("file.installed-reuse|" + DownloadPerformance.Group(dest), input.Length);
                    return true;
                }
            }
            catch (IOException ex) when (!FileTransfer.IsDiskFull(ex)) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            finally { if (temp != null) U.TryDelete(temp); }
        }

        public void Dispose() { current.Value = previous; }
    }
}
