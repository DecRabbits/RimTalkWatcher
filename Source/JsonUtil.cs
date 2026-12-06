namespace RimTalkWatcher
{
    using System;
    using System.Collections.Generic;
    using System.Text;

    /// <summary>
    /// JSON 字符串转义（最小实现：引号/反斜杠/控制字符）。
    /// 唯一实现——AICaller（AI 请求 payload）与 CloudTtsClient（TTS 请求 payload）共用。
    /// 之前两处各维护一份，存在漂移风险（2026-11-16 对抗性审查合并）。
    /// </summary>
    internal static class JsonUtil
    {
        internal static string Escape(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            StringBuilder sb = new StringBuilder(s.Length + 32);
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < ' ') sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }

        // ═══ 极简 JSON 对象数组解析（侧车文件用；无外部依赖）═══

        /// <summary>把 "[ {...}, {...} ]" 拆成对象原文列表（平衡花括号扫描，跳过字符串字面量）。</summary>
        internal static List<string> SplitObjects(string arrayJson)
        {
            var result = new List<string>();
            if (string.IsNullOrEmpty(arrayJson)) return result;
            int lb = arrayJson.IndexOf('[');
            int rb = arrayJson.LastIndexOf(']');
            if (lb < 0 || rb <= lb) return result;
            string inner = arrayJson.Substring(lb + 1, rb - lb - 1);
            int i = 0;
            while (i < inner.Length)
            {
                if (inner[i] != '{') { i++; continue; }
                int start = i, depth = 0;
                while (i < inner.Length)
                {
                    char c = inner[i];
                    if (c == '"')
                    {
                        i++;
                        while (i < inner.Length && inner[i] != '"')
                        {
                            if (inner[i] == '\\') i++;
                            i++;
                        }
                    }
                    else if (c == '{') depth++;
                    else if (c == '}')
                    {
                        depth--;
                        if (depth == 0) { result.Add(inner.Substring(start, i - start + 1)); i++; break; }
                    }
                    i++;
                }
            }
            return result;
        }

        /// <summary>对象里取字符串字段（解转义；无则 null）。</summary>
        internal static string ExtractString(string obj, string key)
        {
            int k = obj.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
            if (k < 0) return null;
            int colon = obj.IndexOf(':', k + key.Length + 2);
            if (colon < 0) return null;
            int q = colon + 1;
            while (q < obj.Length && char.IsWhiteSpace(obj[q])) q++;
            if (q >= obj.Length || obj[q] != '"') return null;
            q++;
            var sb = new StringBuilder();
            while (q < obj.Length && obj[q] != '"')
            {
                if (obj[q] == '\\' && q + 1 < obj.Length) { q++; sb.Append(obj[q]); }
                else sb.Append(obj[q]);
                q++;
            }
            return sb.ToString();
        }

        /// <summary>对象里取整数字段（无/解析失败返回 fallback）。</summary>
        internal static int ExtractInt(string obj, string key, int fallback)
        {
            int k = obj.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
            if (k < 0) return fallback;
            int colon = obj.IndexOf(':', k + key.Length + 2);
            if (colon < 0) return fallback;
            int q = colon + 1;
            while (q < obj.Length && char.IsWhiteSpace(obj[q])) q++;
            int e = q;
            while (e < obj.Length && obj[e] != ',' && obj[e] != '}') e++;
            int v;
            return int.TryParse(obj.Substring(q, e - q).Trim(), out v) ? v : fallback;
        }

        /// <summary>对象里取布尔字段（无/解析失败返回 fallback）。</summary>
        internal static bool ExtractBool(string obj, string key, bool fallback)
        {
            int k = obj.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
            if (k < 0) return fallback;
            int colon = obj.IndexOf(':', k + key.Length + 2);
            if (colon < 0) return fallback;
            int q = colon + 1;
            while (q < obj.Length && char.IsWhiteSpace(obj[q])) q++;
            int e = q;
            while (e < obj.Length && obj[e] != ',' && obj[e] != '}') e++;
            string v = obj.Substring(q, e - q).Trim();
            if (v == "true") return true;
            if (v == "false") return false;
            return fallback;
        }

        // ═══ 极简 JSON 字段提取（唯一实现；此前 WorldComp/DirectorServer/EventSemantics 各维护一份）═══

        /// <summary>找 "key" 冒号键位（跳过名字相同但不是键的字符串值——要求键后紧跟冒号）。</summary>
        internal static int IndexOfKey(string s, string key, int from)
        {
            string needle = "\"" + key + "\"";
            int idx = from;
            while (true)
            {
                idx = s.IndexOf(needle, idx, StringComparison.Ordinal);
                if (idx < 0) return -1;
                int after = idx + needle.Length;
                while (after < s.Length && char.IsWhiteSpace(s[after])) after++;
                if (after < s.Length && s[after] == ':') return idx;
                idx += needle.Length;
            }
        }

        /// <summary>从开引号处读 JSON 字符串值（处理转义），q 前进到闭引号之后。</summary>
        internal static string ReadJsonString(string s, ref int q)
        {
            // s[q] == '"'
            var sb = new StringBuilder();
            q++;
            while (q < s.Length)
            {
                char c = s[q];
                if (c == '\\' && q + 1 < s.Length)
                {
                    char n = s[q + 1];
                    switch (n)
                    {
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            if (q + 5 < s.Length)
                            {
                                int code;
                                if (int.TryParse(s.Substring(q + 2, 4),
                                    System.Globalization.NumberStyles.HexNumber,
                                    System.Globalization.CultureInfo.InvariantCulture, out code))
                                {
                                    sb.Append((char)code);
                                    q += 4;
                                }
                                else sb.Append(n);
                            }
                            else sb.Append(n);
                            break;
                        default: sb.Append(n); break; // \" \\ \/ 等
                    }
                    q += 2;
                    continue;
                }
                if (c == '"') { q++; return sb.ToString(); }
                sb.Append(c);
                q++;
            }
            return sb.ToString(); // 未闭合：尽力返回
        }

        /// <summary>极简 JSON 字段提取（导演台命令都是短 JSON）：字符串值解转义返回；其他原样子串返回。</summary>
        internal static string ExtractField(string json, string field)
        {
            if (string.IsNullOrEmpty(json)) return null;
            int key = IndexOfKey(json, field, 0);
            if (key < 0) return null;
            int colon = json.IndexOf(':', key + field.Length + 2);
            if (colon < 0) return null;
            int q = colon + 1;
            while (q < json.Length && char.IsWhiteSpace(json[q])) q++;
            if (q >= json.Length) return null;
            if (json[q] == '"') return ReadJsonString(json, ref q);
            int e = q;
            while (e < json.Length && json[e] != ',' && json[e] != '}') e++;
            return json.Substring(q, e - q).Trim();
        }

        /// <summary>取 JSON 字段原始值（不转义不脱引号——JSON-RPC id 回显原样嵌回包文用）。</summary>
        internal static string ExtractRawValue(string json, string field)
        {
            int key = IndexOfKey(json, field, 0);
            if (key < 0) return "0";
            int colon = json.IndexOf(':', key + field.Length + 2);
            if (colon < 0) return "0";
            int q = colon + 1;
            while (q < json.Length && char.IsWhiteSpace(json[q])) q++;
            int e = q;
            while (e < json.Length && json[e] != ',' && json[e] != '}') e++;
            return json.Substring(q, e - q).Trim();
        }

        /// <summary>取字段名的平衡花括号对象原文（"field":{...}；无则 null；跳过字符串字面量）。</summary>
        internal static string ExtractBalancedObject(string json, string field)
        {
            int key = IndexOfKey(json, field, 0);
            if (key < 0) return null;
            int colon = json.IndexOf(':', key + field.Length + 2);
            if (colon < 0) return null;
            int start = -1, depth = 0;
            for (int i = colon + 1; i < json.Length; i++)
            {
                char c = json[i];
                if (c == '"')
                {
                    i++;
                    while (i < json.Length && json[i] != '"')
                    {
                        if (json[i] == '\\') i++;
                        i++;
                    }
                }
                else if (c == '{')
                {
                    if (start < 0) start = i;
                    depth++;
                }
                else if (c == '}')
                {
                    depth--;
                    if (depth == 0) return json.Substring(start, i - start + 1);
                }
            }
            return null;
        }

        /// <summary>极简 JSON 字符串数组提取（"key": ["a", "b"]；平衡扫描；无则 null）。</summary>
        internal static string[] ExtractStringArray(string json, string key)
        {
            if (string.IsNullOrEmpty(json)) return null;
            int keyIdx = json.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
            if (keyIdx < 0) return null;
            int colon = json.IndexOf(':', keyIdx + key.Length + 2);
            if (colon < 0) return null;
            int lb = json.IndexOf('[', colon);
            if (lb < 0) return null;
            int rb = json.IndexOf(']', lb);
            if (rb < 0) return null;
            string inner = json.Substring(lb + 1, rb - lb - 1);
            var result = new List<string>();
            int i = 0;
            while (i < inner.Length)
            {
                if (inner[i] != '"') { i++; continue; }
                int s = ++i;
                var sb = new StringBuilder();
                while (i < inner.Length && inner[i] != '"')
                {
                    if (inner[i] == '\\' && i + 1 < inner.Length) { i++; sb.Append(inner[i]); }
                    else sb.Append(inner[i]);
                    i++;
                }
                if (i >= inner.Length) break;
                string val = sb.ToString().Trim();
                if (!string.IsNullOrEmpty(val)) result.Add(val);
                i++;
            }
            return result.ToArray();
        }
    }
}
