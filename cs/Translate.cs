using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Geode.Core
{
    /// <summary>
    /// 名称、简介和搜索词优先使用本地缓存，仅在配置密钥后调用 DeepSeek。
    /// 翻译失败保留原文，不缓存失败结果。
    /// </summary>
    public static class Translate
    {
        private static readonly Dictionary<string, string> _memory =
            new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly object _lock = new object();

        private const int DeepSeekTimeoutMs = 20000;
        private const int DeepSeekCooldownMs = 5 * 60 * 1000;
        private const int MemoryLimit = 4096;
        private static long _deepSeekDownUntil;
        private static int _aiGeneration;

        internal static void ResetAiCooldown()
        {
            lock (_lock)
            {
                _aiGeneration++;
                _deepSeekDownUntil = 0;
            }
        }

        private static string AiKey()
        {
            string key = Environment.GetEnvironmentVariable("PEL_AI_TRANSLATE_KEY");
            if (string.IsNullOrWhiteSpace(key)) key = Environment.GetEnvironmentVariable("DEEPSEEK_API_KEY");
            return string.IsNullOrWhiteSpace(key) ? Pel.LocalApiKeys.Translation.Read() : key;
        }

        private static string AiContent(string response)
        {
            var root = Json.AsObject(Json.Parse(response));
            var choices = root == null ? null : Json.Arr(root, "choices");
            var choice = choices == null || choices.Count == 0 ? null : Json.AsObject(choices[0]);
            var message = choice == null ? null : Json.Obj(choice, "message");
            string content = message == null ? null : Json.Str(message, "content");
            if (string.IsNullOrWhiteSpace(content)) throw new InvalidDataException("翻译服务未返回内容");
            return content.Trim();
        }

        private static void MarkAiUnavailable(Exception error, int generation)
        {
            lock (_lock)
            {
                // 更新密钥后，不让旧请求的迟到错误重新阻断新密钥。
                if (_aiGeneration != generation || DateTime.UtcNow.Ticks < _deepSeekDownUntil) return;
                _deepSeekDownUntil = DateTime.UtcNow.AddMilliseconds(DeepSeekCooldownMs).Ticks;
            }
            Log.Warn("AI 翻译不可用：" + error.GetType().Name + "，5 分钟内跳过该通道");
        }

        private const int MaxLength = 480;   // 按 UTF-8 字节数分段，避免超出服务限制

        /// <summary>只读已成功的中文缓存，页面首屏不等待网络。</summary>
        public static string CachedChinese(string text)
        {
            if (string.IsNullOrEmpty(text) || HasChinese(text)) return text;
            return ReadTranslation(ChineseCacheKey(text));
        }

        // 名称和简介的提示词及长度限制不同，不能共用同一条机器译文。
        internal static string CachedName(string text, string scope = "")
        {
            if (string.IsNullOrWhiteSpace(text) || HasChinese(text)) return null;
            return ReadTranslation(NameCacheKey(text, scope));
        }

        private static string ReadTranslation(string key)
        {
            string hit;
            lock (_lock)
                if (_memory.TryGetValue(key, out hit) && HasChinese(hit)) return hit;
            hit = FromDisk(key);
            if (!HasChinese(hit)) return null;
            Remember(key, hit);
            return hit;
        }

        private static void Remember(string key, string translated)
        {
            lock (_lock)
            {
                if (_memory.Count >= MemoryLimit) _memory.Clear();
                _memory[key] = translated;
            }
        }

        // 与前端采用同一规则：允许英文句子中夹有中文专名，不重译中文为主的说明。
        internal static bool NeedsDescription(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            int han = 0, latin = 0;
            foreach (char c in text)
                if (c >= 0x4E00 && c <= 0x9FFF) han++;
                else if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')) latin++;
            return han == 0 || (latin >= 20 && latin > han * 5);
        }

        internal static IEnumerable<string> DescriptionChunks(string text)
        {
            int start = 0;
            while (start < text.Length)
            {
                int end = start, split = start, bytes = 0;
                while (end < text.Length)
                {
                    int width = char.IsSurrogatePair(text, end) ? 2 : 1;
                    bytes += width == 2 ? 4 : text[end] <= 0x7f ? 1 : text[end] <= 0x7ff ? 2 : 3;
                    if (bytes > MaxLength) break;
                    end += width;
                    if (char.IsWhiteSpace(text[end - 1])) split = end;
                }
                if (end < text.Length && split > start + (end - start) / 2) end = split;
                yield return text.Substring(start, end - start);
                start = end;
            }
        }

        internal static string TranslateDescription(string text)
        {
            if (!NeedsDescription(text) || text.Length > 16000) return text;
            string key = ChineseCacheKey(text);
            string cached = ReadTranslation(key);
            if (cached != null) return cached;
            var output = new StringBuilder();
            bool changed = false;
            var deadline = Stopwatch.StartNew();
            foreach (var chunk in DescriptionChunks(text))
            {
                if (!NeedsDescription(chunk) || !System.Text.RegularExpressions.Regex.IsMatch(chunk, @"\p{L}"))
                {
                    output.Append(chunk);
                    continue;
                }
                string part = chunk.Trim();
                string partKey = ChineseCacheKey(part);
                string result = ReadTranslation(partKey);
                if (result == null)
                {
                    int remaining = DeepSeekTimeoutMs - (int)deadline.ElapsedMilliseconds;
                    if (remaining <= 0) return text;
                    result = TryDeepSeekAsync(part,
                        "你是 Minecraft 模组和资源介绍的专业翻译。把用户给出的英文介绍翻译成简洁、自然、准确的简体中文。保留模组名、版本号、链接、专有名词和原有格式，不要添加解释，只返回译文。",
                        1600, Math.Min(12000, remaining), CancellationToken.None).GetAwaiter().GetResult();
                    // 缺一段就保留整篇原文；已成功的分段可供下次重试。
                    if (!HasChinese(result) || result == part) return text;
                    Remember(partKey, result);
                    ToDisk(partKey, result);
                }
                output.Append(chunk.Replace(part, result));
                changed = true;
            }
            if (!changed) return text;
            string complete = output.ToString();
            if (text != text.Trim() || Encoding.UTF8.GetByteCount(text) > MaxLength)
            {
                Remember(key, complete);
                ToDisk(key, complete);
            }
            return complete;
        }

        public static string ToChinese(string text) => HasChinese(text) ? text : TranslateDescription(text);

        internal static string CachedDescription(string text)
            => NeedsDescription(text) ? ReadTranslation(ChineseCacheKey(text)) : null;

        // 同一段原文可能指向不同项目，只在来源、项目 ID 和原文都匹配时复用 MCIM 结果。
        private static string ProjectCacheKey(string source, string id, string original)
            => "mcim_v1_" + Hash(source + "\n" + id + "\n" + original.Trim());

        internal static string CachedProjectDescription(string source, string id, string original)
        {
            if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(original)) return null;
            return ReadTranslation(ProjectCacheKey(source, id, original));
        }

        internal static void SaveProjectDescription(string source, string id, string original, string translated)
        {
            if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(original)
                || !HasChinese(translated) || original.Trim() == translated.Trim()) return;
            string key = ProjectCacheKey(source, id, original);
            Remember(key, translated);
            ToDisk(key, translated);
        }

        /// <summary>
        /// 仅为模组英文名生成机器翻译候选。每个 HTTP 请求有独立超时且可取消；
        /// 调用方必须把结果标成候选，不能直接当作官方译名或自动改文件名。
        /// </summary>
        internal static async Task<string> TryNameCandidateAsync(string text, CancellationToken cancellationToken, string scope = "")
        {
            if (string.IsNullOrWhiteSpace(text) || HasChinese(text)) return null;
            string input = text.Trim();
            if (input.Length > 180) input = input.Substring(0, 180);
            cancellationToken.ThrowIfCancellationRequested();
            string cached = CachedName(text, scope);
            if (cached != null) return cached;
            string translated = await TryDeepSeekAsync(input,
                "将给定的 Minecraft 模组英文项目名翻译为简体中文名称。只输出译名，不要解释；不要音译明显的产品名，保留 Mod、API 等专有名词。此结果是机器翻译候选，不代表官方译名。",
                80, 6000, cancellationToken).ConfigureAwait(false);
            if (!HasChinese(translated)) return null;
            translated = RegexSafeCandidate(translated);
            if (!HasChinese(translated)) return null;
            cancellationToken.ThrowIfCancellationRequested();
            string key = NameCacheKey(text, scope);
            Remember(key, translated);
            ToDisk(key, translated);
            return translated;
        }

        private static string RegexSafeCandidate(string value)
        {
            var sb = new StringBuilder();
            foreach (char c in (value ?? "").Trim())
                if (!char.IsControl(c) && c != '\r' && c != '\n') sb.Append(c);
            string result = sb.ToString().Trim().Trim('"', '\'', '：', ':', '。', '.');
            return result.Length <= 48 ? result : result.Substring(0, 48).Trim();
        }

        private static async Task<string> TryDeepSeekAsync(string text, string prompt, int maxTokens, int timeoutMs, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int generation;
            lock (_lock)
            {
                if (DateTime.UtcNow.Ticks < _deepSeekDownUntil) return null;
                generation = _aiGeneration;
            }
            try
            {
                string key = AiKey();
                if (string.IsNullOrWhiteSpace(key)) return null;
                string endpoint = Environment.GetEnvironmentVariable("PEL_AI_TRANSLATE_URL");
                if (string.IsNullOrWhiteSpace(endpoint)) endpoint = "https://api.deepseek.com/chat/completions";
                string model = Environment.GetEnvironmentVariable("PEL_AI_TRANSLATE_MODEL");
                if (string.IsNullOrWhiteSpace(model)) model = "deepseek-chat";
                var payload = new Dictionary<string, object>
                {
                    { "model", model },
                    { "messages", new object[] {
                        new Dictionary<string, object> { { "role", "system" }, { "content", prompt } },
                        new Dictionary<string, object> { { "role", "user" }, { "content", text } },
                    } },
                    { "temperature", 0.1 }, { "stream", false }, { "max_tokens", maxTokens },
                };
                string response = await RequestTextAsync(endpoint, Json.Stringify(payload), key, cancellationToken, timeoutMs).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                return AiContent(response);
            }
            catch (Exception ex)
            {
                cancellationToken.ThrowIfCancellationRequested();
                MarkAiUnavailable(ex, generation);
                return null;
            }
        }

        private static async Task<string> RequestTextAsync(string url, string body, string bearer, CancellationToken cancellationToken, int timeoutMs)
        {
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.Method = "POST";
            request.AllowAutoRedirect = false;
            // HttpWebRequest.Timeout is not consistently honored by its async methods on
            // .NET Framework. Use a linked token to enforce a real wall-clock timeout and
            // to distinguish a user cancellation from a service timeout.
            request.Timeout = timeoutMs;
            request.ReadWriteTimeout = timeoutMs;
            request.UserAgent = Downloader.UserAgent;
            request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            if (!string.IsNullOrEmpty(bearer)) request.Headers[HttpRequestHeader.Authorization] = "Bearer " + bearer;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeout.CancelAfter(timeoutMs);
                CancellationToken token = timeout.Token;
                using (token.Register(() => { try { request.Abort(); } catch { } }))
                {
                    try
                    {
                        byte[] bytes = Encoding.UTF8.GetBytes(body);
                        request.ContentType = "application/json; charset=utf-8";
                        request.ContentLength = bytes.Length;
                        using (var stream = await request.GetRequestStreamAsync().ConfigureAwait(false))
                            await stream.WriteAsync(bytes, 0, bytes.Length, token).ConfigureAwait(false);
                        using (var response = (HttpWebResponse)await request.GetResponseAsync().ConfigureAwait(false))
                        using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                        {
                            if ((int)response.StatusCode < 200 || (int)response.StatusCode >= 300)
                                throw new InvalidDataException("翻译服务响应异常");
                            token.ThrowIfCancellationRequested();
                            string result = await reader.ReadToEndAsync().ConfigureAwait(false);
                            token.ThrowIfCancellationRequested();
                            return result;
                        }
                    }
                    catch (Exception ex)
                    {
                        // .NET Framework 在不同阶段可能以 WebException、IOException 或取消异常报告 Abort。
                        (ex as WebException)?.Response?.Dispose();
                        if (cancellationToken.IsCancellationRequested) throw new OperationCanceledException(cancellationToken);
                        if (token.IsCancellationRequested) throw new TimeoutException("翻译服务请求超时：" + timeoutMs + "ms", ex);
                        throw;
                    }
                }
            }
        }

        /// <summary>把中文搜索词/名称翻成英文；已是英文或翻译失败时原样返回。</summary>
        public static string ToEnglish(string text)
        {
            if (!HasChinese(text)) return text;
            string key = "en_v3_" + Hash(text);
            string result;
            lock (_lock)
                if (_memory.TryGetValue(key, out result)) return result;
            result = FromDisk(key);
            if (string.IsNullOrWhiteSpace(result) || HasChinese(result))
            {
                if (text.Length > MaxLength) return text;
                result = TryDeepSeekAsync(text,
                    "将 Minecraft 资源搜索词译成简短的英文检索关键词。使用项目原名或常见英文名，不加引号，不做解释，只输出关键词。",
                    80, 6000, CancellationToken.None).GetAwaiter().GetResult();
                if (string.IsNullOrWhiteSpace(result) || HasChinese(result)) return text;
                ToDisk(key, result);
            }
            Remember(key, result);
            return result;
        }

        /// <summary>是否包含中文（含就认为不需要翻译）。</summary>
        public static bool HasChinese(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            foreach (char c in text)
                if (c >= 0x4E00 && c <= 0x9FFF) return true;
            return false;
        }

        // ---------- 磁盘缓存 ----------

        private static string CacheDir
        {
            get { return Path.Combine(Paths.CacheDir, "translate"); }
        }

        private static string FromDisk(string key)
        {
            try
            {
                string file = Path.Combine(CacheDir, key + ".txt");
                if (!File.Exists(file)) return null;
                string text = File.ReadAllText(file, Encoding.UTF8);
                return string.IsNullOrEmpty(text) ? null : text;
            }
            catch { return null; }
        }

        private static void ToDisk(string key, string text)
        {
            try
            {
                U.EnsureDir(CacheDir);
                File.WriteAllText(Path.Combine(CacheDir, key + ".txt"), text, Encoding.UTF8);
            }
            catch { }
        }

        private static string Hash(string text)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text ?? ""))).Replace("-", "").Substring(0, 24).ToLowerInvariant();
        }

        // Use a fresh cache namespace when translation quality/order changes, so old weak
        // machine translations do not mask the improved provider on the next launch.
        private static string ChineseCacheKey(string text) =>
            (Encoding.UTF8.GetByteCount(text) > MaxLength ? "zh_full_v4_" : "zh_v3_") + Hash(text);
        private static string NameCacheKey(string text, string scope) =>
            string.IsNullOrEmpty(scope) ? "name_zh_v1_" + Hash(text.Trim())
                : "name_zh_v2_" + Hash(scope + "\n" + text.Trim());
    }
}
