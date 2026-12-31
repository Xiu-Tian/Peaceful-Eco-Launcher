using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Geode.Core
{
    /// <summary>
    /// 轻量 JSON 解析与序列化。原创实现，不依赖 System.Web.Extensions。
    /// 解析结果为 Dictionary&lt;string, object&gt; / List&lt;object&gt; / string / double / bool / null。
    /// </summary>
    public static class Json
    {
        #region 解析

        public static object Parse(string text)
        {
            if (text == null) throw new ArgumentNullException("text");
            int i = 0;
            object value = ParseValue(text, ref i);
            SkipWhitespace(text, ref i);
            if (i < text.Length) throw new JsonException("JSON 解析失败：位置 " + i + " 之后存在多余字符");
            return value;
        }

        private static object ParseValue(string s, ref int i)
        {
            SkipWhitespace(s, ref i);
            if (i >= s.Length) throw new JsonException("JSON 意外结束");
            char c = s[i];
            switch (c)
            {
                case '{': return ParseObject(s, ref i);
                case '[': return ParseArray(s, ref i);
                case '"': return ParseString(s, ref i);
                case 't': Expect(s, ref i, "true"); return true;
                case 'f': Expect(s, ref i, "false"); return false;
                case 'n': Expect(s, ref i, "null"); return null;
                default:
                    if (c == '-' || (c >= '0' && c <= '9')) return ParseNumber(s, ref i);
                    throw new JsonException("JSON 解析失败：位置 " + i + " 出现非法字符 '" + c + "'");
            }
        }

        private static Dictionary<string, object> ParseObject(string s, ref int i)
        {
            var result = new Dictionary<string, object>(StringComparer.Ordinal);
            i++; // {
            SkipWhitespace(s, ref i);
            if (i < s.Length && s[i] == '}') { i++; return result; }
            while (true)
            {
                SkipWhitespace(s, ref i);
                if (i >= s.Length || s[i] != '"') throw new JsonException("JSON 解析失败：对象键必须是字符串（位置 " + i + "）");
                string key = ParseString(s, ref i);
                SkipWhitespace(s, ref i);
                if (i >= s.Length || s[i] != ':') throw new JsonException("JSON 解析失败：缺少 ':'（位置 " + i + "）");
                i++;
                result[key] = ParseValue(s, ref i);
                SkipWhitespace(s, ref i);
                if (i >= s.Length) throw new JsonException("JSON 意外结束");
                if (s[i] == ',') { i++; continue; }
                if (s[i] == '}') { i++; return result; }
                throw new JsonException("JSON 解析失败：缺少 ',' 或 '}'（位置 " + i + "）");
            }
        }

        private static List<object> ParseArray(string s, ref int i)
        {
            var result = new List<object>();
            i++; // [
            SkipWhitespace(s, ref i);
            if (i < s.Length && s[i] == ']') { i++; return result; }
            while (true)
            {
                result.Add(ParseValue(s, ref i));
                SkipWhitespace(s, ref i);
                if (i >= s.Length) throw new JsonException("JSON 意外结束");
                if (s[i] == ',') { i++; continue; }
                if (s[i] == ']') { i++; return result; }
                throw new JsonException("JSON 解析失败：缺少 ',' 或 ']'（位置 " + i + "）");
            }
        }

        private static string ParseString(string s, ref int i)
        {
            i++; // 开头引号
            // Most manifest keys and values contain no escapes. Copy each
            // literal run once and allocate a builder only for escaped strings.
            int start = i;
            StringBuilder sb = null;
            while (true)
            {
                if (i >= s.Length) throw new JsonException("JSON 字符串未闭合");
                char c = s[i++];
                if (c != '"' && c != '\\') continue;
                int length = i - 1 - start;
                if (c == '"' && sb == null) return s.Substring(start, length);
                if (sb == null) sb = new StringBuilder();
                sb.Append(s, start, length);
                if (c == '"') return sb.ToString();
                if (i >= s.Length) throw new JsonException("JSON 转义未闭合");
                char e = s[i++];
                switch (e)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        if (i + 4 > s.Length) throw new JsonException("JSON \\u 转义不完整");
                        sb.Append((char)int.Parse(s.Substring(i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                        i += 4;
                        break;
                    default: throw new JsonException("JSON 非法转义 '\\" + e + "'");
                }
                start = i;
            }
        }

        private static double ParseNumber(string s, ref int i)
        {
            int start = i;
            if (s[i] == '-') i++;
            while (i < s.Length && ((s[i] >= '0' && s[i] <= '9') || s[i] == '.' || s[i] == 'e' || s[i] == 'E' || s[i] == '+' || s[i] == '-')) i++;
            string token = s.Substring(start, i - start);
            double d;
            if (!double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out d))
                throw new JsonException("JSON 数字格式错误：" + token);
            return d;
        }

        private static void Expect(string s, ref int i, string literal)
        {
            if (i + literal.Length > s.Length || string.CompareOrdinal(s, i, literal, 0, literal.Length) != 0)
                throw new JsonException("JSON 非法字面量（位置 " + i + "）");
            i += literal.Length;
        }

        private static void SkipWhitespace(string s, ref int i)
        {
            while (i < s.Length)
            {
                char c = s[i];
                if (c == ' ' || c == '\t' || c == '\r' || c == '\n') i++;
                else break;
            }
        }

        #endregion

        #region 序列化

        public static string Stringify(object value)
        {
            return Stringify(value, false);
        }

        public static string Stringify(object value, bool pretty)
        {
            var sb = new StringBuilder();
            WriteValue(sb, value, pretty, 0);
            return sb.ToString();
        }

        private static void WriteValue(StringBuilder sb, object v, bool pretty, int depth)
        {
            if (v == null) { sb.Append("null"); return; }
            var dict = v as IDictionary;
            if (dict != null) { WriteDictionary(sb, dict, pretty, depth); return; }
            // All CLR arrays and enumerable collection types are JSON arrays.
            // In particular object[] must not fall through to Object.ToString().
            if (!(v is string))
            {
                var enumerable = v as IEnumerable;
                if (enumerable != null) { WriteEnumerable(sb, enumerable, pretty, depth); return; }
            }
            var str = v as string;
            if (str != null) { WriteString(sb, str); return; }
            if (v is bool) { sb.Append(((bool)v) ? "true" : "false"); return; }
            if (v is int || v is long || v is double || v is float || v is decimal)
            {
                double d = Convert.ToDouble(v, CultureInfo.InvariantCulture);
                if (d == Math.Floor(d) && Math.Abs(d) < 1e15) sb.Append(((long)d).ToString(CultureInfo.InvariantCulture));
                else sb.Append(d.ToString("R", CultureInfo.InvariantCulture));
                return;
            }
            if (v is DateTime) { WriteString(sb, ((DateTime)v).ToString("o", CultureInfo.InvariantCulture)); return; }
            WriteString(sb, v.ToString());
        }

        private static void WriteDictionary(StringBuilder sb, IDictionary dict, bool pretty, int depth)
        {
            if (dict.Count == 0) { sb.Append("{}"); return; }
            sb.Append('{');
            bool first = true;
            foreach (DictionaryEntry entry in dict)
            {
                if (!(entry.Key is string)) throw new JsonException("JSON 对象键必须是字符串");
                if (!first) sb.Append(',');
                first = false;
                if (pretty) sb.Append('\n').Append(' ', (depth + 1) * 2);
                WriteString(sb, (string)entry.Key);
                sb.Append(pretty ? ": " : ":");
                WriteValue(sb, entry.Value, pretty, depth + 1);
            }
            if (pretty) sb.Append('\n').Append(' ', depth * 2);
            sb.Append('}');
        }

        private static void WriteEnumerable(StringBuilder sb, IEnumerable values, bool pretty, int depth)
        {
            var items = values as ICollection;
            if (items != null && items.Count == 0) { sb.Append("[]"); return; }
            sb.Append('[');
            bool first = true;
            foreach (object item in values)
            {
                if (!first) sb.Append(',');
                first = false;
                if (pretty) sb.Append('\n').Append(' ', (depth + 1) * 2);
                WriteValue(sb, item, pretty, depth + 1);
            }
            if (!first && pretty) sb.Append('\n').Append(' ', depth * 2);
            sb.Append(']');
        }

        private static void WriteObject(StringBuilder sb, Dictionary<string, object> dict, bool pretty, int depth)
        {
            if (dict.Count == 0) { sb.Append("{}"); return; }
            sb.Append('{');
            bool first = true;
            foreach (KeyValuePair<string, object> kv in dict)
            {
                if (!first) sb.Append(',');
                first = false;
                if (pretty) { sb.Append('\n').Append(' ', (depth + 1) * 2); }
                WriteString(sb, kv.Key);
                sb.Append(pretty ? ": " : ":");
                WriteValue(sb, kv.Value, pretty, depth + 1);
            }
            if (pretty) sb.Append('\n').Append(' ', depth * 2);
            sb.Append('}');
        }

        private static void WriteArray(StringBuilder sb, List<object> list, bool pretty, int depth)
        {
            if (list.Count == 0) { sb.Append("[]"); return; }
            sb.Append('[');
            for (int i = 0; i < list.Count; i++)
            {
                if (i > 0) sb.Append(',');
                if (pretty) { sb.Append('\n').Append(' ', (depth + 1) * 2); }
                WriteValue(sb, list[i], pretty, depth + 1);
            }
            if (pretty) sb.Append('\n').Append(' ', depth * 2);
            sb.Append(']');
        }

        private static void WriteString(StringBuilder sb, string s)
        {
            sb.Append('"');
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 32 || c > 126 && c < 160)
                            sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }

        #endregion

        #region 访问辅助

        public static Dictionary<string, object> AsObject(object v)
        {
            return v as Dictionary<string, object>;
        }

        public static List<object> AsArray(object v)
        {
            return v as List<object>;
        }

        public static object Get(Dictionary<string, object> obj, string key)
        {
            if (obj == null || key == null) return null;
            object v;
            return obj.TryGetValue(key, out v) ? v : null;
        }

        public static string Str(Dictionary<string, object> obj, string key, string fallback)
        {
            object v = Get(obj, key);
            if (v == null) return fallback;
            string s = v as string;
            if (s != null) return s;
            return Convert.ToString(v, CultureInfo.InvariantCulture);
        }

        public static string Str(Dictionary<string, object> obj, string key)
        {
            return Str(obj, key, null);
        }

        public static int Int(Dictionary<string, object> obj, string key, int fallback)
        {
            object v = Get(obj, key);
            if (v == null) return fallback;
            try { return (int)Convert.ToDouble(v, CultureInfo.InvariantCulture); }
            catch { return fallback; }
        }

        public static long Long(Dictionary<string, object> obj, string key, long fallback)
        {
            object v = Get(obj, key);
            if (v == null) return fallback;
            try { return (long)Convert.ToDouble(v, CultureInfo.InvariantCulture); }
            catch { return fallback; }
        }

        public static bool Bool(Dictionary<string, object> obj, string key, bool fallback)
        {
            object v = Get(obj, key);
            if (v is bool) return (bool)v;
            if (v == null) return fallback;
            bool b;
            if (bool.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), out b)) return b;
            return fallback;
        }

        public static Dictionary<string, object> Obj(Dictionary<string, object> obj, string key)
        {
            var d = Get(obj, key) as Dictionary<string, object>;
            return d ?? new Dictionary<string, object>();
        }

        public static List<object> Arr(Dictionary<string, object> obj, string key)
        {
            var a = Get(obj, key) as List<object>;
            return a ?? new List<object>();
        }

        public static bool Has(Dictionary<string, object> obj, string key)
        {
            return obj != null && obj.ContainsKey(key);
        }

        #endregion
    }

    public class JsonException : Exception
    {
        public JsonException(string message) : base(message) { }
    }
}
