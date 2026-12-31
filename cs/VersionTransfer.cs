using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Pel
{
    /// <summary>Moves one isolated versions\&lt;id&gt; directory between registered .minecraft roots.</summary>
    internal static class VersionTransfer
    {
        private sealed class TransferFile
        {
            public string Path;
            public long Size;
        }

        private static bool SafeId(string id)
        {
            return !string.IsNullOrWhiteSpace(id) && id != "." && id != ".."
                && string.Equals(Path.GetFileName(id), id, StringComparison.Ordinal)
                && id.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
        }

        private static bool ContainsRoot(IEnumerable<string> roots, string candidate)
        {
            return roots.Any(root => string.Equals(Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(candidate).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase));
        }

        internal static void ValidateVersionDependencies(string id,
            Dictionary<string, Dictionary<string, object>> sourceVersions,
            Dictionary<string, Dictionary<string, object>> targetVersions)
        {
            Dictionary<string, object> selected;
            if (!sourceVersions.TryGetValue(id, out selected))
                throw new InvalidOperationException("源目录中找不到版本配置「" + id + "」");

            foreach (var version in sourceVersions)
            {
                if (string.Equals(version.Key, id, StringComparison.OrdinalIgnoreCase)) continue;
                if (VersionLifecycle.HasReference(version.Value, id))
                    throw new InvalidOperationException("「" + version.Key + "」依赖当前版本「" + id
                        + "」，按 PCL2 的版本目录方式不能单独移走它，否则该版本会无法启动。");
            }

            var pending = new Queue<string>();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var key in new[] { "inheritsFrom", "jar" })
            {
                string parent = Json.Str(selected.ContainsKey(key) ? selected[key] : null);
                if (!string.IsNullOrWhiteSpace(parent)) pending.Enqueue(parent);
            }
            while (pending.Count > 0)
            {
                string parent = pending.Dequeue();
                if (string.Equals(parent, id, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("版本「" + id + "」的继承关系指向自身，无法安全转移");
                if (!visited.Add(parent)) continue;
                Dictionary<string, object> parentConfig;
                if (!targetVersions.TryGetValue(parent, out parentConfig))
                    throw new InvalidOperationException("目标 .minecraft 缺少基础版本「" + parent
                        + "」。按 PCL2 的版本目录方式，本次只转移选中的文件夹；请先在目标目录安装该基础版本。");
                foreach (var key in new[] { "inheritsFrom", "jar" })
                {
                    string ancestor = Json.Str(parentConfig.ContainsKey(key) ? parentConfig[key] : null);
                    if (!string.IsNullOrWhiteSpace(ancestor)) pending.Enqueue(ancestor);
                }
            }
        }

        private static void ValidateVersionDependencies(string id, Settings settings, string sourceRoot, string targetRoot)
        {
            Dictionary<string, Dictionary<string, object>> sourceVersions;
            Dictionary<string, Dictionary<string, object>> targetVersions;
            using (Store.UseGameDir(sourceRoot)) sourceVersions = VersionLifecycle.ReadAll(settings);
            using (Store.UseGameDir(targetRoot)) targetVersions = VersionLifecycle.ReadAll(settings);
            ValidateVersionDependencies(id, sourceVersions, targetVersions);
        }

        internal static object Start(Dictionary<string, object> body)
        {
            var settings = Store.LoadSettings();
            LibraryFolders.FlattenHiddenGroups(settings);
            string id = Json.Str(body != null && body.ContainsKey("id") ? body["id"] : null);
            if (!SafeId(id)) throw new InvalidOperationException("版本 ID 无效，无法转移");
            string sourceRoot = Store.NormalizeMcDir(Store.McDir);
            string targetRaw = Json.Str(body != null && body.ContainsKey("targetGameDir") ? body["targetGameDir"] : null);
            string targetRoot = Store.NormalizeMcDir(targetRaw);
            VersionLifecycle.RequireInstanceTarget(targetRoot, id);
            var roots = Store.RegisteredGameDirs(settings);
            if (!ContainsRoot(roots, sourceRoot)) throw new InvalidOperationException("源游戏目录已不在存储位置列表中");
            if (!ContainsRoot(roots, targetRoot)) throw new InvalidOperationException("目标游戏目录未登记，请先在存储位置中添加");
            if (string.Equals(sourceRoot, targetRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("请选择另一个 .minecraft 目录");
            ValidateVersionDependencies(id, settings, sourceRoot, targetRoot);

            string label = id + " → " + Path.GetFileName(Path.GetDirectoryName(targetRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
            if (Tasks.Busy)
            {
                int position;
                string key = null;
                key = InstallQueue.AddWithKey("transfer", label, () => StartNow(id, sourceRoot, targetRoot, key), null, out position, sourceRoot);
                InstallQueue.Pump();
                return new Dictionary<string, object>
                {
                    { "started", false }, { "queued", true }, { "position", position },
                    { "queueKey", key }, { "task", Tasks.Current.ToJson() },
                };
            }
            return StartNow(id, sourceRoot, targetRoot, null);
        }

        private static object StartNow(string id, string sourceRoot, string targetRoot, string queueKey)
        {
            string destination = Path.Combine(targetRoot, "versions", id);
            Tasks.Run("transfer", id, tick => TransferAsync(id, sourceRoot, targetRoot, tick), null,
                destination, queueKey, sourceRoot);
            return new Dictionary<string, object> { { "started", true }, { "task", Tasks.Current.ToJson() } };
        }

        private static void Collect(string directory, List<string> directories, List<TransferFile> files, Action<int> scanProgress)
        {
            Tasks.ThrowIfCancelled();
            var attributes = File.GetAttributes(directory);
            if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("版本目录中包含符号链接或联接点，为保护其他目录未执行转移");
            directories.Add(directory);
            foreach (string child in Directory.GetDirectories(directory)) Collect(child, directories, files, scanProgress);
            foreach (string file in Directory.GetFiles(directory))
            {
                Tasks.ThrowIfCancelled();
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("版本目录中包含符号链接文件，为保护外部数据未执行转移");
                files.Add(new TransferFile { Path = file, Size = new FileInfo(file).Length });
                if (files.Count % 128 == 0 && scanProgress != null) scanProgress(files.Count);
            }
        }

        private static IDisposable Reserve(string root, string id)
        {
            if (!VersionDeletionService.TryReserveIdentityChange(root, id, id, out var lease, out var reason))
                throw new InvalidOperationException("版本暂时不能转移：" + reason);
            return lease;
        }

        private const string BackupPrefix = ".pel-transfer-backup-";

        // No path from a journal may select another root. Pending backups are complete;
        // committed ones can be partly pruned, and must never replace a live instance.
        internal static IEnumerable<string> RecoverTransfers(string versions)
        {
            var notices = new List<string>();
            if (!Directory.Exists(versions) || (File.GetAttributes(versions) & FileAttributes.ReparsePoint) != 0)
                return notices;
            foreach (string marker in Directory.GetFiles(versions, BackupPrefix + "*.*"))
            {
                string suffix = Path.GetExtension(marker);
                if (suffix != ".pending" && suffix != ".committed") continue;
                string name = Path.GetFileNameWithoutExtension(marker);
                if (!name.StartsWith(BackupPrefix, StringComparison.Ordinal)
                    || !Guid.TryParseExact(name.Substring(BackupPrefix.Length), "N", out _)) continue;
                string backup = Path.Combine(versions, name);
                try
                {
                    if ((File.GetAttributes(marker) & FileAttributes.ReparsePoint) != 0) continue;
                    using (var input = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Delete))
                    {
                        if (input.Length > 1024) continue;
                        using var reader = new StreamReader(input);
                        string id = reader.ReadToEnd();
                        if (!SafeId(id) || id.TrimEnd(' ', '.') != id || id.StartsWith(".pel-", StringComparison.OrdinalIgnoreCase)) continue;
                        if (!Directory.Exists(backup)) continue;
                        string source = Path.Combine(versions, id);
                        if (suffix == ".pending" && !Directory.Exists(source) && !File.Exists(source)
                            && (File.GetAttributes(backup) & FileAttributes.ReparsePoint) == 0
                            && File.Exists(Path.Combine(backup, id + ".json")))
                        {
                            Directory.Move(backup, source);
                            notices.Add("已恢复中断转移的源版本：" + id + "。请核对目标目录。");
                            File.Delete(marker);
                        }
                        else notices.Add("转移留下的备份已保留，请核对：" + backup);
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                { notices.Add("未能恢复转移备份，请核对：" + backup); }
            }
            return notices;
        }

        private static void VerifySnapshot(string source, string backup, string stage,
            List<string> directories, List<TransferFile> files)
        {
            // Only the private, renamed source tree is inspected here. A write to the
            // original path during the copy must not silently disappear on cleanup.
            var currentDirs = new List<string>();
            var currentFiles = new List<TransferFile>();
            Collect(backup, currentDirs, currentFiles, null);
            var expectedDirs = new HashSet<string>(directories.Select(d => d.Substring(source.Length)), StringComparer.Ordinal);
            var expectedFiles = new HashSet<string>(files.Select(f => f.Path.Substring(source.Length)), StringComparer.Ordinal);
            if (!expectedDirs.SetEquals(currentDirs.Select(d => d.Substring(backup.Length)))
                || !expectedFiles.SetEquals(currentFiles.Select(f => f.Path.Substring(backup.Length))))
                throw new IOException("转移期间源目录的文件或子目录发生变化，已停止转移。");
            using var hash = System.Security.Cryptography.SHA256.Create();
            foreach (var file in currentFiles)
            {
                Tasks.ThrowIfCancelled();
                string relative = file.Path.Substring(backup.Length + 1);
                string copy = Path.Combine(stage, relative);
                using var original = File.OpenRead(file.Path);
                using var staged = File.OpenRead(copy);
                if (original.Length != staged.Length || !hash.ComputeHash(original).SequenceEqual(hash.ComputeHash(staged)))
                    throw new IOException("转移期间文件内容发生变化或复制不完整：" + relative);
            }
        }

        internal static List<InstanceRecord> BuildTargetInstanceRecords(IEnumerable<InstanceRecord> existing,
            string id, InstanceRecord sourceRecord)
        {
            var result = (existing ?? Enumerable.Empty<InstanceRecord>())
                .Where(item => !string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase))
                .Select(item => item.Clone()).ToList();
            if (sourceRecord != null) result.Add(sourceRecord.Clone());
            return result;
        }

        private static string RecordSignature(IEnumerable<InstanceRecord> records)
        {
            return Json.Stringify((records ?? Enumerable.Empty<InstanceRecord>())
                .Select(record => Json.Stringify(record.ToJson()))
                .OrderBy(value => value, StringComparer.Ordinal).ToList());
        }

        private static void DeleteTree(string directory)
        {
            if (!Directory.Exists(directory)) return;
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("暂存目录已被替换，停止清理：" + directory);
            foreach (string child in Directory.GetDirectories(directory)) DeleteTree(child);
            foreach (string file in Directory.GetFiles(directory))
            {
                try { File.SetAttributes(file, FileAttributes.Normal); } catch { }
                File.Delete(file);
            }
            try { File.SetAttributes(directory, FileAttributes.Directory); } catch { }
            Directory.Delete(directory, false);
        }

        private static async Task<Dictionary<string, object>> TransferAsync(string id, string sourceRoot, string targetRoot,
            Action<InstallProgress> report)
        {
            using var sourceLease = Reserve(sourceRoot, id);
            using var targetLease = Reserve(targetRoot, id);
            await ModUpdates.WaitForExit(id, report).ConfigureAwait(false);
            var settings = Store.LoadSettings();
            if (!ContainsRoot(settings.GameDirs, sourceRoot) || !ContainsRoot(settings.GameDirs, targetRoot))
                throw new IOException("游戏目录已移除，无法转移。");
            string source;
            using (Store.UseGameDir(sourceRoot)) source = Path.GetFullPath(Store.VersionDir(settings, id));
            string sourceVersions = Path.GetFullPath(Path.Combine(sourceRoot, "versions"));
            string targetVersions = Path.GetFullPath(Path.Combine(targetRoot, "versions"));
            string destination = Path.GetFullPath(Path.Combine(targetVersions, id));
            string stage = Path.Combine(targetVersions, ".pel-transfer-" + Guid.NewGuid().ToString("N"));
            string backup = Path.Combine(sourceVersions, BackupPrefix + Guid.NewGuid().ToString("N"));
            string pending = backup + ".pending", committed = backup + ".committed";
            VersionLifecycle.RequirePathLength(committed);
            VersionLifecycle.RequirePathLength(backup, directory: true);
            VersionLifecycle.RequirePathLength(stage, directory: true);
            VersionLifecycle.RequirePathLength(Path.Combine(stage, id + ".json"));
            if (!string.Equals(Path.GetDirectoryName(source), sourceVersions, StringComparison.OrdinalIgnoreCase)
                || (File.GetAttributes(sourceVersions) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("请先把源版本移出旧分组或联接目录。");
            string sourcePrefix = sourceVersions.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string targetPrefix = targetVersions.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!source.StartsWith(sourcePrefix, StringComparison.OrdinalIgnoreCase) || !destination.StartsWith(targetPrefix, StringComparison.OrdinalIgnoreCase))
                throw new IOException("版本目录超出 .minecraft\\versions 范围，已停止转移");
            if (!Directory.Exists(source)) throw new DirectoryNotFoundException("源版本目录不存在：" + source);
            if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0) throw new IOException("源版本目录是联接点，未执行转移");
            if (File.Exists(Path.Combine(source, ".installing"))) throw new InvalidOperationException("版本正在安装或修复，请完成后再转移");
            if (Launcher.IsRunning(id, sourceRoot)) throw new InvalidOperationException("游戏正在运行，请关闭游戏后再转移");
            if (Directory.Exists(destination) || File.Exists(destination)) throw new InvalidOperationException("目标 .minecraft\\versions 中已有同名版本，未覆盖任何文件");
            ValidateVersionDependencies(id, settings, sourceRoot, targetRoot);

            InstanceRecord record;
            using (Store.UseGameDir(sourceRoot)) record = Instances.Find(id)?.Clone();
            List<InstanceRecord> previousTargetRecords;
            using (Store.UseGameDir(targetRoot))
                previousTargetRecords = Instances.Load()
                    .Where(item => string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase))
                    .Select(item => item.Clone()).ToList();
            if (previousTargetRecords.Count > 0)
                Geode.Core.Log.Warn("目标 .minecraft 留有同 ID 实例登记，但没有对应版本文件夹；转移提交时会替换该残留登记：" + id + "；" + targetRoot);

            var directories = new List<string>();
            var files = new List<TransferFile>();
            report(new InstallProgress { Phase = "扫描版本文件", OverallPercent = 0 });
            Collect(source, directories, files, count => report(new InstallProgress { Phase = "扫描版本文件", Done = count, OverallPercent = 0 }));
            long totalBytes = 0;
            foreach (var file in files)
            {
                if (file.Size > long.MaxValue - totalBytes) throw new IOException("版本目录过大，无法计算安全的转移进度");
                totalBytes += file.Size;
            }
            if (Directory.Exists(targetVersions) && (File.GetAttributes(targetVersions) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("目标 versions 目录是联接点，未执行转移");
            Directory.CreateDirectory(targetVersions);
            Directory.CreateDirectory(stage);

            long copiedBytes = 0;
            int copiedFiles = 0;
            FileStream journal = null;
            bool sourceRenamed = false;
            bool targetPublished = false;
            bool targetRecordSaved = false;
            bool sourceRecordSaved = false;
            bool rootMetadataMoved = false;
            try
            {
                report(new InstallProgress { Phase = "复制版本文件", Total = files.Count, TotalBytes = totalBytes, OverallPercent = 0 });
                foreach (string directory in directories)
                {
                    Tasks.ThrowIfCancelled();
                    string relative = directory.Substring(source.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    string targetDirectory = relative.Length == 0 ? stage : Path.Combine(stage, relative);
                    Directory.CreateDirectory(targetDirectory);
                    try { Directory.SetLastWriteTimeUtc(targetDirectory, Directory.GetLastWriteTimeUtc(directory)); } catch { }
                }
                var buffer = new byte[128 * 1024];
                foreach (var file in files)
                {
                    Tasks.ThrowIfCancelled();
                    string relative = file.Path.Substring(source.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    string targetFile = Path.Combine(stage, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(targetFile));
                    using (var input = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read, buffer.Length, FileOptions.SequentialScan))
                    using (var output = new FileStream(targetFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, buffer.Length, FileOptions.SequentialScan))
                    {
                        long fileBytes = 0;
                        int read;
                        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            Tasks.ThrowIfCancelled();
                            output.Write(buffer, 0, read);
                            fileBytes += read;
                            copiedBytes += read;
                            report(new InstallProgress { Phase = "复制版本文件", Done = copiedFiles, Total = files.Count,
                                Bytes = copiedBytes, TotalBytes = totalBytes,
                                OverallPercent = totalBytes > 0 ? copiedBytes * 85.0 / totalBytes : 85 });
                        }
                        output.Flush(true);
                        if (fileBytes != file.Size) throw new IOException("源文件在转移期间发生变化，已取消以保护版本文件：" + relative);
                    }
                    try
                    {
                        File.SetLastWriteTimeUtc(targetFile, File.GetLastWriteTimeUtc(file.Path));
                        File.SetAttributes(targetFile, File.GetAttributes(file.Path) & ~FileAttributes.ReparsePoint);
                    }
                    catch { }
                    copiedFiles++;
                    report(new InstallProgress { Phase = "复制版本文件", Done = copiedFiles, Total = files.Count,
                        Bytes = copiedBytes, TotalBytes = totalBytes,
                        OverallPercent = totalBytes > 0 ? copiedBytes * 85.0 / totalBytes : 85 });
                }
                Tasks.ThrowIfCancelled();
                report(new InstallProgress { Phase = "提交到目标目录", Done = files.Count, Total = files.Count,
                    Bytes = totalBytes, TotalBytes = totalBytes, OverallPercent = 95 });

                // Rename first: after this point external writers using the old path
                // cannot change the tree we're about to verify and prune.
                Tasks.ThrowIfCancelled();
                if (Launcher.IsRunning(id, sourceRoot)) throw new IOException("游戏已启动，已停止转移");
                var marker = System.Text.Encoding.UTF8.GetBytes(id);
                journal = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.Delete);
                journal.Write(marker, 0, marker.Length);
                journal.Flush(true);
                Directory.Move(source, backup);
                sourceRenamed = true;
                VerifySnapshot(source, backup, stage, directories, files);
                report(new InstallProgress { Phase = "提交版本登记", Done = files.Count, Total = files.Count,
                    Bytes = totalBytes, TotalBytes = totalBytes, OverallPercent = 95.5 });
                Tasks.ThrowIfCancelled();
                if (Directory.Exists(source) || File.Exists(source))
                    throw new IOException("源目录已被其他程序重新创建，停止转移。");
                Directory.Move(stage, destination);
                targetPublished = true;

                using (Store.UseResolvedGameDir(targetRoot))
                    targetRecordSaved = Instances.Update(current =>
                    {
                        var matching = current.Where(item => string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase));
                        if (RecordSignature(matching) != RecordSignature(previousTargetRecords))
                            throw new IOException("转移期间目标实例登记发生变化，已停止转移。");
                        return record != null || previousTargetRecords.Count > 0
                            ? BuildTargetInstanceRecords(current, id, record) : null;
                    });
                using (Store.UseResolvedGameDir(sourceRoot))
                    sourceRecordSaved = Instances.Update(current =>
                    {
                        var matching = current.Where(item => string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase));
                        if (RecordSignature(matching) != RecordSignature(record == null ? null : new[] { record }))
                            throw new IOException("转移期间源实例登记发生变化，已停止转移。");
                        if (record == null) return null;
                        current.RemoveAll(item => string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase));
                        return current;
                    });
                LibraryFolders.MoveVersionRoot(id, sourceRoot, targetRoot);
                rootMetadataMoved = true;
                if (Directory.Exists(source) || File.Exists(source))
                    throw new IOException("登记期间源目录已被重新创建，已停止转移。");
                File.Move(pending, committed);
            }
            catch (Exception error)
            {
                // A failed metadata undo must not prevent restoring the game files.
                // Never recursively delete an already visible destination.
                var failures = new List<string>();
                void Undo(Action action)
                {
                    try { action(); }
                    catch (Exception ex) { failures.Add(ex.Message); }
                }
                if (sourceRenamed) Undo(() => Directory.Move(backup, source));
                if (sourceRecordSaved) Undo(() =>
                {
                    using (Store.UseResolvedGameDir(sourceRoot))
                        Instances.Update(current =>
                        {
                            if (current.Any(item => string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase)))
                                throw new IOException("源实例已有新登记，未覆盖。");
                            current.Add(record);
                            return current;
                        });
                });
                if (targetRecordSaved) Undo(() =>
                {
                    using (Store.UseResolvedGameDir(targetRoot))
                        Instances.Update(current =>
                        {
                            var list = BuildTargetInstanceRecords(current, id, null);
                            list.AddRange(previousTargetRecords);
                            return list;
                        });
                });
                if (rootMetadataMoved) Undo(() => LibraryFolders.MoveVersionRoot(id, targetRoot, sourceRoot));
                if (!targetPublished) Undo(() => DeleteTree(stage));
                if (journal != null && (!sourceRenamed || !Directory.Exists(backup))) Undo(() => File.Delete(pending));
                if (failures.Count > 0 || targetPublished)
                    throw new IOException(error.Message + (targetPublished ? " 已保留目标副本：" + destination : "")
                        + (Directory.Exists(backup) ? " 请核对源备份：" + backup : "")
                        + (failures.Count > 0 ? " 恢复未完成：" + string.Join("；", failures) : ""), error);
                throw;
            }
            finally { journal?.Dispose(); }

            // Irreversible boundary: no exception below this line can roll back
            // the published instance or turn a partial backup into a live source.
            var warnings = new List<string>();
            try
            {
                report(new InstallProgress { Phase = "清理源目录", Total = files.Count, TotalBytes = totalBytes, OverallPercent = 96 });
                long deletedBytes = 0;
                int deletedFiles = 0;
                foreach (var file in files)
                {
                    string relative = file.Path.Substring(source.Length + 1);
                    string oldFile = Path.Combine(backup, relative);
                    if ((File.GetAttributes(oldFile) & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(oldFile, FileAttributes.Normal);
                    File.Delete(oldFile);
                    deletedBytes += file.Size;
                    report(new InstallProgress { Phase = "清理源目录", Done = ++deletedFiles, Total = files.Count,
                        Bytes = deletedBytes, TotalBytes = totalBytes,
                        OverallPercent = totalBytes > 0 ? 96 + deletedBytes * 3.0 / totalBytes : 99 });
                }
                for (int i = directories.Count - 1; i >= 0; i--)
                    Directory.Delete(backup + directories[i].Substring(source.Length), false);
                File.Delete(committed);
            }
            catch (Exception ex)
            {
                warnings.Add("旧目录清理未完成，请核对：" + backup + "（" + ex.Message + "）");
            }
            try
            {
                report(new InstallProgress { Phase = "转移完成", Done = files.Count, Total = files.Count,
                    Bytes = totalBytes, TotalBytes = totalBytes, OverallPercent = 99 });
            }
            catch (Exception ex) { warnings.Add("完成通知失败：" + ex.Message); }
            var result = new Dictionary<string, object> { { "bytes", totalBytes }, { "source", source }, { "destination", destination } };
            if (warnings.Count > 0) result["warning"] = "转移已完成。" + string.Join("；", warnings);
            return result;
        }
    }
}
