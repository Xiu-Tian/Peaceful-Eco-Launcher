using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading.Tasks;

namespace Pel
{
    internal static class HomeAnnouncement
    {
        private const string Url = "https://raw.githubusercontent.com/Xiu-Tian/Peaceful-Eco-Launcher/main/assets/announcement.json";
        private const int MaxBytes = 64 * 1024;

        internal static Task<object> FetchAsync() => Task.Run<object>(() =>
        {
            try
            {
                var request = (HttpWebRequest)WebRequest.Create(Url);
                request.UserAgent = "PeacefulEcoLauncher/" + LauncherUpdater.CurrentVersion();
                request.Timeout = 8000;
                request.ReadWriteTimeout = 8000;
                request.CachePolicy = new System.Net.Cache.RequestCachePolicy(System.Net.Cache.RequestCacheLevel.NoCacheNoStore);
                using (var response = (HttpWebResponse)request.GetResponse())
                using (var stream = response.GetResponseStream())
                using (var data = new MemoryStream())
                {
                    if (response.ContentLength > MaxBytes) throw new IOException("公告过大");
                    var buffer = new byte[4096];
                    int count;
                    while ((count = stream.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        if (data.Length + count > MaxBytes) throw new IOException("公告过大");
                        data.Write(buffer, 0, count);
                    }
                    var json = Json.Obj(Json.Parse(Encoding.UTF8.GetString(data.ToArray())));
                    if (json == null) throw new IOException("公告格式错误");
                    return new Dictionary<string, object> {
                        ["enabled"] = Json.Bool(Json.Pick(json, "enabled")),
                        ["id"] = Json.Str(Json.Pick(json, "id"), ""),
                        ["title"] = Json.Str(Json.Pick(json, "title"), ""),
                        ["body"] = Json.Str(Json.Pick(json, "body"), ""),
                        ["available"] = true
                    };
                }
            }
            catch (Exception ex)
            {
                Geode.Core.Log.Warn("[announcement] " + ex.GetType().Name);
                return new Dictionary<string, object> { ["available"] = false, ["enabled"] = false };
            }
        });
    }
}
