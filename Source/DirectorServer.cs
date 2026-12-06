using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Verse;

namespace RimTalkWatcher
{
    /// <summary>
    /// 网页导演台（Phase B）：本机回环 HTTP 服务 + 单页控制台。
    /// TcpListener 手写最小 HTTP——HttpListener 走 http.sys 需要管理员 URLACL 注册，
    /// 游戏玩家常态非管理员直接排除；裸 socket 双版本（net48/net10）零依赖通用。
    /// 只绑 127.0.0.1（外网不可达）；默认关，设置面板手动开。
    /// 线程模型（与游戏主线程零共享可变状态——仿 WorldComp 队列模式）：
    ///   IO 线程：accept 后丢线程池处理（并发上限 16，防慢客户端串行卡死全部轮询）；
    ///   /api/state 只回主线程发布的缓存快照字符串；/api/cmd 把 body 丢进并发队列立即回 ok
    ///   ——IO/线程池线程绝不碰任何游戏对象；
    ///   主线程（WorldComponentTick + Root.Update 心跳）：发布快照 + 消费命令队列
    ///   （Root.Update 心跳让暂停状态下导演台也活着——暂停时 tick 停但 UI 帧不停）。
    /// 安全：Host/Origin 按行解析校验（防跨站 CSRF / DNS rebinding / 头值走私），
    ///   资产白名单硬编码防路径穿越。
    /// </summary>
    public static class DirectorServer
    {
        private const int MaxConcurrentConns = 16;
        private const int MaxCommandQueue = 64;
        private const int MaxCommandBody = 4096;
        private const int MaxRequestBytes = 65536;

        private static TcpListener _listener;
        private static Thread _thread;
        private static volatile bool _running;
        private static int _port;
        private static volatile string _stateJson = "{}";
        private static readonly ConcurrentQueue<string> Commands = new ConcurrentQueue<string>();
        private static string _consoleHtml;
        private static string _consoleErr;
        private static int _activeConns; // 线程池并发计数（Interlocked）

        // ── 精灵/画面资产：从游戏目录 Textures 直供 ──
        // 白名单硬编码（防路径穿越）；目录由 Mod 构造时传入（部署目录必有 Textures）。
        private static string _assetRoot;
        private static readonly HashSet<string> PetAssets = new HashSet<string>(StringComparer.Ordinal)
        {
            "pet_alert.png", "pet_flee.png", "pet_idle_1.png", "pet_idle_2.png",
            "pet_idle_3.png", "pet_sit.png", "pet_sleep.png", "pet_walk.png"
        };
        // splash.css/js 走嵌入资源（随 DLL 版本锁死）；face.*/template.json 走磁盘（用户可换媒体）。
        private static readonly HashSet<string> WebAssets = new HashSet<string>(StringComparer.Ordinal)
        {
            "face.mp4", "face.jpg", "template.json", "splash.css", "splash.js"
        };

        public static void SetAssetRoot(string dir) { _assetRoot = dir; }

        public static bool Running { get { return _running; } }
        public static int Port { get { return _port; } }

        /// <summary>启动（幂等：已在跑先停再起，端口变更生效）。</summary>
        public static void Start(int port)
        {
            Stop();
            if (port < 1024 || port > 65535) port = 8765;
            _port = port;
            try
            {
                TcpListener listener = new TcpListener(IPAddress.Loopback, port);
                listener.Start();
                _listener = listener;
                _running = true;
                // listener 以参数传入线程（不用静态字段读——Stop/Start 窗口内旧线程
                // 不会摸到新 listener，杜绝双 accept 线程竞态）
                _thread = new Thread(Loop);
                _thread.IsBackground = true; // 游戏退出不阻塞进程
                _thread.Start(listener);
                Log.Message("[RimTalkWatcher] 网页导演台已启动：http://127.0.0.1:" + port + "/（仅本机可达）");
            }
            catch (Exception ex)
            {
                _running = false;
                Log.Warning("[RimTalkWatcher] 网页导演台启动失败（端口被占用？）：" + ex.Message);
            }
        }

        public static void Stop()
        {
            if (!_running) return;
            _running = false;
            try { _listener.Stop(); } catch { }
            _listener = null;
            Thread t = _thread;
            if (t != null && t != Thread.CurrentThread)
            {
                t.Join(1500); // 等 accept 线程退出（防 Stop→Start 窗口内双线程复用 listener）
            }
            _thread = null;
            Log.Message("[RimTalkWatcher] 网页导演台已停止。");
        }

        /// <summary>主线程发布最新状态快照（IO 线程只回这份缓存）。</summary>
        public static void PublishState(string json) { _stateJson = json; }

        // 最近一次 /api/state 被拉取的时间（IO 线程写，主线程读；volatile int 足够）。
        // 无人观看时主线程跳过 10~30KB 快照 JSON 的拼装——纯省，快照内容不变。
        private static volatile int _lastStateGetMs = -100000;

        /// <summary>最近 3 秒内是否有浏览器拉过 /api/state（发布惰性化判据）。</summary>
        public static bool ViewerActive
        {
            get { return Environment.TickCount - _lastStateGetMs < 3000; }
        }

        /// <summary>主线程消费导演台命令（原始 JSON body）。</summary>
        public static bool TryDequeue(out string cmd) { return Commands.TryDequeue(out cmd); }

        /// <summary>命令队列当前积压数（诊断/测试用）。</summary>
        public static int QueuedCount { get { return Commands.Count; } }

        private static void Loop(object obj)
        {
            TcpListener listener = (TcpListener)obj;
            while (_running)
            {
                TcpClient client = null;
                try
                {
                    client = listener.AcceptTcpClient();
                }
                catch
                {
                    if (_running) Thread.Sleep(200); // Stop() 引发的异常直接退出
                    continue;
                }
                // 每连接丢线程池（上限 16）：慢客户端最多占满池子，不再串行卡死全部轮询
                if (Interlocked.Increment(ref _activeConns) <= MaxConcurrentConns)
                {
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        try { Handle(client); } catch { }
                        try { client.Close(); } catch { }
                        Interlocked.Decrement(ref _activeConns);
                    });
                }
                else
                {
                    Interlocked.Decrement(ref _activeConns);
                    try { client.Close(); } catch { } // 过载保护：直接拒绝
                }
            }
        }

        /// <summary>按行解析请求头（行首认头名——头**值**里出现的 "Origin:" 等字样不再被误认为头）。</summary>
        private static Dictionary<string, string> ParseHeaders(string head)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(head)) return map;
            int lineStart = 0;
            bool first = true;
            while (lineStart <= head.Length)
            {
                int eol = head.IndexOf("\r\n", lineStart, StringComparison.Ordinal);
                if (eol < 0) eol = head.Length;
                if (!first) // 第一行是请求行，跳过
                {
                    int colon = head.IndexOf(':', lineStart, Math.Max(0, eol - lineStart));
                    if (colon > lineStart)
                    {
                        string name = head.Substring(lineStart, colon - lineStart);
                        // 头名不能含空格（防把 "Referer: http://x?Origin: y" 这类值拆成头）
                        if (name.Length > 0 && name.IndexOf(' ') < 0 && name.IndexOf('\t') < 0)
                        {
                            string value = head.Substring(colon + 1, eol - (colon + 1)).Trim();
                            string key = name.Trim();
                            if (!map.ContainsKey(key)) map[key] = value;
                        }
                    }
                }
                first = false;
                if (eol >= head.Length) break;
                lineStart = eol + 2;
            }
            return map;
        }

        private static void Handle(TcpClient client)
        {
            client.ReceiveTimeout = 5000;
            client.SendTimeout = 5000;
            NetworkStream ns = client.GetStream();

            // 读原始字节累积（MemoryStream：头/体边界按字节切，多段 TCP 读不串位）
            byte[] buf = new byte[4096];
            var raw = new MemoryStream();
            int total = 0;
            int headerEnd = -1;
            while (total < MaxRequestBytes)
            {
                int n = ns.Read(buf, 0, buf.Length);
                if (n <= 0) break;
                raw.Write(buf, 0, n);
                total += n;
                string probe = Encoding.UTF8.GetString(raw.GetBuffer(), 0, (int)raw.Length);
                headerEnd = probe.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (headerEnd >= 0) break;
            }
            if (headerEnd < 0) { WriteResponse(ns, 400, "text/plain", "bad request", false); return; }

            string request = Encoding.UTF8.GetString(raw.GetBuffer(), 0, (int)raw.Length);
            string requestLine = request.Substring(0, request.IndexOf("\r\n", StringComparison.Ordinal));
            string[] parts = requestLine.Split(' ');
            if (parts.Length < 2) { WriteResponse(ns, 400, "text/plain", "bad request", false); return; }
            string method = parts[0];
            string path = parts[1];
            bool headOnly = method == "HEAD";

            // ── 本机回环的 CSRF / DNS-rebinding 防线（对抗性审查新增）──
            // 只绑 127.0.0.1 挡不住两类攻击：
            //   ① drive-by CSRF：玩家开着导演台时访问恶意网页，页面 JS 对
            //      http://127.0.0.1:port/api/cmd 发跨站 POST（简单请求无预检，
            //      响应虽被 CORS 拦但**命令已执行**——可注入导演提示/常识=注入叙事者 prompt）；
            //   ② DNS rebinding：攻击域解析到 127.0.0.1，Host 头是攻击域而非本机。
            // 防线：Host 必须是 127.0.0.1/localhost:<port>；Origin 头存在时必须是本源。
            // 头解析按行取（ParseHeaders）：头值里出现的 "Origin: …" 字样不会被误认。
            Dictionary<string, string> headers = ParseHeaders(request.Substring(0, headerEnd));
            if (!HeaderAllowed(headers))
            {
                Log.Warning("[RimTalkWatcher] 导演台拒绝可疑请求（Origin/Host 校验失败，疑似跨站探测）");
                WriteResponse(ns, 403, "text/plain",
                    "forbidden: Host/Origin check failed (use http://127.0.0.1:" + _port + "/)", false);
                return;
            }

            // 健壮性：剥掉 query 串（浏览器/插件可能附带 ?x=1——带 query 的路由会 404）
            int qIdx = path.IndexOf('?');
            if (qIdx >= 0) path = path.Substring(0, qIdx);

            if ((method == "GET" || headOnly) && (path == "/" || path == "/index.html"))
            {
                string html = LoadConsoleHtml();
                if (html != null) WriteResponse(ns, 200, "text/html; charset=utf-8", html, headOnly);
                else WriteResponse(ns, 500, "text/plain", "console page missing: " + (_consoleErr ?? "?"), false);
                return;
            }
            if ((method == "GET" || headOnly) && path == "/api/state")
            {
                _lastStateGetMs = Environment.TickCount; // 发布惰性化：观众活跃判据
                WriteResponse(ns, 200, "application/json; charset=utf-8", _stateJson ?? "{}", headOnly);
                return;
            }

            // ── 能力清单（RimBridgeServer list_capabilities 思路）：外部 AI agent 发现工具面 ──
            if ((method == "GET" || headOnly) && path == "/api/tools")
            {
                WriteResponse(ns, 200, "application/json; charset=utf-8", BuildToolsJson(), headOnly);
                return;
            }

            // ── 交接记录：每次 AI 请求的完整交接单（最新 30 条）──
            if ((method == "GET" || headOnly) && path == "/api/handoff")
            {
                WriteResponse(ns, 200, "application/json; charset=utf-8", HandoffTrace.ToJson(30), headOnly);
                return;
            }

            // ── 预制词条全库（KN.03 只读浏览）：随 mod 版本固定，按需拉取不进 1.5s 主快照 ──
            if ((method == "GET" || headOnly) && path == "/api/glossary")
            {
                WriteResponse(ns, 200, "application/json; charset=utf-8", DirectorCodex.GlossaryToJson(), headOnly);
                return;
            }

            // ── MCP 薄壳（JSON-RPC 2.0，streamable-http 无状态模式）：initialize / tools/list / tools/call ──
            if (method == "POST" && path == "/mcp")
            {
                HandleMcp(ns, request, headerEnd, total, buf, raw);
                return;
            }
            if ((method == "GET" || headOnly)
                && (path.StartsWith("/pet/", StringComparison.Ordinal) || path.StartsWith("/web/", StringComparison.Ordinal)))
            {
                // 网页资产：白名单内文件名。splash.* 走嵌入资源（随 DLL 版本锁死），
                // face.* 走游戏目录 Textures/Web 磁盘（用户可换媒体）；均 24h 客户端缓存。
                string file = Uri.UnescapeDataString(path.Substring(5));
                string sub = path.StartsWith("/pet/", StringComparison.Ordinal) ? "Pet" : "Web";
                bool isWeb = sub == "Web";
                HashSet<string> allow = isWeb ? WebAssets : PetAssets;
                if (!allow.Contains(file))
                {
                    WriteResponse(ns, 404, "text/plain", "asset not found", false);
                    return;
                }
                try
                {
                    byte[] asset;
                    if (isWeb && (file == "splash.css" || file == "splash.js"))
                        asset = LoadEmbeddedAsset(file);
                    else
                        asset = File.ReadAllBytes(Path.Combine(_assetRoot, sub, file));
                    if (asset == null) { WriteResponse(ns, 404, "text/plain", "asset not found", false); return; }
                    WriteAsset(ns, asset, file, headOnly, headers);
                }
                catch { WriteResponse(ns, 404, "text/plain", "asset not found", false); }
                return;
            }
            if (method == "POST" && path == "/api/cmd")
            {
                // 头之后的字节就是 body（按 Content-Length 续读，上限 4KB）。
                // 全程按**字节**计数（字符计数会导致中文 UTF-8 循环超读、请求挂到超时）。
                int cl = 0;
                string clRaw;
                if (headers.TryGetValue("Content-Length", out clRaw))
                    int.TryParse(clRaw.Trim(), out cl);
                if (cl > MaxCommandBody)
                {
                    // 先收完/丢弃剩余 body 再回 413——立即回包+Close 会触发 RST 把响应吞掉
                    //（浏览器表现成 ERR_CONNECTION_RESET 而非 413）。丢弃上限 64KB（总请求上限）。
                    int want = headerEnd + 4 + cl;
                    int cap = Math.Min(want, MaxRequestBytes);
                    while (total < cap)
                    {
                        int n2 = ns.Read(buf, 0, buf.Length);
                        if (n2 <= 0) break;
                        total += n2;
                    }
                    WriteResponse(ns, 413, "text/plain", "too large", false);
                    return;
                }

                var body = new MemoryStream();
                int have = total - (headerEnd + 4);
                byte[] all = raw.GetBuffer();
                if (have > 0)
                    body.Write(all, headerEnd + 4, Math.Min(have, cl));
                while (body.Length < cl)
                {
                    int n = ns.Read(buf, 0, buf.Length);
                    if (n <= 0) break;
                    body.Write(buf, 0, Math.Min(n, cl - (int)body.Length));
                }
                if (body.Length > 0)
                {
                    // 队列满 = 游戏侧消费停滞（暂停太久/卡死）——明确回 429，前端能看到失败
                    if (Commands.Count >= MaxCommandQueue)
                    {
                        WriteResponse(ns, 429, "application/json; charset=utf-8",
                            "{\"ok\":false,\"reason\":\"命令队列已满（游戏暂停过久或未消费）\"}", false);
                        return;
                    }
                    string bodyStr = Encoding.UTF8.GetString(body.GetBuffer(), 0, (int)body.Length);
                    Commands.Enqueue(bodyStr);
                }
                WriteResponse(ns, 200, "application/json; charset=utf-8", "{\"ok\":true}", false);
                return;
            }

            WriteResponse(ns, 404, "text/plain", "not found", false);
        }

        /// <summary>Host/Origin 校验（本机回环 CSRF + DNS rebinding 防线；头值走私已被 ParseHeaders 按行解析挡死）。</summary>
        private static bool HeaderAllowed(Dictionary<string, string> headers)
        {
            string host;
            if (!headers.TryGetValue("Host", out host) || string.IsNullOrEmpty(host)) return false; // HTTP/1.1 必带 Host
            string hostPort = ":" + _port;
            if (!host.Trim().Equals("127.0.0.1" + hostPort, StringComparison.OrdinalIgnoreCase)
                && !host.Trim().Equals("localhost" + hostPort, StringComparison.OrdinalIgnoreCase))
                return false;

            string origin;
            if (headers.TryGetValue("Origin", out origin) && !string.IsNullOrEmpty(origin))
            {
                origin = origin.Trim();
                if (!origin.Equals("http://127.0.0.1" + hostPort, StringComparison.OrdinalIgnoreCase)
                    && !origin.Equals("http://localhost" + hostPort, StringComparison.OrdinalIgnoreCase))
                    return false; // 浏览器同源 GET/POST 带本源 Origin；跨站必带异源 Origin → 拒
            }
            return true;
        }

        private static void WriteResponse(NetworkStream ns, int code, string contentType, string body, bool headOnly)
        {
            try
            {
                byte[] bodyBytes = Encoding.UTF8.GetBytes(body ?? "");
                string headStr = "HTTP/1.1 " + code + " " + ReasonOf(code) + "\r\n"
                    + "Content-Type: " + contentType + "\r\n"
                    + "Content-Length: " + bodyBytes.Length + "\r\n"
                    + "Connection: close\r\n"
                    + "Cache-Control: no-store\r\n"
                    + "\r\n";
                byte[] headBytes = Encoding.UTF8.GetBytes(headStr);
                ns.Write(headBytes, 0, headBytes.Length);
                if (!headOnly) ns.Write(bodyBytes, 0, bodyBytes.Length);
                ns.Flush();
            }
            catch { }
        }

        /// <summary>
        /// 静态资产响应（允许客户端缓存；支持单段 Range 请求——视频/图片可断点续传与拖动）。
        /// </summary>
        private static void WriteAsset(NetworkStream ns, byte[] data, string servedName, bool headOnly,
            Dictionary<string, string> headers)
        {
            try
            {
                string ext = servedName != null && servedName.IndexOf('.') >= 0
                    ? servedName.Substring(servedName.LastIndexOf('.')).ToLowerInvariant() : "";
                string type = ext == ".png" ? "image/png"
                    : ext == ".jpg" || ext == ".jpeg" ? "image/jpeg"
                    : ext == ".mp4" ? "video/mp4"
                    : ext == ".css" ? "text/css; charset=utf-8"
                    : ext == ".js" ? "application/javascript; charset=utf-8"
                    : ext == ".json" ? "application/json; charset=utf-8"
                    : "application/octet-stream";
                int start = 0, end = data.Length - 1;
                bool partial = false;
                string range;
                if (headers.TryGetValue("Range", out range) && !string.IsNullOrEmpty(range))
                {
                    // 只支持单段 "bytes=a-b" / "bytes=a-" / "bytes=-n"；多段请求回退全量
                    int r = range.IndexOf("bytes=", StringComparison.OrdinalIgnoreCase);
                    if (r >= 0)
                    {
                        string spec = range.Substring(r + 6).Split(',')[0].Trim();
                        int dash = spec.IndexOf('-');
                        if (dash >= 0)
                        {
                            string sa = spec.Substring(0, dash).Trim();
                            string sb = spec.Substring(dash + 1).Trim();
                            if (sa.Length == 0 && sb.Length > 0)
                            {
                                int suffix;
                                if (int.TryParse(sb, out suffix) && suffix > 0)
                                {
                                    start = Math.Max(0, data.Length - suffix);
                                    partial = true;
                                }
                            }
                            else
                            {
                                int a, b = data.Length - 1;
                                if (int.TryParse(sa, out a) && a >= 0 && a < data.Length)
                                {
                                    start = a;
                                    if (sb.Length > 0 && int.TryParse(sb, out b) && b >= a && b < data.Length) end = b;
                                    partial = true;
                                }
                            }
                        }
                    }
                }
                string headStr;
                if (partial)
                {
                    int len = end - start + 1;
                    headStr = "HTTP/1.1 206 Partial Content\r\n"
                        + "Content-Type: " + type + "\r\n"
                        + "Content-Length: " + len + "\r\n"
                        + "Content-Range: bytes " + start + "-" + end + "/" + data.Length + "\r\n"
                        + "Connection: close\r\n"
                        + "Cache-Control: public, max-age=86400\r\n"
                        + "\r\n";
                    byte[] headBytes = Encoding.UTF8.GetBytes(headStr);
                    ns.Write(headBytes, 0, headBytes.Length);
                    if (!headOnly) ns.Write(data, start, len);
                    ns.Flush();
                    return;
                }
                headStr = "HTTP/1.1 200 OK\r\n"
                    + "Content-Type: " + type + "\r\n"
                    + "Content-Length: " + data.Length + "\r\n"
                    + "Accept-Ranges: bytes\r\n"
                    + "Connection: close\r\n"
                    + "Cache-Control: public, max-age=86400\r\n"
                    + "\r\n";
                byte[] head200 = Encoding.UTF8.GetBytes(headStr);
                ns.Write(head200, 0, head200.Length);
                if (!headOnly) ns.Write(data, 0, data.Length);
                ns.Flush();
            }
            catch { }
        }

        private static string ReasonOf(int code)
        {
            switch (code)
            {
                case 200: return "OK";
                case 206: return "Partial Content";
                case 400: return "Bad Request";
                case 403: return "Forbidden";
                case 404: return "Not Found";
                case 413: return "Payload Too Large";
                case 429: return "Too Many Requests";
                case 500: return "Internal Server Error";
                default: return "";
            }
        }

        /// <summary>读嵌入资产（DirectorConsole.html / splash.css / splash.js；找不到时缓存错误信息便于诊断）。</summary>
        private static string LoadConsoleHtml()
        {
            if (_consoleHtml != null) return _consoleHtml;
            if (_consoleErr != null) return null;
            try
            {
                var asm = typeof(DirectorServer).Assembly;
                foreach (string name in asm.GetManifestResourceNames())
                {
                    if (name.EndsWith("DirectorConsole.html", StringComparison.OrdinalIgnoreCase))
                    {
                        using (Stream s = asm.GetManifestResourceStream(name))
                        using (var sr = new StreamReader(s, Encoding.UTF8))
                            _consoleHtml = sr.ReadToEnd();
                        return _consoleHtml;
                    }
                }
                _consoleErr = "embedded resource not found";
            }
            catch (Exception ex)
            {
                _consoleErr = ex.Message;
            }
            return null;
        }

        /// <summary>能力清单 JSON：读端点 + 全部注册命令（DirectorCommands 注册表）。</summary>
        private static string BuildToolsJson()
        {
            var sb = new StringBuilder(2048);
            sb.Append("{\"server\":\"rimtalk-watcher-director\",")
              .Append("\"state\":\"/api/state\",")
              .Append("\"glossary\":\"/api/glossary\",")
              .Append("\"readme\":\"写命令 POST /api/cmd body={\\\"cmd\\\":\\\"名字\\\",...}\";")
              .Append("本机回环只读游戏状态，不改动游戏内数据（只评论不干预）\",")
              .Append("\"commands\":[");
            bool first = true;
            foreach (string name in DirectorCommands.Names)
            {
                if (!first) sb.Append(",");
                first = false;
                sb.Append("{\"name\":\"").Append(JsonUtil.Escape(name))
                   .Append("\",\"desc\":\"").Append(JsonUtil.Escape(DirectorCommands.Describe(name)))
                   .Append("\"}");
            }
            sb.Append("]}");
            return sb.ToString();
        }

        // ═══ MCP watcher_command 真实回执 ═══
        // 旧版入队即回 {"ok":true}——拒绝原因只出现在网页 ack 里，外部 agent 拿不到。
        // 改为：注入负数 seq（避开前端正数）→ 先注册等待器再入队（防主线程抢先消费）
        // → 主线程 Ack 时唤醒 → 最长等 5s，超时仍回「已入队待执行」（暂停中命令稍后生效）。

        /// <summary>一条 MCP 命令的等待结果（RegisterAckWaiter 返回）。</summary>
        public sealed class AckWaiter
        {
            public readonly ManualResetEventSlim Ev = new ManualResetEventSlim(false);
            public bool Ok;
            public string Reason;
        }

        private static readonly object _ackWaitersLock = new object();
        private static readonly Dictionary<int, AckWaiter> _ackWaiters = new Dictionary<int, AckWaiter>();
        private static int _mcpSeq = 0; // 每次递减，绝不与前端正数 seq 相撞

        /// <summary>注册 ack 等待器（必须在入队之前——防竞态：主线程先消费完 CompleteAck 找不到等待器）。</summary>
        public static AckWaiter RegisterAckWaiter(int seq)
        {
            lock (_ackWaitersLock)
            {
                AckWaiter w;
                if (!_ackWaiters.TryGetValue(seq, out w)) { w = new AckWaiter(); _ackWaiters[seq] = w; }
                return w;
            }
        }

        /// <summary>等待结束后摘除等待器（防字典泄漏）。</summary>
        public static void RemoveAckWaiter(int seq)
        {
            lock (_ackWaitersLock) { _ackWaiters.Remove(seq); }
        }

        /// <summary>主线程 Ack 调用：唤醒对应等待器（没有就忽略——网页命令不注册）。</summary>
        public static void CompleteAck(int seq, bool ok, string reason)
        {
            AckWaiter w = null;
            lock (_ackWaitersLock)
            {
                if (_ackWaiters.TryGetValue(seq, out w)) _ackWaiters.Remove(seq);
            }
            if (w != null)
            {
                w.Ok = ok;
                w.Reason = reason ?? "";
                w.Ev.Set();
            }
        }

        /// <summary>给命令 JSON 注入 seq（进首层对象；空对象 {} 也正确）。</summary>
        private static string InjectCmdSeq(string args, int seq)
        {
            string a = args.TrimStart();
            if (a.Length == 0) return args;
            string field = "\"seq\":" + seq;
            if (a.Length >= 2 && a[0] == '{')
            {
                if (a.Trim().Length == 2) return "{" + field + "}"; // 空对象
                return a.Insert(1, field + ",");
            }
            return args;
        }

        // ═══ MCP 薄壳（JSON-RPC 2.0 · streamable-http 无状态模式）═══
        // 支持：initialize / notifications/initialized / tools/list / tools/call。
        // 工具：watcher_state（读快照）· watcher_command（下发命令=等价 /api/cmd）。
        // 安全：与 /api/cmd 同走 Host/Origin 回环校验；命令仍在主线程消费。

        private static void HandleMcp(NetworkStream ns, string request, int headerEnd, int total,
            byte[] buf, MemoryStream raw)
        {
            // 读完整 body（Content-Length 续读）
            string lower = request.ToLowerInvariant();
            int cli = lower.IndexOf("content-length:", StringComparison.Ordinal);
            int cl = 0;
            if (cli >= 0)
            {
                string clStr = request.Substring(cli + 15).TrimStart();
                int eol = clStr.IndexOf("\r\n", StringComparison.Ordinal);
                if (eol >= 0) clStr = clStr.Substring(0, eol);
                int.TryParse(clStr.Trim(), out cl);
            }
            if (cl > MaxRequestBytes) { WriteResponse(ns, 413, "text/plain", "too large", false); return; }
            var body = new MemoryStream();
            int have = total - (headerEnd + 4);
            byte[] all = raw.GetBuffer();
            if (have > 0) body.Write(all, headerEnd + 4, Math.Min(have, cl));
            while (body.Length < cl)
            {
                int n = ns.Read(buf, 0, buf.Length);
                if (n <= 0) break;
                body.Write(buf, 0, Math.Min(n, cl - (int)body.Length));
            }
            string bodyStr = Encoding.UTF8.GetString(body.GetBuffer(), 0, (int)body.Length);

            string method = JsonUtil.ExtractString(bodyStr, "method");
            // 无 id 的通知（initialized）：202 空响应
            bool hasId = JsonUtil.IndexOfKey(bodyStr, "id", 0) >= 0;
            if (string.IsNullOrEmpty(method))
            {
                WriteResponse(ns, 400, "application/json", "{\"error\":\"missing method\"}", false);
                return;
            }
            if (!hasId)
            {
                WriteResponse(ns, 202, "application/json", "{}", false);
                return;
            }
            string id = JsonUtil.ExtractRawValue(bodyStr, "id");

            if (method == "initialize")
            {
                string clientVer = JsonUtil.ExtractString(bodyStr, "protocolVersion");
                string ver = clientVer == "2025-06-18" ? "2025-06-18" : "2024-11-05";
                WriteResponse(ns, 200, "application/json",
                    "{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"result\":{\"protocolVersion\":\"" + ver + "\","
                    + "\"capabilities\":{\"tools\":{}},"
                    + "\"serverInfo\":{\"name\":\"rimtalk-watcher\",\"version\":\"" + JsonUtil.Escape(RimTalkWatcherMod.ModVersion) + "\"}}}", false);
                return;
            }
            if (method == "tools/list")
            {
                WriteResponse(ns, 200, "application/json",
                    "{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"result\":{\"tools\":["
                    + "{\"name\":\"watcher_state\",\"description\":\"读导演台状态快照（游戏日/暂停/冷却/热度/时间线/常识/设置）\","
                    + "\"inputSchema\":{\"type\":\"object\",\"properties\":{}}},"
                    + "{\"name\":\"watcher_command\",\"description\":\"下发导演台命令并等待真实执行结果（拒绝原因/成功，最长等 5 秒；命令清单见 /api/tools）\","
                    + "\"inputSchema\":{\"type\":\"object\",\"properties\":{\"cmd\":{\"type\":\"string\"}},\"required\":[\"cmd\"]}}"
                    + "]}}", false);
                return;
            }
            if (method == "tools/call")
            {
                string tool = JsonUtil.ExtractString(bodyStr, "name");
                if (tool == "watcher_state")
                {
                    WriteResponse(ns, 200, "application/json",
                        "{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"result\":{\"content\":[{\"type\":\"text\","
                        + "\"text\":" + JsonUtil.Escape(_stateJson ?? "{}") + "}]}}", false);
                    return;
                }
                if (tool == "watcher_command")
                {
                    // arguments 平衡花括号提取 → 原样作为 /api/cmd body 入队（主线程消费）
                    string args = JsonUtil.ExtractBalancedObject(bodyStr, "arguments");
                    if (args == null || args.IndexOf('"') < 0)
                    {
                        WriteResponse(ns, 200, "application/json",
                            "{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"error\":{\"code\":-32602,"
                            + "\"message\":\"invalid params: arguments object missing\"}}", false);
                        return;
                    }
                    if (Commands.Count >= MaxCommandQueue)
                    {
                        WriteResponse(ns, 200, "application/json",
                            "{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"result\":{\"content\":[{\"type\":\"text\","
                            + "\"text\":\"{\\\"ok\\\":false,\\\"reason\\\":\\\"queue full\\\"}\"}]}}", false);
                        return;
                    }
                    // 真实回执：注入负数 seq，先注册等待器再入队；主线程 Ack 唤醒（最长等 5s）。
                    int seq = --_mcpSeq;
                    string argsSeq = InjectCmdSeq(args, seq);
                    AckWaiter waiter = RegisterAckWaiter(seq);
                    Commands.Enqueue(argsSeq);
                    string ackText;
                    if (waiter.Ev.Wait(5000))
                    {
                        ackText = "{\"ok\":" + (waiter.Ok ? "true" : "false")
                            + ",\"reason\":\"" + JsonUtil.Escape(waiter.Reason) + "\"}";
                    }
                    else
                    {
                        RemoveAckWaiter(seq); // 超时摘除（命令仍在队列，稍后结果只在网页 ack 可见）
                        ackText = "{\"ok\":false,\"reason\":\"ack timeout: 已入队，主线程 5 秒内未执行（游戏暂停或卡顿）——结果稍后可在快照 acks 数组按 seq=" + seq + " 对账\"}";
                    }
                    WriteResponse(ns, 200, "application/json",
                        "{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"result\":{\"content\":[{\"type\":\"text\","
                        + "\"text\":" + JsonUtil.Escape(ackText) + "}]}}", false);
                    return;
                }
                WriteResponse(ns, 200, "application/json",
                    "{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"error\":{\"code\":-32601,\"message\":\"unknown tool\"}}", false);
                return;
            }

            WriteResponse(ns, 200, "application/json",
                "{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"error\":{\"code\":-32601,\"message\":\"method not found\"}}", false);
        }

        // JSON 字段解析已统一走 JsonUtil（ExtractRawValue/ExtractBalancedObject/IndexOfKey——
        // 此前本类自维护一份，与 WorldComp/EventSemantics 的实现漂移风险，2026-11-26 对抗审查合并）。

        /// <summary>读嵌入的 splash.css / splash.js（按后缀匹配清单名）。</summary>
        private static byte[] LoadEmbeddedAsset(string file)
        {
            try
            {
                var asm = typeof(DirectorServer).Assembly;
                string suffix = file.EndsWith(".css", StringComparison.OrdinalIgnoreCase) ? ".css" : ".js";
                foreach (string name in asm.GetManifestResourceNames())
                {
                    if (name.EndsWith("DirectorConsole.html", StringComparison.OrdinalIgnoreCase)) continue;
                    if (name.EndsWith("splash" + suffix, StringComparison.OrdinalIgnoreCase))
                    {
                        using (Stream s = asm.GetManifestResourceStream(name))
                        using (var ms = new MemoryStream())
                        {
                            s.CopyTo(ms);
                            return ms.ToArray();
                        }
                    }
                }
            }
            catch { }
            return null;
        }
    }
}

