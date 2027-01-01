using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Geode.Core;

namespace Pel
{
    internal static partial class ModUpdates
    {
        internal sealed class RoomFile
        {
            internal string Name, Url, Hash, Strong, Id, Project;
            internal string Source = "Modrinth";
            internal bool Direct => Source == "房主直传";
            internal string Checkpoint;
            internal long Size;
        }

        internal sealed class RoomPlan
        {
            internal RoomScan Scan;
            internal string Peer, OtherRevision;
            internal readonly string Token = Guid.NewGuid().ToString("N");
            internal readonly DateTime Expires = DateTime.UtcNow.AddMinutes(5);
            internal readonly List<RoomFile> Files = new List<RoomFile>();
            internal readonly List<string> Skipped = new List<string>();
            internal readonly HashSet<string> Notes = new HashSet<string>();
            internal bool UsesDirect => Files.Any(f => f.Direct);
            internal object Preview() => new {
                token = Token, target = Path.Combine(Scan.Target.GameDir, "mods"),
                files = Files.Select(f => new { name = f.Name, source = f.Source, project = f.Project, size = f.Size,
                    direct = f.Direct, digest = f.Direct ? f.Strong : null }).ToArray(),
                notes = Notes.ToArray(),
                skipped = Skipped.ToArray()
            };
        }

        // The peer supplies neither paths nor links. Only exact provider records can enter the plan.
        internal static RoomFile ResolveRoomFile(RoomInventory local, RoomMod mod, object record)
        {
            if (!Json.Arr(Json.Pick(record, "game_versions")).Contains(local.mc)
                || !Json.Arr(Json.Pick(record, "loaders")).Contains(local.loader)) return null;
            var file = Json.Arr(Json.Pick(record, "files")).FirstOrDefault(f =>
                string.Equals(Json.Str(Json.Pick(f, "hashes", "sha512")), mod.hash, StringComparison.OrdinalIgnoreCase));
            string name = Json.Str(Json.Pick(file, "filename"), "");
            string url = Json.Str(Json.Pick(file, "url"), "");
            string hash = Json.Str(Json.Pick(file, "hashes", "sha1"), "");
            string project = Json.Str(Json.Pick(record, "project_id"), "");
            long size = Json.Long(Json.Pick(file, "size"));
            if (project.Length == 0 || !project.All(char.IsLetterOrDigit)
                || hash.Length != 40 || !hash.All(Uri.IsHexDigit) || size <= 0 || size > 512L * 1024 * 1024
                || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.StartsWith(".") || name.Length > 180
                || !name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)
                || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https"
                || uri.Host != "cdn.modrinth.com" || !uri.IsDefaultPort || uri.UserInfo != ""
                || !uri.AbsolutePath.StartsWith("/data/" + project + "/", StringComparison.Ordinal)) return null;
            return new RoomFile { Name = name, Url = url, Hash = hash, Strong = mod.hash, Size = size, Id = mod.id, Project = project };
        }

        internal static RoomFile ResolveRoomCurseFile(RoomInventory local, RoomMod mod, object response, CancellationToken ct)
        {
            if (mod.Sha1 == null) return null;
            // A CurseForge fingerprint is a lookup hint, not a file identity. Never use
            // partialMatches, latestFiles or a filename search to substitute a different JAR.
            var record = ExactCurseFile(response, mod.Sha1, mod.Size);
            if (record == null || Json.Bool(Json.Pick(record, "isServerPack")) || Json.Bool(Json.Pick(record, "isEarlyAccessContent"))
                || Json.Long(Json.Pick(record, "gameId"), 432) != 432
                || (record.ContainsKey("fileFingerprint") && Json.Long(record["fileFingerprint"], -1) != mod.Fingerprint)) return null;
            var version = CurseForgeSearch.ParseVersionFile(record, Json.Long(record["modId"]), local.mc, local.loader);
            var file = version?.PrimaryFile();
            if (file == null || file.Filename.StartsWith(".") || file.Filename.Length > 180
                || !string.Equals(file.Sha1, mod.Sha1, StringComparison.OrdinalIgnoreCase)) return null;
            string url = file.Url;
            if (string.IsNullOrWhiteSpace(url)) url = CurseForgeSearch.DownloadUrl(version.ProjectId, version.Id, ct, true);
            if (string.IsNullOrWhiteSpace(url)) return null;
            Downloader.ValidateCurseForgeUrl(url);
            return new RoomFile { Name = file.Filename, Url = url, Hash = mod.Sha1, Strong = mod.hash,
                Size = mod.Size, Id = mod.id, Project = version.ProjectId, Source = "CurseForge" };
        }

        private static void FillRoomFallback(RoomPlan plan, Dictionary<RoomMod, RoomFile> candidates,
            Dictionary<string, object> modrinth, bool direct, CancellationToken ct)
        {
            var missing = candidates.Where(pair => pair.Value == null).Select(pair => pair.Key).ToList();
            if (missing.Count == 0) return;
            if (missing.RemoveAll(m => m.Sha1 == null) > 0)
                plan.Notes.Add("部分文件缺少 CurseForge 指纹，请让对方更新 PEL 并重新检测。");
            if (missing.Count == 0) return;
            object response;
            try
            {
                using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct);
                probe.CancelAfter(Downloader.MetaTimeoutMs);
                var fingerprints = missing.Select(m => m.Fingerprint).Distinct().ToArray();
                string json = Downloader.CurseForgeFingerprintsAsync(fingerprints,
                    ModpackImportService.ReadCurseForgeApiKeyForSearch(), probe.Token).GetAwaiter().GetResult();
                response = Json.Parse(json);
                if (Json.Pick(response, "data", "exactMatches") == null) throw new IOException();
            }
            catch (Exception)
            {
                plan.Notes.Add("CurseForge 暂时无法核对部分文件，已保留其他匹配结果。");
                return;
            }
            foreach (var mod in missing)
            {
                try
                {
                    candidates[mod] = ResolveRoomCurseFile(plan.Scan.Data, mod, response, ct);
                    // Failed catalog requests, incompatible releases and restricted files are not misses.
                    if (candidates[mod] != null || modrinth == null || modrinth.ContainsKey(mod.hash)
                        || ExactCurseFile(response, mod.Sha1, mod.Size) != null) continue;
                    if (!direct)
                    {
                        plan.Notes.Add("双平台未收录的模组仅支持从已开启直传的房主获取。");
                        continue;
                    }
                    candidates[mod] = new RoomFile {
                        Name = "pel-" + mod.id + "-" + mod.hash.Substring(0, 12) + ".jar",
                        Source = "房主直传", Project = mod.id, Id = mod.id, Size = mod.Size, Strong = mod.hash, Hash = mod.Sha1
                    };
                }
                catch (Exception) { plan.Notes.Add("部分 CurseForge 文件无法唯一确认或获取下载地址，已跳过。"); }
            }
        }

        internal static RoomPlan ResolveRoom(RoomScan scan, List<RoomMod> missing, bool direct)
        {
            var plan = new RoomPlan { Scan = scan };
            string root = Path.Combine(scan.Target.GameDir, "mods");
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var projects = new HashSet<string>();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            for (int offset = 0; offset < missing.Count; offset += 40)
            {
                var group = missing.Skip(offset).Take(40).ToList();
                if (timeout.IsCancellationRequested)
                {
                    plan.Notes.Add("查询超时，未核对的文件已跳过。");
                    plan.Skipped.AddRange(missing.Skip(offset).Select(m => m.id));
                    break;
                }
                Dictionary<string, object> response = null;
                try
                {
                    response = Request("/version_files", new { hashes = group.Select(m => m.hash).ToArray(), algorithm = "sha512" },
                        timeout.Token, true);
                }
                catch (IOException) { }
                catch (OperationCanceledException) { }
                if (response == null) plan.Notes.Add("Modrinth 暂时不可用，已尝试通过 CurseForge 核对。");
                var candidates = group.ToDictionary(m => m, m => ResolveRoomFile(scan.Data, m, Json.Pick(response, m.hash)));
                FillRoomFallback(plan, candidates, response, direct, timeout.Token);
                foreach (var mod in group)
                {
                    var file = candidates[mod];
                    if (file == null) { plan.Skipped.Add(mod.id); continue; }
                    string dest;
                    try { dest = ModpackContentPath.Resolve(root, file.Name); }
                    catch (IOException) { plan.Skipped.Add(mod.id); continue; }
                    if (File.Exists(dest) || File.Exists(dest + ".disabled") || File.Exists(dest + ".pel")
                        || !names.Add(file.Name) || !projects.Add(file.Source + ":" + file.Project)) plan.Skipped.Add(mod.id);
                    else plan.Files.Add(file);
                }
            }
            return plan;
        }

        private static void CheckRoomRoot(RoomScan scan)
        {
            var target = scan.Target;
            var live = Store.ListInstalled(Store.LoadSettings()).FirstOrDefault(v => Json.Str(v["id"]) == target.Id);
            if (!Store.RegisteredGameDirs().Any(dir => Same(dir, target.StorageRoot))
                || live == null || !Same(Json.Str(live["gameRoot"]), target.GameDir)
                || Json.Str(live["mc"], "") != scan.Data.mc || Json.Str(live["loader"], "") != scan.Data.loader
                || Json.Str(live["loaderVersion"], "") != scan.Data.loaderVersion)
                throw new IOException("目标实例或加载器已变化，请重新检测。");
            if (Same(preparing, target.GameDir) || InUse(target.GameDir))
                throw new IOException("目标游戏正在运行或启动，请退出游戏后重试。");
            EnsureDirectory(target.GameDir);
        }

        internal static void InstallRoom(RoomPlan plan, Action<RoomFile, string, Job> receive)
        {
            if (plan.Files.Count == 0) throw new InvalidOperationException("没有精确匹配的文件。");
            var target = plan.Scan.Target;
            using var scope = Store.UseGameDir(target.StorageRoot);
            string root = Path.Combine(target.GameDir, "mods");
            CheckRoomRoot(plan.Scan);
            Tasks.Run("modupdate", "联机补齐 · " + target.Id, tick =>
            {
                var job = new UpdateJob(tick);
                using var cancel = Tasks.Token.Register(job.Cancel);
                string stage = Path.Combine(target.GameDir, ".pel-room-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(stage);
                try
                {
                    job.BeginPhase("补齐联机模组", plan.Files.Count, plan.Files.Sum(f => f.Size), true);
                    foreach (var file in plan.Files)
                    {
                        job.Pump();
                        job.Phase = "下载并校验：" + file.Name;
                        string path = Path.Combine(stage, file.Name);
                        if (file.Direct) receive(file, path, job);
                        else Downloader.DownloadFile(new[] { file.Url }, path, file.Hash, file.Size, job, true, null);
                        CheckStrongHash(path, file.Strong);
                        if (RoomInventory.ModId(GameContent.ModIdentity(path)) != file.Id)
                            throw new IOException("下载的模组 ID 与清单不符：" + file.Name);
                    }
                    job.Pump();
                    lock (Launcher.OptionsGate)
                    {
                        CheckRoomRoot(plan.Scan);
                        EnsureDirectory(root);
                        var live = RoomScan.Read(target, new Dictionary<string, RoomScan.Cached>(), () => Tasks.Token.IsCancellationRequested, false);
                        if (live.Revision != plan.Scan.Revision || !live.Disabled.SetEquals(plan.Scan.Disabled))
                            throw new IOException("本机模组已变化，未执行补齐，请重新检测。");
                        job.Pump();
                        PublishRoomFiles(plan.Files, stage, root);
                    }
                    foreach (var file in plan.Files.Where(f => f.Checkpoint != null)) U.TryDelete(file.Checkpoint);
                }
                finally { try { Directory.Delete(stage, true); } catch { } }
                return Task.FromResult(new Dictionary<string, object> { ["added"] = plan.Files.Count,
                    ["warning"] = "联机模组已补齐 " + plan.Files.Count + " 个，未匹配 " + plan.Skipped.Count + " 个。" });
            }, null, root);
        }

        internal static void PublishRoomFiles(List<RoomFile> files, string stage, string root)
        {
            using var parent = new ModpackContentPath.PinnedDirectory(root, create: true);
            var added = new List<string>();
            try
            {
                foreach (var file in files)
                {
                    string destination = ModpackContentPath.Resolve(root, file.Name);
                    if (File.Exists(destination + ".disabled") || File.Exists(destination + ".pel"))
                        throw new IOException("已有禁用文件：" + file.Name);
                    ModpackContentPath.PublishDownload(Path.Combine(stage, file.Name), destination);
                    added.Add(destination);
                }
            }
            catch
            {
                foreach (string path in added) try { File.Move(path, Path.Combine(stage, Path.GetFileName(path))); } catch { }
                throw;
            }
        }
    }
}
