using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Pel
{
    // Published by Dot, not translated separately on each player's computer.
    internal static class BedrockNotes
    {
        private const string Root = "https://raw.githubusercontent.com/Xiu-Tian/Peaceful-Eco-Launcher/main/assets/bedrock-notes/zh-CN/";
        private static readonly HttpClient Client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(8),
            MaxResponseContentBufferSize = 1024 * 1024
        };

        private static string Chinese(Dictionary<string, object> doc, string key, int limit)
        {
            string value = (Json.Pick(doc, key) as string)?.Trim();
            return value != null && value.Length <= limit && Geode.Core.Translate.HasChinese(value) ? value : null;
        }

        private static object Validate(object data, string version, string contentPath)
        {
            var doc = Json.Obj(data);
            if (doc == null || (Json.Pick(doc, "version") as string) != version
                || (Json.Pick(doc, "contentPath") as string) != contentPath) return null;
            var title = Chinese(doc, "title", 160);
            var summary = Chinese(doc, "summary", 600);
            var body = Chinese(doc, "body", 300000);
            if (title == null || summary == null || body == null || body == summary) return null;
            return new { version, contentPath, title, summary, body };
        }

        internal static async Task<object> FetchAsync(Dictionary<string, object> request)
        {
            var version = Json.Str(Json.Pick(request, "version"), "");
            var contentPath = Json.Str(Json.Pick(request, "contentPath"), "");
            if (!Regex.IsMatch(version, @"\A[0-9]{1,5}(?:\.[0-9]{1,5}){1,3}\z")
                || string.IsNullOrWhiteSpace(contentPath) || contentPath.Length > 256) return null;

            string key = "patchnotes/bedrock-zh-CN/" + version + ".json";
            if (!Json.Bool(Json.Pick(request, "force")))
            {
                var recent = Validate(Cache.Read(key, 1), version, contentPath);
                if (recent != null) return recent;
            }
            try
            {
                byte[] bytes = await Client.GetByteArrayAsync(Root + version + ".json").ConfigureAwait(false);
                string text = new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF');
                var result = Validate(Json.Parse(text), version, contentPath);
                if (result != null)
                {
                    Cache.Write(key, text);
                    return result;
                }
            }
            catch (Exception ex)
            {
                Geode.Core.Log.Warn("[bedrock-notes] " + version + ": " + ex.GetType().Name);
            }
            // Never replace a good translation with a 404, incomplete upload or another revision.
            return Validate(Cache.Read(key, 0), version, contentPath);
        }
    }
}
