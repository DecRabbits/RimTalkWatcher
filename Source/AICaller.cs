using System;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Verse;

namespace RimTalkWatcher
{
    /// <summary>
    /// AI 请求层（v3 重建）：Task.Run 异步模型。
    /// v0.6.2 修复（关键）：v2 的 Delegate.BeginInvoke/EndInvoke 是 .NET Remoting 遗产，
    /// net10/Waylith 直接抛 PlatformNotSupportedException（"Operation is not supported
    /// on this platform"）→ 自 B 方案切自直连后所有评论静默失败。现改 Task.Run，
    /// 返回 Task&lt;string&gt;（本身实现 IAsyncResult，调用方 IsCompleted 轮询兼容）。
    /// - 配置由 RimSettingsReader 读取，查询时直接读静态属性；
    /// - 多提供商端点（OpenAI/DeepSeek/OpenRouter/Gemini）；
    /// - 多级响应解析（OpenAI choices / Gemini text / Claude / 任意 content / 纯文本兜底）；
    /// - 失败返回 null，由 WorldComp 处理（不占显示槽、不更新计数）。
    /// </summary>
    public static class AICaller
    {
        /// <summary>最近一次失败的可读原因（诊断透传：设置页「测试 AI」显示用）。</summary>
        public static string LastError;

        private static string _lastLoggedParseError;  // 解析失败日志去重（审查发现13：WorldComp 高频失败别刷日志）

        /// <summary>诊断串脱敏（审查 H）：完整 key 替换 + URL query 里键值参数打码（中转站常把 key 放 URL，
        /// 与 ApiKey 字段不同时按 key 替换会漏）。</summary>
        public static string Redact(string s)
        {
            if (string.IsNullOrEmpty(s)) return s ?? "";
            string result = s;
            string key = RimSettingsReader.ApiKey;
            if (!string.IsNullOrEmpty(key) && result.Contains(key))
                result = result.Replace(key, "***");
            result = Regex.Replace(result,
                "([?&](?:key|api_key|apikey|token|access_token)=)[^&\\s\"']+",
                "$1***", RegexOptions.IgnoreCase);
            return result;
        }

        static AICaller()
        {
            // net48/Unity Mono 老运行时默认可能不带 TLS1.2 → HTTPS 握手失败被上层吞成"返回为空"。
            // net10 下 ServicePointManager 是兼容壳，无副作用；老框架无 Tls12 枚举则忽略。
            try { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; } catch { }
        }

        /// <summary>
        /// 发起异步 POST，返回 Task&lt;string&gt;（IAsyncResult 兼容）；调用方每 Tick 查 IsCompleted。
        /// 线程池上同步完成「写 body → 读响应」，主线程零阻塞、零网络调用。
        /// </summary>
        public static object StartQuery(string systemPrompt, string userMessage, int maxTokens)
        {
            try
            {
                string apiKey   = RimSettingsReader.ApiKey;
                string baseUrl  = RimSettingsReader.BaseUrl;
                string model    = RimSettingsReader.Model;
                string provider = RimSettingsReader.Provider;

                // v0.6.5：Local（LM Studio/Ollama 等本地端点）无需 key——RimTalk 传 null key 照常工作
                bool keyOptional = (provider ?? "").ToLowerInvariant() == "local";
                if (string.IsNullOrEmpty(apiKey) && !keyOptional) return null;

                string targetUrl  = ResolveUrl(baseUrl, provider, model, apiKey);
                if (string.IsNullOrEmpty(targetUrl))
                {
                    Log.Warning("[RimTalkWatcher] StartQuery 未解析出端点: provider=" + provider
                        + " / " + LastError);
                    return null;
                }
                bool p2Local = IsPlayer2Local(targetUrl);
                string jsonPayload = BuildPayload(systemPrompt, userMessage, model, maxTokens, provider, p2Local);
                LastError = null;

                return System.Threading.Tasks.Task.Run(() =>
                {
                    // v0.6.7：本地 Player2（localhost:4315）密钥自动握手——用户没地方填那个 key
                    //（RimTalk 是自动从本地应用登录取的），这里复刻同款握手（后台线程，握手各 2~3s 超时）
                    string key = apiKey;
                    if (string.IsNullOrEmpty(key) && IsPlayer2Local(targetUrl))
                    {
                        key = TryGetPlayer2LocalKey();
                        // 握手失败不再「无鉴权空转」（本地应用必拒，浪费一轮评论）——
                        // 抛错走 FinishQuery 诊断，思考流/测试按钮直接可见原因
                        if (string.IsNullOrEmpty(key))
                            throw new Exception("本地 Player2 握手失败（应用未启动/未登录/登录接口不可达）——启动并登录 Player2 后重试");
                    }
                    return DoQuerySync(targetUrl, jsonPayload, key, provider);
                });
            }
            catch (Exception ex)
            {
                Log.Warning("[RimTalkWatcher] StartQuery 异常: " + ex.Message);
                return null;
            }
        }

        /// <summary>取回异步结果；未完成或失败返回 null。失败原因写入 LastError（诊断透传）。</summary>
        public static string FinishQuery(object asyncResultObj)
        {
            var task = asyncResultObj as System.Threading.Tasks.Task<string>;
            if (task == null || !task.IsCompleted) return null;

            try
            {
                if (task.IsFaulted)
                {
                    // 注意：DoQuerySync 抛 new Exception(detail, we)，GetBaseException 会穿透到
                    // 内层 WebException 的泛化英文消息，丢失我们拼好的 detail → 用 InnerException
                    string msg = task.Exception?.InnerException?.Message
                                 ?? task.Exception?.GetBaseException().Message;
                    msg = Redact(msg);
                    Log.Warning("[RimTalkWatcher] FinishQuery 异常: " + msg);
                    LastError = "请求失败: " + msg;
                    return null;
                }
                if (task.IsCanceled) return null;
                string responseBody = task.Result;
                if (string.IsNullOrEmpty(responseBody))
                {
                    LastError = "HTTP 200 但响应体为空";
                    return null;
                }
                return ParseResponse(responseBody);
            }
            catch (Exception ex)
            {
                Log.Warning("[RimTalkWatcher] FinishQuery 异常: " + ex.Message);
                LastError = "请求失败: " + Redact(ex.Message);
                return null;
            }
        }

        /// <summary>本地 Player2 端点判定（反编译 Player2Client：CurrentApiUrl=http://localhost:4315）。</summary>
        private static bool IsPlayer2Local(string url)
        {
            return url != null && (url.Contains("localhost:4315") || url.Contains("127.0.0.1:4315"));
        }

        /// <summary>复用 RimTalk 的本地 Player2 key 获取（health + /v1/login/web 握手，反编译
        /// Player2Client.TryGetLocalPlayer2Key 私有静态方法，反射调用保持与 RimTalk 同步）。
        /// v0.6.7 验收 P0：实测本机 RimTalk.dll 类全名是 RimTalk.Client.Player2.Player2Client
        /// （GenTypes 无短名回退），旧名只作兜底；key 静态缓存避免每条评论重复 health+login。</summary>
        private static string _p2LocalKey;

        /// <summary>清握手缓存（清空/覆盖密钥、Player2 模式切换时调）——应用重启/重登录后旧缓存必须失效。</summary>
        public static void InvalidatePlayer2Cache() { _p2LocalKey = null; }

        private static string TryGetPlayer2LocalKey()
        {
            if (!string.IsNullOrEmpty(_p2LocalKey)) return _p2LocalKey;
            try
            {
                Type t = GenTypes.GetTypeInAnyAssembly("RimTalk.Client.Player2.Player2Client")
                         ?? GenTypes.GetTypeInAnyAssembly("RimTalk.Client.Player2Client");
                var mi = t?.GetMethod("TryGetLocalPlayer2Key", BindingFlags.NonPublic | BindingFlags.Static);
                if (mi == null) return null;
                var task = mi.Invoke(null, null) as System.Threading.Tasks.Task<string>;
                string key = task != null ? task.GetAwaiter().GetResult() : null;
                if (!string.IsNullOrEmpty(key)) _p2LocalKey = key;
                return key;
            }
            catch (Exception ex)
            {
                Log.Warning("[RimTalkWatcher] Player2 本地握手异常: " + ex.Message);
                return null;
            }
        }

        /// <summary>
        /// 同步请求（仅线程池调用）：写 body → 读响应体。
        /// 非 2xx 抛异常由 FinishQuery 兜底；WebException 会读出错误响应体
        /// （4xx/5xx 的 JSON 错误信息是诊断关键，不能只留"远程服务器返回错误"）。
        /// </summary>
        private static string DoQuerySync(string targetUrl, string jsonPayload, string apiKey, string provider)
        {
            byte[] body = Encoding.UTF8.GetBytes(jsonPayload);

            var req = (HttpWebRequest)WebRequest.Create(targetUrl);
            req.Method = "POST";
            req.ContentType = "application/json";
            req.ContentLength = body.Length;
            req.Timeout = 30000;
            req.ReadWriteTimeout = 30000;

            // v0.6.4：Google 也走 openai-compat 端点（与 RimTalk 一致），Bearer 通用
            if (!string.IsNullOrEmpty(apiKey))
            {
                req.Headers.Set("Authorization", "Bearer " + apiKey);
                req.Headers.Set("x-api-key", apiKey);  // v0.6.5：RimTalk AddAuthHeaders 同时发两者（兼容 Anthropic/Zen 生态）
            }

            // v0.6.7 验收 P1：本地 Player2 请求必须带 game-key 头（RimTalk SendHttpAsync 每个本地请求都发，
            // GameClientId 是 Player2Client 里的公开常量），缺失会被本地应用拒绝
            if (IsPlayer2Local(targetUrl))
            {
                try { req.Headers.Set("player2-game-key", "019a8368-b00b-72bc-b367-2825079dc6fb"); }
                catch { /* 头失败不影响主请求 */ }
            }

            ApplyProviderHeaders(req, provider);

            // 连接建立（DNS/TLS/代理握手）发生在 GetRequestStream/GetResponse，都必须在 try 内，
            // 否则连接期 WebException 走不到下面的 detail 增强。
            try
            {
                using (var rs = req.GetRequestStream())
                    rs.Write(body, 0, body.Length);

                using (var resp = (HttpWebResponse)req.GetResponse())
                {
                    var stream = resp.GetResponseStream();
                    if (stream == null) return "";  // 罕见：零长度响应 → 上层按"HTTP 200 但响应体为空"诊断（审查发现4）
                    using (var reader = new System.IO.StreamReader(stream, Encoding.UTF8))
                        return reader.ReadToEnd();
                }
            }
            catch (WebException we)
            {
                string detail;
                try
                {
                    var er = we.Response as HttpWebResponse;
                    if (er != null)
                    {
                        detail = "HTTP " + (int)er.StatusCode;
                        using (var r = new System.IO.StreamReader(er.GetResponseStream(), Encoding.UTF8))
                        {
                            string eb = r.ReadToEnd();
                            if (!string.IsNullOrEmpty(eb))
                                detail += ": " + Truncate(eb.Replace("\n", " ").Replace("\r", " ").Trim(), 200);
                        }
                    }
                    else
                    {
                        detail = we.Message;
                        if (we.InnerException != null) detail += " / " + we.InnerException.Message;
                    }
                }
                catch { detail = we.Message; }
                // 401/403 = 密钥失效：Player2 握手缓存一并作废，下条评论重新握手（应用重登录场景）
                if (we.Response is HttpWebResponse hr && ((int)hr.StatusCode == 401 || (int)hr.StatusCode == 403))
                    InvalidatePlayer2Cache();
                throw new Exception(Redact(detail), we);
            }
        }

        /// <summary>诊断用：描述当前会解析出的端点（与测试请求走完全相同的 ResolveUrl 路径）。</summary>
        public static string DescribeEndpoint()
        {
            string url = ResolveUrl(RimSettingsReader.BaseUrl, RimSettingsReader.Provider,
                                    RimSettingsReader.Model, RimSettingsReader.ApiKey);
            return "provider=" + RimSettingsReader.Provider
                 + "\nmodel(有效)=" + RimSettingsReader.Model
                 + "\nmodel(原始)=" + RimSettingsReader.SelectedModelRaw
                 + (string.IsNullOrEmpty(RimSettingsReader.CustomModelNameRaw) ? "" : " / custom=" + RimSettingsReader.CustomModelNameRaw)
                 + "\nbaseUrl(原始)=" + Redact(RimSettingsReader.BaseUrl)
                 + "\n→ 解析端点=" + (url == null ? "(null)" : Redact(url))
                 + (LastError != null ? "\n解析备注=" + Redact(LastError) : "");
        }

        // ══════════════════════════════════════════════
        //  请求构建
        // ══════════════════════════════════════════════

        private static string BuildPayload(string system, string user, string model, int maxTokens, string provider, bool player2Local)
        {
            // v0.6.5（审查 L）：不再发 max_tokens/temperature——反编译核实 RimTalk 的 base payload
            // 没有这两个字段。思考型模型（R1/o系列/gemini-thinking）会把 max_tokens 整个耗在
            // reasoning 上 → content=null →「RimTalk 正常本 mod 失败」复发。长度约束由提示词承载。
            // maxTokens 参数保留供调试用，不进 payload。
            // v0.6.7 验收 P1：本地 Player2 请求 payload 不含 model 字段（反编译核实 RimTalk 的
            // Player2 BuildRequestJson 不设置 ChatRequest.Model，ToPayload 空 model 不写）
            // ——本地应用可能拒收未知模型名。
            var sb = new StringBuilder();
            if (!player2Local)
            {
                sb.Append("{\"model\":\"");
                sb.Append(JsonUtil.Escape(model));
                sb.Append("\",");
            }
            else
            {
                sb.Append("{");
            }
            sb.Append("\"messages\":[");
            sb.Append("{\"role\":\"system\",\"content\":\"");
            sb.Append(JsonUtil.Escape(system));
            sb.Append("\"},");
            sb.Append("{\"role\":\"user\",\"content\":\"");
            sb.Append(JsonUtil.Escape(user));
            sb.Append("\"}]}");

            // v0.6.4：RimTalk 用户在 ApiConfig.CustomRequestJson 里的自定义参数（temperature/top_p 等）
            // RimTalk 会 MergeJson 合入请求，本 mod 之前无视它 → 行为不一致。这里反射复用
            // RimTalk.Util.JsonUtil.MergeJson 保证语义完全相同；RimTalk 不在场或失败则保持原 payload。
            string custom = RimSettingsReader.CustomRequestJson;
            if (!string.IsNullOrWhiteSpace(custom))
            {
                try
                {
                    Type jt = GenTypes.GetTypeInAnyAssembly("RimTalk.Util.JsonUtil");
                    if (jt != null)
                    {
                        var mi = jt.GetMethod("MergeJson", BindingFlags.Public | BindingFlags.Static);
                        if (mi != null)
                        {
                            object merged = mi.Invoke(null, new object[] { sb.ToString(), custom });
                            if (merged is string ms && !string.IsNullOrEmpty(ms))
                            {
                                if (RimTalkWatcherMod.Instance?.Settings.debugMode == true)
                                    Log.Message("[RimTalkWatcher] CustomRequestJson 已合入请求");
                                return ms;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Warning("[RimTalkWatcher] CustomRequestJson 合并失败，按原始 payload 发送: " + ex.Message);
                }
            }
            return sb.ToString();
        }

        private static string ResolveUrl(string endpoint, string provider, string model, string key)
        {
            // v0.6.4：完全对齐 RimTalk 反编译核实的行为（AIClientFactory.CreateServiceInstanceAsync）：
            //   命名 provider → 无视 BaseUrl，直接用 registry 端点表；
            //   Local/Custom → 用 BaseUrl 经 FormatEndpointUrl 规范化（根路径补 /v1/chat/completions，
            //   /v1 结尾补 /chat/completions，其余视为完整端点）。旧版原样使用 BaseUrl，
            //   用户填 ".../v1" 时 RimTalk 正常而本 mod POST 到根路径 → 404（本次用户反馈的真因）。
            string pl = (provider ?? "").ToLowerInvariant();

            switch (pl)
            {
                case "google":      return "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions";
                case "openai":      return "https://api.openai.com/v1/chat/completions";
                case "deepseek":    return "https://api.deepseek.com/v1/chat/completions";
                case "grok":        return "https://api.x.ai/v1/chat/completions";
                case "glm":         return "https://api.z.ai/api/paas/v4/chat/completions";
                case "glmcoding":   return "https://api.z.ai/api/coding/paas/v4/chat/completions";
                case "openrouter":  return "https://openrouter.ai/api/v1/chat/completions";
                case "alibabaintl": return "https://dashscope-intl.aliyuncs.com/compatible-mode/v1/chat/completions";
                case "alibabacn":   return "https://dashscope.aliyuncs.com/compatible-mode/v1/chat/completions";
                case "claude":      return "https://api.anthropic.com/v1/chat/completions";
                case "moonshot":    return "https://api.moonshot.ai/v1/chat/completions";
                case "opencodezen": return "https://opencode.ai/zen/v1/chat/completions";
                case "opencodego":  return "https://opencode.ai/zen/go/v1/chat/completions";
                case "player2":
                    LastError = "Player2 协议私有，不支持直连测试（RimTalk 本体可正常用）";
                    return null;
                case "local":
                    string lu = FormatEndpointUrl(endpoint);
                    if (string.IsNullOrEmpty(lu))
                    {
                        LastError = "Local 服务商需要在 RimTalk 设置中填写 BaseUrl";
                        return null;
                    }
                    return lu;
                case "custom":
                    // v0.6.7：Custom 是合法 provider（自定义 API 覆盖模式），端点非法要给准确提示
                    string cu2 = FormatEndpointUrl(endpoint);
                    if (!string.IsNullOrEmpty(cu2)) return cu2;
                    LastError = "Custom 服务商需要填写有效端点（如 http://localhost:4315）";
                    return null;
                default:
                    // Custom / 已知未知 provider：BaseUrl 当端点（与 RimTalk 同款规范化）
                    string cu = FormatEndpointUrl(endpoint);
                    if (!string.IsNullOrEmpty(cu)) return cu;
                    // v0.6.5（审查 M）：未知 provider 且无可用 BaseUrl → 拒发，
                    // 绝不静默把用户 key 发给 openai.com（RimTalk 同为 return null 不发请求）
                    LastError = "未识别的 provider（" + (provider ?? "空") + "）且 BaseUrl 缺失/非法，无法确定端点";
                    return null;
            }
        }

        /// <summary>RimTalk OpenAIClient.FormatEndpointUrl 的等价实现（反编译 1.6 DLL 逐行核实）。</summary>
        private static string FormatEndpointUrl(string baseUrl)
        {
            if (string.IsNullOrEmpty(baseUrl)) return "";
            string text = baseUrl.Trim().TrimEnd('/');
            Uri uri;
            try { uri = new Uri(text); } catch { return ""; }
            string path = uri.AbsolutePath ?? "/";
            if (path == "/" || string.IsNullOrEmpty(path.Trim('/')))
                return text + "/v1/chat/completions";
            if (path.TrimEnd('/') == "/v1")
                return text + "/chat/completions";
            return text;
        }

        /// <summary>provider 附加头（反编译 AIProviderRegistry.ExtraHeaders / AddAuthHeaders 对齐）。</summary>
        private static void ApplyProviderHeaders(HttpWebRequest req, string provider)
        {
            try
            {
                string pl = (provider ?? "").ToLowerInvariant();
                if (pl == "openrouter")
                {
                    req.Headers.Set("HTTP-Referer", "https://github.com/jlibrary/RimTalk");
                    req.Headers.Set("X-Title", "RimTalk");  // v0.6.5：与 RimTalk 同值（应用统计口径一致）
                }
                else if (pl == "claude")
                {
                    req.Headers.Set("anthropic-version", "2023-06-01");
                }
                else if (pl == "opencodezen" || pl == "opencodego")
                {
                    // 会话头：反射读 RimTalk Settings.OpenCodeSessionId，读不到则跳过
                    try
                    {
                        Type st = GenTypes.GetTypeInAnyAssembly("RimTalk.Settings");
                        var inst = st?.GetMethod("Get", BindingFlags.Public | BindingFlags.Static)?.Invoke(null, null);
                        var sid = inst?.GetType().GetField("OpenCodeSessionId")?.GetValue(inst)?.ToString();
                        if (!string.IsNullOrEmpty(sid))
                            req.Headers.Set("x-opencode-session", sid);
                    }
                    catch { }
                }
            }
            catch { /* 头失败不影响主请求 */ }
        }

        // ══════════════════════════════════════════════
        //  响应解析（多级兜底）
        // ══════════════════════════════════════════════

        private static string ParseResponse(string body)
        {
            if (string.IsNullOrEmpty(body)) return null;

            // 1. OpenAI choices[].message.content
            string result = ExtractByRegex(body,
                "\"choices\"\\s*:\\s*\\[\\s*\\{[^}]*\"message\"\\s*:\\s*\\{[^}]*\"content\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
            if (result != null) return result;

            // 2. Gemini candidates[].content.parts[].text
            result = ExtractByRegex(body,
                "\"text\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
            if (result != null) return result;

            // 3. Claude content[].text
            result = ExtractByRegex(body,
                "\"content\"\\s*:\\s*\\[\\s*\\{[^}]*\"text\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
            if (result != null) return result;

            // 4. 任意 "content":"..."
            result = ExtractByRegex(body,
                "\"content\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*?)\"");
            if (result != null) return result;

            // 5. 纯文本兜底（非 JSON 才用）
            string cleaned = body.Trim();
            cleaned = Regex.Replace(cleaned, "^```(?:json)?\\s*|\\s*```$", "");
            if (!cleaned.StartsWith("{"))
                return Truncate(cleaned, 500);

            // 6. 全部格式不识别：提取诊断信息到 LastError 后判空。
            // 常见两类真凶：
            //   a) 网关/中转站以 HTTP 200 返回错误 JSON（{"error":{"message":...}}）；
            //   b) 思考型模型（R1/o系列/带thinking的兼容网关）把 max_tokens 耗在 reasoning 上，
            //      返回 content:null / finish_reason=length，五级正则全部落空。
            string em = ExtractByRegex(body, "\"message\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
            if (!string.IsNullOrEmpty(em))
                // ExtractByRegex 已 Unescape，勿二次反转义；\n 转真实换行会破坏单行展示（审查发现2）
                LastError = "服务端错误: " + Truncate(em.Replace("\n", " ").Replace("\r", " ").Trim(), 200);
            else if (body.Contains("\"content\":null") || body.Contains("\"content\": null"))
                LastError = "模型返回 content=null（常见于思考型模型把 max_tokens 耗在思考上，可在 RimTalk 换非思考模型）";
            else
                LastError = "响应无法解析: " + Truncate(body.Replace("\n", " ").Replace("\r", " ").Trim(), 160);
            LastError = Redact(LastError);
            if (!string.Equals(_lastLoggedParseError, LastError, StringComparison.Ordinal))
            {
                _lastLoggedParseError = LastError;
                Log.Warning("[RimTalkWatcher] AI 响应解析失败: " + LastError);
            }
            return null;
        }

        private static string ExtractByRegex(string text, string pattern)
        {
            try
            {
                var m = Regex.Match(text, pattern, RegexOptions.Singleline);
                if (m.Success && !string.IsNullOrEmpty(m.Groups[1].Value))
                    return Regex.Unescape(m.Groups[1].Value);
            }
            catch { }
            return null;
        }

        private static string Truncate(string s, int maxLen)
        {
            if (string.IsNullOrEmpty(s) || s.Length <= maxLen) return s;
            return s.Substring(0, maxLen) + "...";
        }
    }
}