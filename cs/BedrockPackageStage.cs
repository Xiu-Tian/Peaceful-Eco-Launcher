using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Pel
{
    // A compatibility retry gets a private local copy. The original remains
    // available for another attempt until Windows confirms the exact version.
    internal sealed class BedrockPackageStage : IDisposable
    {
        private readonly string directory;
        internal string FileName { get; }
        private bool ownsFile;

        private BedrockPackageStage(string root)
        {
            directory = Path.Combine(root, "PEL-" + Guid.NewGuid().ToString("N"));
            FileName = Path.Combine(directory, "Minecraft.msixvc");
        }

        // A new install can avoid a broken secondary package volume. An update
        // must let Windows service the existing installation, not request a move.
        internal static string InstallVolume(List<BedrockGame.VolumeInfo> volumes, BedrockRegistration current)
        {
            if (current.Installed.Length > 0) return "";
            var system = Path.GetPathRoot(Environment.SystemDirectory);
            var volume = volumes.Find(v => string.IsNullOrEmpty(v.Problem) &&
                v.Path.StartsWith(system, StringComparison.OrdinalIgnoreCase));
            if (volume == null)
                throw new IOException("系统盘没有可用的 Windows 应用安装卷。请检查安装位置，或通过 Microsoft Store 安装。");
            return volume.IsDefault ? "" : volume.Path;
        }

        internal static Task<BedrockPackageStage> PrepareAsync(string source, long bytes, string md5,
            string firstInstallPath, Action<InstallProgress> report, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!Path.IsPathRooted(local)) throw new IOException("没有可用的本地用户目录，无法准备兼容安装包。");
            string temp = Path.Combine(local, "Temp");
            return CopyAsync(Directory.Exists(temp) ? temp : local, source, bytes, md5, firstInstallPath, report, ct);
        }

        private static async Task<BedrockPackageStage> CopyAsync(string local, string source, long bytes, string md5,
            string firstInstallPath, Action<InstallProgress> report, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (bytes <= 0 || new FileInfo(source).Length != bytes)
                throw new IOException("基岩版安装包发生变化，请重新校验后再安装。");
            var drive = new DriveInfo(Path.GetPathRoot(local));
            if (drive.DriveType != DriveType.Fixed || !drive.IsReady ||
                (File.GetAttributes(local) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("无法使用此本地用户目录临时存放安装包。请通过 Microsoft Store 安装。");
            // The automatic retry keeps the user's volume. Only reserve both
            // copies on the temp drive when it is also the installation drive.
            var target = string.IsNullOrEmpty(firstInstallPath) ? null : new DriveInfo(Path.GetPathRoot(firstInstallPath));
            if (target != null && !target.IsReady)
                throw new IOException("安装盘不可用，请检查基岩版安装位置。原安装包已保留。");
            bool sameDrive = string.Equals(drive.Name, target?.Name, StringComparison.OrdinalIgnoreCase);
            CheckSpace(drive.AvailableFreeSpace, target?.AvailableFreeSpace ?? 0, bytes, target != null, sameDrive);

            var stage = new BedrockPackageStage(local);
            Directory.CreateDirectory(stage.directory);
            try
            {
                var copy = BedrockDownloader.LocalProgress("复制本地兼容安装包", bytes, report);
                using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1048576, true))
                using (var output = new FileStream(stage.FileName, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1048576, true))
                {
                    stage.ownsFile = true;
                    var buffer = new byte[1048576];
                    int read;
                    long copied = 0;
                    while ((read = await input.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
                    {
                        copied += read;
                        if (copied > bytes) throw new InvalidDataException("基岩版安装包在复制过程中发生变化。");
                        await output.WriteAsync(buffer, 0, read, ct).ConfigureAwait(false);
                        copy(copied);
                    }
                }
                ct.ThrowIfCancellationRequested();
                var check = BedrockDownloader.LocalProgress("校验本地兼容安装包", bytes, report);
                var hash = await BedrockDownloader.HashFileAsync(stage.FileName, check, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (new FileInfo(stage.FileName).Length != bytes || !string.Equals(md5, hash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("本地安装副本与版本目录的校验值不符，已停止部署。请检查磁盘后重试。");
                return stage;
            }
            catch { stage.Dispose(); throw; }
        }

        private static void CheckSpace(long localFree, long targetFree, long bytes, bool firstInstall, bool sameDrive)
        {
            if (localFree < bytes)
                throw new IOException("本地用户目录所在盘空间不足，无法创建兼容安装包。请先释放空间，原安装包已保留。");
            if (firstInstall && targetFree - (sameDrive ? bytes : 0) < bytes)
                throw new IOException("安装盘预计可用空间不足。原安装包已保留，请释放空间或选择其他安装位置。");
        }

        public void Dispose()
        {
            // Never recurse or clean by wildcard, even if another file appeared.
            try
            {
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return;
                if (ownsFile) { File.Delete(FileName); ownsFile = false; }
                Directory.Delete(directory, false);
            }
            catch (DirectoryNotFoundException) { }
            catch (Exception ex)
            {
                try { Geode.Core.Log.Warn("未能清理基岩版临时副本：" + ex.GetType().Name); } catch { }
            }
        }
    }
}
