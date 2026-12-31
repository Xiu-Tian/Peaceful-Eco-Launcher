using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using Geode.Core;

namespace Pel
{
    internal static partial class ModUpdates
    {
        private static string CurseId(object value)
        {
            long id = Json.Long(value);
            return id > 0 && id <= int.MaxValue ? id.ToString(CultureInfo.InvariantCulture) : "";
        }

        private static string CurseSha1(object file) => Json.Arr(Json.Pick(file, "hashes"))
            .Where(h => Json.Long(Json.Pick(h, "algo")) == 1)
            .Select(h => Json.Str(Json.Pick(h, "value"), "")).FirstOrDefault() ?? "";

        private static Dictionary<string, object> ExactCurseFile(object response, string sha1, long size)
        {
            var data = Json.Obj(Json.Pick(response, "data"));
            if (data == null || !data.ContainsKey("exactMatches")) throw new IOException("CurseForge 响应缺少精确匹配结果");
            var matches = Json.Arr(data["exactMatches"]).Select(row => Json.Obj(Json.Pick(row, "file")))
                .Where(file => CurseId(Json.Pick(file, "modId")) != "" && CurseId(Json.Pick(file, "id")) != ""
                    && Json.Long(Json.Pick(file, "fileLength"), -1) == size
                    && string.Equals(CurseSha1(file), sha1, StringComparison.OrdinalIgnoreCase))
                .GroupBy(file => CurseId(Json.Pick(file, "modId")) + ":" + CurseId(Json.Pick(file, "id"))).ToArray();
            if (matches.Length > 1) throw new IOException("CurseForge 文件对应多个项目或版本，未自动更新");
            return matches.Length == 1 ? matches[0].First() : null;
        }

        internal static int CurseLoaderType(string loader)
        {
            switch (loader)
            {
                case "forge": return 1;
                case "fabric": return 4;
                case "quilt": return 5;
                case "neoforge": return 6;
                default: throw new InvalidOperationException("CurseForge 不支持该加载器");
            }
        }

        private static bool CompatibleCurseRelease(object file, string project, string mc, string loader)
        {
            var tags = Json.Arr(Json.Pick(file, "gameVersions")).Select(v => Json.Str(v)).ToArray();
            return CurseId(Json.Pick(file, "modId")) == project && CurseId(Json.Pick(file, "id")) != ""
                && Json.Long(Json.Pick(file, "releaseType")) == 1 && !Json.Bool(Json.Pick(file, "isServerPack"))
                && !Json.Bool(Json.Pick(file, "isEarlyAccessContent"))
                && tags.Contains(mc, StringComparer.Ordinal) && tags.Contains(loader, StringComparer.OrdinalIgnoreCase);
        }

        private static bool TryCheckCurseForge(Plan plan, Entry entry, string path, CancellationToken ct)
        {
            string apiKey = ModpackImportService.ReadCurseForgeApiKeyForSearch();
            Dictionary<string, object> current;
            using (var probe = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                probe.CancelAfter(TimeSpan.FromSeconds(10));
                try
                {
                    using (var input = File.OpenRead(path))
                    {
                        long size = input.Length;
                        uint fingerprint = GameContent.CurseFingerprint(input, probe.Token);
                        string response = Downloader.CurseForgeFingerprintAsync(fingerprint, apiKey, probe.Token).GetAwaiter().GetResult();
                        current = ExactCurseFile(Json.Parse(response), entry.OldHash, size);
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                { throw new TimeoutException("CurseForge 文件识别超时，不能确认是否最新"); }
            }
            if (current == null) return false;
            string project = CurseId(Json.Pick(current, "modId"));
            entry.CurseForge = true;
            entry.Project = "cf:" + project;
            entry.CurrentId = "cf:" + CurseId(Json.Pick(current, "id"));
            entry.CurrentDate = Json.Str(Json.Pick(current, "fileDate"), "");
            entry.CurrentVersion = Json.Str(Json.Pick(current, "displayName"), entry.OldName);

            var files = new List<Dictionary<string, object>>();
            const int pageSize = 50;
            for (int index = 0; ; index += pageSize)
            {
                string endpoint = "https://api.curseforge.com/v1/mods/" + project + "/files?gameVersion="
                    + Uri.EscapeDataString(plan.Mc) + "&modLoaderType=" + CurseLoaderType(plan.Loader) + "&pageSize=50&index=" + index;
                var response = Json.Obj(Json.Parse(Downloader.CurseForgeSearchGetString(endpoint, apiKey, ct).GetAwaiter().GetResult()));
                if (response == null || !response.ContainsKey("data")) throw new IOException("CurseForge 文件列表不完整");
                var rows = Json.Arr(response["data"]);
                files.AddRange(rows.Select(Json.Obj).Where(f => CompatibleCurseRelease(f, project, plan.Mc, plan.Loader)));
                long total = Json.Long(Json.Pick(response, "pagination", "totalCount"), -1);
                if (total >= 0 ? index + rows.Length >= total : rows.Length < pageSize) break;
                if (index >= 200 || rows.Length != pageSize)
                    throw new IOException("CurseForge 兼容文件列表未查全，不能确认是否最新");
            }

            FillCurseCandidate(entry, files, plan.Mc, plan.Loader);
            return true;
        }

        private static void FillCurseCandidate(Entry entry, List<Dictionary<string, object>> files, string mc, string loader)
        {
            if (files.Count == 0) { entry.Reason = "CurseForge 未查到匹配的稳定版，不能确认是否最新"; return; }
            DateTimeOffset Date(object file)
            {
                if (DateTimeOffset.TryParse(Json.Str(Json.Pick(file, "fileDate")), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var date)) return date;
                throw new IOException("CurseForge 文件发布时间无效");
            }
            var newest = files.OrderByDescending(Date).First();
            string id = "cf:" + CurseId(Json.Pick(newest, "id"));
            if (!DateTimeOffset.TryParse(entry.CurrentDate, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var installed))
                throw new IOException("无法核对已安装 CurseForge 文件的发布时间");
            if (id == entry.CurrentId || Date(newest) <= installed)
            {
                entry.Status = "latest";
                return;
            }
            string url = Json.Str(Json.Pick(newest, "downloadUrl"), "");
            if (url == "" || (Json.Pick(newest, "isAvailable") is bool available && !available))
            {
                entry.Status = "manual";
                entry.Reason = "CurseForge 有较新的兼容稳定版，但未提供可用下载地址，请到项目页面手动下载";
                return;
            }
            var dependencies = Json.Arr(Json.Pick(newest, "dependencies")).Select(d =>
            {
                long relation = Json.Long(Json.Pick(d, "relationType"));
                string mod = CurseId(Json.Pick(d, "modId"));
                if (relation != 3 && relation != 5) return null;
                if (mod == "") throw new IOException("CurseForge 依赖项目 ID 无效");
                return new { dependency_type = relation == 3 ? "required" : "incompatible", project_id = "cf:" + mod };
            }).Where(d => d != null).ToArray();
            FillCandidate(entry, new Dictionary<string, object>
            {
                ["id"] = id, ["project_id"] = entry.Project, ["version_type"] = "release",
                ["game_versions"] = new[] { mc }, ["loaders"] = new[] { loader },
                ["version_number"] = Json.Str(Json.Pick(newest, "displayName"), ""),
                ["date_published"] = Json.Str(Json.Pick(newest, "fileDate"), ""), ["dependencies"] = dependencies.Select(d =>
                    new Dictionary<string, object> { ["dependency_type"] = d.dependency_type, ["project_id"] = d.project_id }).ToArray(),
                ["files"] = new[] { new Dictionary<string, object> {
                    ["filename"] = Json.Str(Json.Pick(newest, "fileName"), ""), ["url"] = url,
                    ["size"] = Json.Long(Json.Pick(newest, "fileLength"), -1),
                    ["hashes"] = new Dictionary<string, object> { ["sha1"] = CurseSha1(newest) }
                } }
            }, mc, loader);
        }
    }
}
