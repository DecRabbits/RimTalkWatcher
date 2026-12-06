using System;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace RimTalkWatcher.Tts
{
    /// <summary>
    /// 云端 TTS 客户端（阿里云百炼 CosyVoice / MaaS 端点，同步阻塞式，仅后台线程调用）。
    /// - POST {endpoint}/services/audio/tts/SpeechSynthesizer，input.voice=复刻音色 ID；
    /// - 响应 output.audio.url 指向合成音频，二次下载取回字节；
    /// - 克隆音色不支持情感指令：[情绪] 由 TtsManager 折算成 volume（0~100），语速恒定 1.0
    ///   （实测克隆音色对 rate 敏感，加速会漂移声线，2026-11-09 试听定稿）；
    /// - 端点/Key/音色 ID 全部来自本地 Mod 设置（Scribe 存游戏 Config），绝不写进分发文件。
    /// </summary>
    public static class CloudTtsClient
    {
        const string Model = "cosyvoice-v3-flash";
        const int DefaultTimeoutMs = 20000;

        // 复刻音色绑定 target_model（创建时的模型），合成必须用同一模型。
        // 从音色 ID 前缀自动识别，用户在设置里换音色 ID 即可切换模型，无需另配。
        static readonly string[] KnownModels =
        {
            "cosyvoice-v3.5-plus", "cosyvoice-v3.5-flash",
            "cosyvoice-v3-plus", "cosyvoice-v3-flash", "cosyvoice-v2"
        };

        // 响应里音频直链：output.audio.url（v3 结构）
        static readonly Regex AudioUrlRegex = new Regex(
            "\"url\"\\s*:\\s*\"([^\"\\\\]+)\"", RegexOptions.Compiled);

        static CloudTtsClient()
        {
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            }
            catch { /* 老框架无 Tls12 枚举时忽略 */ }
        }

        /// <summary>云端引擎是否已配置完整（开关 + 端点 + Key + 音色 ID）。</summary>
        public static bool IsConfigured(RimTalkWatcherSettings s)
        {
            return s != null && s.cloudTtsEnabled
                && !string.IsNullOrEmpty(s.cloudEndpoint)
                && !string.IsNullOrEmpty(s.CloudApiKeyGet())
                && !string.IsNullOrEmpty(s.cloudVoiceId);
        }

        /// <summary>
        /// 合成一段文本，返回音频字节（mp3）。
        /// volumePercent：0~100，服务端绝对音量（默认约 50）。
        /// 安全边界：端点必须是 https —— API Key 走 Bearer 头，明文 http 会裸奔（抛异常→自动回退 edge-tts）。
        /// </summary>
        public static byte[] Synthesize(string text, string endpoint, string apiKey, string voiceId, int volumePercent)
        {
            if (string.IsNullOrEmpty(text)) throw new ArgumentException("empty text");
            string trimmed = (endpoint ?? "").Trim();
            if (!trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                throw new Exception("云端端点必须以 https:// 开头（API Key 明文传输拒绝）: " + Truncate(trimmed, 60));
            string base_ = trimmed.TrimEnd('/');
            if (!base_.EndsWith("/api/v1", StringComparison.Ordinal))
                base_ += "/api/v1"; // 允许用户填裸 workspace 域名

            string payload = "{\"model\":\"" + ResolveModel(voiceId) + "\",\"input\":{"
                + "\"text\":\"" + JsonUtil.Escape(text) + "\""
                + ",\"voice\":\"" + JsonUtil.Escape(voiceId) + "\""
                + ",\"format\":\"mp3\""
                + ",\"volume\":" + Clamp(volumePercent, 0, 100)
                + "}}";

            byte[] body = Encoding.UTF8.GetBytes(payload);
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(base_ + "/services/audio/tts/SpeechSynthesizer");
            req.Method = "POST";
            req.ContentType = "application/json; charset=utf-8";
            req.ContentLength = body.Length;
            req.Timeout = DefaultTimeoutMs;
            req.ReadWriteTimeout = DefaultTimeoutMs;
            req.Headers.Set("Authorization", "Bearer " + apiKey);

            using (Stream rs = req.GetRequestStream())
                rs.Write(body, 0, body.Length);

            string respBody;
            try
            {
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    respBody = sr.ReadToEnd();
            }
            catch (WebException we)
            {
                string detail = "";
                try
                {
                    using (StreamReader sr = new StreamReader(we.Response.GetResponseStream(), Encoding.UTF8))
                        detail = sr.ReadToEnd();
                }
                catch { /* 忽略 */ }
                throw new Exception("HTTP " + we.Message + " " + Truncate(detail, 200));
            }

            Match m = AudioUrlRegex.Match(respBody);
            if (!m.Success) throw new Exception("响应无 audio url: " + Truncate(respBody, 200));
            return Download(m.Groups[1].Value);
        }

        // 音频下载上限：正常合成音频只有几百 KB，超限视为异常响应
        const long MaxAudioBytes = 20 * 1024 * 1024;

        static byte[] Download(string url)
        {
            // 响应里的音频直链也强制 https：服务端若给 http 链接则升级为 https（MaaS CDN 均支持）
            if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                url = "https://" + url.Substring(7);
            if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                throw new Exception("音频直链非 http(s): " + Truncate(url, 60));

            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "GET";
            req.Timeout = DefaultTimeoutMs;
            req.ReadWriteTimeout = DefaultTimeoutMs;
            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            using (MemoryStream ms = new MemoryStream())
            {
                using (Stream s = resp.GetResponseStream())
                {
                    byte[] buf = new byte[8192];
                    int n;
                    while ((n = s.Read(buf, 0, buf.Length)) > 0)
                    {
                        if (ms.Length + n > MaxAudioBytes)
                            throw new Exception("音频响应超过 20MB 上限，已中止下载");
                        ms.Write(buf, 0, n);
                    }
                }
                return ms.ToArray();
            }
        }

        static int Clamp(int v, int lo, int hi) { return v < lo ? lo : (v > hi ? hi : v); }

        /// <summary>从复刻音色 ID 前缀识别绑定模型；认不出时回退默认 v3-flash。</summary>
        static string ResolveModel(string voiceId)
        {
            if (!string.IsNullOrEmpty(voiceId))
                foreach (string m in KnownModels)
                    if (voiceId.StartsWith(m + "-", StringComparison.Ordinal))
                        return m;
            return Model;
        }

        static string Truncate(string s, int n)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Length <= n ? s : s.Substring(0, n);
        }
    }
}
