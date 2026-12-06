namespace RimTalkWatcher.Tts
{
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

// edge-tts WebSocket 协议最小实现（C#，net48/net10 通用）
// 协议与 edge-tts 7.3.1 (python) 逐字对齐：
//   - WSS: speech.platform.bing.com/.../edge/v1 + Sec-MS-GEC(v2) + Sec-MS-GEC-Version 2-143.0.3650.75
//   - Sec-MS-GEC v2 = "cs64-sha256"（定制混淆 SHA256 + CS64 校验，移植自 edge_tts/drm.py）
//   - 握手头含 Edge 143 UA + Cookie muid；speech.config 与 ssml 消息格式同 python 版
// 为什么手工实现而不是 ClientWebSocket：
//   net48 的 ClientWebSocket 把 User-Agent 列为受限头（反射也绕不过），
//   且 net48 没有 WebSocket.CreateFromStream → 手工 TLS + HTTP Upgrade + 最小帧协议。
public static class EdgeTtsClient
{
    const string Host = "speech.platform.bing.com";
    const string WsPath = "/consumer/speech/synthesize/readaloud/edge/v1";
    const string TrustedToken = "6A5AA1D4EAFF4E9FB37E23D68491D6F4";
    const string GecVersion = "2-143.0.3650.75";
    const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/143.0.0.0 Safari/537.36 Edg/143.0.0.0";
    const string Origin = "chrome-extension://jdiccldimpdaibmpdkjnbmckianbfold";

    /// <summary>测试桥：暴露令牌算法做跨实现比对（合成走 Synthesize 即可，不须经此）。</summary>
    public static string DrmForTest(long unixOverride) { return Drm.GenerateSecMsGec(unixOverride); }

    /// <summary>合成一段文本，返回 mp3 字节。同步阻塞，只应在后台线程调用。</summary>
    public static byte[] Synthesize(string text, string voice, string rate, string volume, int timeoutMs)
    {
        string connectionId = Guid.NewGuid().ToString("N"); // uuid4 hex（无连字符，同 python connect_id）
        string query = WsPath
            + "?TrustedClientToken=" + TrustedToken
            + "&ConnectionId=" + connectionId
            + "&Sec-MS-GEC=" + Drm.GenerateSecMsGec()
            + "&Sec-MS-GEC-Version=" + GecVersion;

        using (TcpClient tcp = new TcpClient())
        {
            tcp.ReceiveTimeout = timeoutMs;
            tcp.SendTimeout = timeoutMs;
            tcp.Connect(Host, 443);
            using (SslStream ssl = new SslStream(tcp.GetStream(), false))
            {
                ssl.AuthenticateAsClient(Host);
                SimpleWs ws = new SimpleWs(ssl);
                Handshake(ssl, query);

                // speech.config（格式同 python：X-Timestamp 开头、JSON 后带 \r\n）
                string ts = DateToString();
                ws.SendText(
                    "X-Timestamp:" + ts + "\r\n" +
                    "Content-Type:application/json; charset=utf-8\r\n" +
                    "Path:speech.config\r\n\r\n" +
                    "{\"context\":{\"synthesis\":{\"audio\":{\"metadataoptions\":{" +
                    "\"sentenceBoundaryEnabled\":\"true\",\"wordBoundaryEnabled\":\"false\"}," +
                    "\"outputFormat\":\"audio-24khz-48kbitrate-mono-mp3\"}}}}\r\n");

                // ssml 请求（X-Timestamp 末尾加 Z 是微软自家 bug，python 版原样保留）
                string ssml =
                    "<speak version='1.0' xmlns='http://www.w3.org/2001/10/synthesis' xml:lang='en-US'>" +
                    "<voice name='" + XmlEscape(voice) + "'>" +
                    "<prosody pitch='+0Hz' rate='" + XmlEscape(rate) + "' volume='" + XmlEscape(volume) + "'>" +
                    XmlEscape(CleanText(text)) + "</prosody></voice></speak>";
                ws.SendText(
                    "X-RequestId:" + connectionId + "\r\n" +
                    "Content-Type:application/ssml+xml\r\n" +
                    "X-Timestamp:" + ts + "Z\r\n" +
                    "Path:ssml\r\n\r\n" +
                    ssml);

                MemoryStream audio = new MemoryStream();
                while (true)
                {
                    SimpleWs.Message msg = ws.Receive();
                    if (msg.Opcode == 8) break; // close
                    if (msg.Opcode == 1)
                    {
                        string t = Encoding.UTF8.GetString(msg.Data);
                        if (t.Contains("Path:turn.end")) break;
                    }
                    else if (msg.Opcode == 2)
                    {
                        // 边界帧结构：[2字节大端头长][ASCII头文本][音频负载]
                        byte[] raw = msg.Data;
                        if (raw.Length > 2)
                        {
                            int headLen = (raw[0] << 8) | raw[1];
                            if (raw.Length > headLen + 2)
                            {
                                string header = Encoding.ASCII.GetString(raw, 2, headLen);
                                if (header.Contains("Path:audio"))
                                    audio.Write(raw, headLen + 2, raw.Length - headLen - 2);
                            }
                        }
                    }
                }

                byte[] data = audio.ToArray();
                if (data.Length == 0)
                    throw new IOException("edge-tts 返回空音频");
                return data;
            }
        }
    }

    // ── HTTP Upgrade 握手（全头可控，对齐 python WSS_HEADERS + BASE_HEADERS + muid Cookie）──
    static void Handshake(SslStream ssl, string query)
    {
        byte[] keyRaw = new byte[16];
        using (RandomNumberGenerator rng = RandomNumberGenerator.Create())
            rng.GetBytes(keyRaw);
        string wsKey = Convert.ToBase64String(keyRaw);

        byte[] muid = new byte[16];
        using (RandomNumberGenerator rng = RandomNumberGenerator.Create())
            rng.GetBytes(muid);
        StringBuilder muidHex = new StringBuilder(32);
        foreach (byte b in muid) muidHex.Append(b.ToString("x2", CultureInfo.InvariantCulture));

        string req =
            "GET " + query + " HTTP/1.1\r\n" +
            "Host: " + Host + "\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            "Sec-WebSocket-Key: " + wsKey + "\r\n" +
            "Sec-WebSocket-Version: 13\r\n" +
            "Pragma: no-cache\r\n" +
            "Cache-Control: no-cache\r\n" +
            "Origin: " + Origin + "\r\n" +
            "Accept-Language: en-US,en;q=0.9\r\n" +
            "Cookie: muid=" + muidHex + ";\r\n" +
            "User-Agent: " + UserAgent + "\r\n" +
            "\r\n";
        byte[] reqBytes = Encoding.ASCII.GetBytes(req);
        ssl.Write(reqBytes, 0, reqBytes.Length);
        ssl.Flush();

        StringBuilder head = new StringBuilder();
        while (true)
        {
            int b = ssl.ReadByte();
            if (b < 0) throw new IOException("edge-tts 握手：连接被关闭");
            head.Append((char)b);
            string h = head.ToString();
            if (h.EndsWith("\r\n\r\n", StringComparison.Ordinal)) break;
            if (h.Length > 8192) throw new IOException("edge-tts 握手：响应头异常");
        }

        string response = head.ToString();
        if (!response.Contains(" 101 "))
            throw new IOException("edge-tts 握手失败: " + response.Split('\n')[0].Trim());
    }

    // JS 风格时间串："ddd MMM dd yyyy HH:mm:ss GMT+0000 (Coordinated Universal Time)"
    static string DateToString()
    {
        return DateTime.UtcNow.ToString(
            "ddd MMM dd yyyy HH:mm:ss 'GMT+0000 (Coordinated Universal Time)'", CultureInfo.InvariantCulture);
    }

    // 服务端不兼容字符：0-8 / 11-12 / 14-31 → 空格（同 python remove_incompatible_characters）
    static string CleanText(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        char[] chars = s.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            int c = chars[i];
            if ((c >= 0 && c <= 8) || (c >= 11 && c <= 12) || (c >= 14 && c <= 31))
                chars[i] = ' ';
        }
        return new string(chars);
    }

    static string XmlEscape(string s)
    {
        return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
    }

    // ════════════════════════════════════════════════════════════════
    //  Sec-MS-GEC v2 令牌（机械移植自 edge-tts 7.3.1 drm.py）
    //  结构："<CS64 十六位HEX>-<定制 SHA256 六十四位HEX>"（大写）
    // ════════════════════════════════════════════════════════════════
    static class Drm
    {
        const uint Mask = 0xFFFFFFFFu;
        const long WinEpoch = 11644473600L;

        static readonly uint[] Sha256Initial = { 0x6A09E667, 0xBB67AE85, 0x3C6EF372, 0xA54FF53A, 0x510E527F, 0x9B05688C, 0x1F83D9AB, 0x5BE0CD19 };
        static readonly uint[] Sha256State = { 0xFD9FBEA2, 0x91243CE7, 0xBE499094, 0xCD2E1E0A, 0x6C006F49, 0x04BD35AB, 0xFEB0A7E4, 0x03EFFBD2 };
        static readonly uint[] Sha256Schedule = { 0xEB24BF9E, 0x1558691F, 0xA0C09EE2, 0x0CFA32BA, 0xA622EE8C, 0xD1DD9491, 0xC0DD25A0, 0xF9E70AB6, 0xF0C31573, 0x7058CE4E, 0x7188E606, 0x00E5AB33, 0xD258B060, 0x72766564 };
        static readonly uint[] Sha256RoundConstants = { 0x428A2F98, 0x71374491, 0xB5C0FBCF, 0xE9B5DBA5, 0x3956C25B, 0x59F111F1, 0x923F82A4, 0xAB1C5ED5, 0xD807AA98, 0x12835B01, 0x243185BE, 0x550C7DC3, 0x72BE5D74, 0x80DEB1FE, 0x9BDC06A7, 0xC19BF174, 0xE49B69C1, 0xEFBE4786, 0x0FC19DC6, 0x240CA1CC, 0x2DE92C6F, 0x4A7484AA, 0x5CB0A9DC, 0x76F988DA, 0x983E5152, 0xA831C66D, 0xB00327C8, 0xBF597FC7, 0xC6E00BF3, 0xD5A79147, 0x06CA6351, 0x14292967, 0x27B70A85, 0x2E1B2138, 0x4D2C6DFC, 0x53380D13, 0x650A7354, 0x766A0ABB, 0x81C2C92E, 0x92722C85, 0xA2BFE8A1, 0xA81A664B, 0xC24B8B70, 0xC76C51A3, 0xD192E819, 0xD6990624, 0xF40E3585, 0x106AA070, 0x19A4C116, 0x1E376C08, 0x2748774C, 0x34B0BCB5, 0x391C0CB3, 0x4ED8AA4A, 0x5B9CCA4F, 0x682E6FF3, 0x748F82EE, 0x78A5636F, 0x84C87814, 0x8CC70208, 0x90BEFFFA, 0xA4506CEB, 0xBEF9A3F7, 0xC67178F2 };
        const uint Sha256Adjustment = 0xC9DC06A7;
        static uint BlockConstant(int i) { return i == 14 ? Sha256Adjustment : Sha256RoundConstants[i]; }
        const uint Sigma0Adjustment = 0x059C0B80;
        const uint Sigma1Adjustment = 0x000B92C0;

        // ── CS64 常量 ──
        static readonly uint[] Cs64CoefA = { 0xE82E91B1, 0x44DE24C6, 0x3BEB65BC, 0xC89C5933, 0x8D1EC211, 0x314EF5D5, 0xE92491B1, 0xF0A5B9D5, 0x06064CF3, 0xDA79FA60, 0xBED20560, 0x89F9C9F8, 0x35FA38C6, 0xCB49E3C6 };
        static readonly uint[] Cs64CoefB = { 0xB32700D0, 0x88DFF51D, 0x29514038, 0xB328CBDF, 0xD405B4D5, 0x26E55F3C, 0x607801C6, 0x82B2C1FB, 0xFA51A3DA, 0x207CC464, 0x3C3C74F3, 0xD2D14B61, 0xBB04A2C1, 0xC5626167 };
        const uint Cs64Factor = 0x82893933;
        const uint Cs64Adjustment0 = 0xF2F90B1A;
        const uint Cs64Adjustment1 = 0x0B1A0000;

        static uint Rol16(uint v) { return (v << 16) | (v >> 16); }

        // python 的截断 sigma：旋转组合只截断一次（等价于 uint 环绕 + 末次掩码）
        static uint Sigma0Std(uint v) { return (v >> 7) ^ (v << 25) ^ (v >> 18) ^ (v << 14) ^ (v >> 3); }
        static uint Sigma1Std(uint v) { return (v >> 17) ^ (v << 15) ^ (v >> 19) ^ (v << 13) ^ (v >> 10); }

        // 标准扩展（first_word 起，无调整项）
        static void ExpandSchedule(List<uint> words, int firstWord)
        {
            for (int index = firstWord; index < 64; index++)
            {
                uint x = words[index - 2], y = words[index - 15];
                uint s1 = (x >> 17) ^ (x << 15) ^ (x >> 19) ^ (x << 13) ^ (x >> 10);
                uint s0 = (y >> 7) ^ (y << 25) ^ (y >> 18) ^ (y << 14) ^ (y >> 3);
                words.Add(s1 + words[index - 7] + s0 + words[index - 16]);
            }
        }

        // python _sha256_rounds 逐句对齐移植。
        // aligned 公式在 firstRound=0 时为 0 → 全部 64 轮走角色轮转展开版；
        // firstRound=14 时 aligned=16 → 前 2 轮走「移位赋值」版，16..63 走展开版。
        static uint[] Rounds(uint[] state, List<uint> words, int firstRound, bool useBlockConstants)
        {
            uint[] R = new uint[8];
            Array.Copy(state, R, 8);

            int aligned = Math.Min(64, ((firstRound + 7) / 8) * 8);

            // ── 移位赋值轮（python 标准循环体，同步赋值语义）──
            // a,b,c,d,e,f,g,h = t1+t2, a, b, c, d+t1, e, f, g
            for (int i = firstRound; i < aligned; i++)
            {
                uint k = useBlockConstants ? BlockConstant(i) : Sha256RoundConstants[i];
                uint t1 = R[7] + (Rotr(R[4], 6) ^ Rotr(R[4], 11) ^ Rotr(R[4], 25))
                        + (R[6] ^ (R[4] & (R[5] ^ R[6]))) + k + words[i];
                uint t2 = (Rotr(R[0], 2) ^ Rotr(R[0], 13) ^ Rotr(R[0], 22))
                        + ((R[0] & R[1]) | (R[2] & (R[0] | R[1])));
                uint na = t1 + t2, nb = R[0], nc = R[1], nd = R[2], ne = R[3] + t1, nf = R[4], ng = R[5], nh = R[6];
                R[0] = na; R[1] = nb; R[2] = nc; R[3] = nd; R[4] = ne; R[5] = nf; R[6] = ng; R[7] = nh;
            }

            // ── 角色轮转展开轮（每 8 轮一组，每轮只更新 d 角色与 h 角色两个寄存器）──
            for (int i = aligned; i < 64; i += 8)
            {
                for (int j = 0; j < 8; j++)
                {
                    int idx = i + j;
                    uint k = useBlockConstants ? BlockConstant(idx) : Sha256RoundConstants[idx];
                    int er = (4 - j + 8) % 8;  // e 角色
                    int hr = (7 - j + 8) % 8;  // h 角色
                    int fr = (5 - j + 8) % 8;  // f 角色
                    int gr = (6 - j + 8) % 8;  // g 角色
                    int ar = (0 - j + 8) % 8;  // a 角色
                    int br = (1 - j + 8) % 8;  // b 角色
                    int cr = (2 - j + 8) % 8;  // c 角色
                    int dr = (3 - j + 8) % 8;  // d 角色
                    uint t1 = R[hr] + (Rotr(R[er], 6) ^ Rotr(R[er], 11) ^ Rotr(R[er], 25))
                            + (R[gr] ^ (R[er] & (R[fr] ^ R[gr]))) + k + words[idx];
                    uint t2 = (Rotr(R[ar], 2) ^ Rotr(R[ar], 13) ^ Rotr(R[ar], 22))
                            + ((R[ar] & R[br]) | (R[cr] & (R[ar] | R[br])));
                    R[dr] += t1;
                    R[hr] = t1 + t2;
                }
            }
            return R;
        }

        static uint Rotr(uint v, int n) { return (v >> n) | (v << (32 - n)); }

        // python _sha256_init(data[:7])：前 7 字节盐派生初始状态
        static uint[] Sha256Init(byte[] salt)
        {
            List<uint> words = new List<uint>(64);
            for (int i = 0; i < 14; i++) words.Add(0u);
            words.Add((uint)((salt[0] << 16) | (salt[1] << 8) | salt[2]));   // data[:3] big-endian
            words.Add((uint)((salt[3] << 24) | (salt[4] << 16) | (salt[5] << 8) | salt[6])); // data[3:7]

            for (int index = 16; index < 30; index++)
            {
                uint value = Sha256Schedule[index - 16];
                if (index - 2 >= 14)
                    value += (index == 16)
                        ? (Sigma1Std(words[index - 2]) ^ Sigma1Adjustment)
                        : Sigma1Std(words[index - 2]);
                if (index - 7 >= 14)
                    value += words[index - 7];
                if (index - 15 >= 14)
                    value += (index == 29)
                        ? (Sigma0Std(words[index - 15]) ^ Sigma0Adjustment)
                        : Sigma0Std(words[index - 15]);
                words.Add(value);
            }
            words.Add(Sigma1Std(words[28]) + words[23] + Sigma0Std(words[15]) + words[14]
                      + Sha256Adjustment - Sha256RoundConstants[14]);
            ExpandSchedule(words, 31);

            uint[] working = Rounds(Sha256State, words, 14, true);
            uint[] result = new uint[8];
            for (int i = 0; i < 8; i++) result[i] = Sha256Initial[i] + working[i];
            return result;
        }

        // python _sha256_digest(data)：msg=data[7:]，盐经 init 吸收
        static byte[] Sha256Digest(byte[] data)
        {
            int mLen = data.Length - 7;
            long length = 57L + data.Length;
            int zeros = (int)(((55L - length) % 64 + 64) % 64);
            int paddedLen = mLen + 1 + zeros + 8;
            byte[] padded = new byte[paddedLen];
            Array.Copy(data, 7, padded, 0, mLen);
            padded[mLen] = 0x80;
            long bits = length * 8;
            for (int i = 0; i < 8; i++)
                padded[mLen + 1 + zeros + i] = (byte)(bits >> (8 * (7 - i)));

            uint[] state = Sha256Init(data);
            for (int off = 0; off < paddedLen; off += 64)
            {
                List<uint> words = new List<uint>(64);
                for (int i = 0; i < 16; i++)
                    words.Add((uint)((padded[off + 4 * i] << 24) | (padded[off + 4 * i + 1] << 16)
                                   | (padded[off + 4 * i + 2] << 8) | padded[off + 4 * i + 3]));
                ExpandSchedule(words, 16);
                uint[] working = Rounds(state, words, 0, false);
                for (int i = 0; i < 8; i++) state[i] += working[i];
            }

            byte[] outp = new byte[32];
            for (int i = 0; i < 8; i++)
            {
                outp[4 * i] = (byte)(state[i] >> 24);
                outp[4 * i + 1] = (byte)(state[i] >> 16);
                outp[4 * i + 2] = (byte)(state[i] >> 8);
                outp[4 * i + 3] = (byte)state[i];
            }
            return outp;
        }

        static uint[] WordsLe4Even(byte[] data)
        {
            int paddedLen = (data.Length + 3) / 4 * 4;
            byte[] padded = new byte[paddedLen];
            Array.Copy(data, padded, data.Length);
            List<uint> words = new List<uint>(paddedLen / 4 + 1);
            for (int i = 0; i < paddedLen / 4; i++)
                words.Add((uint)(padded[4 * i] | (padded[4 * i + 1] << 8) | (padded[4 * i + 2] << 16) | (padded[4 * i + 3] << 24)));
            if (words.Count % 2 != 0) words.Add(0);
            return words.ToArray();
        }

        // python _cs64_digest
        static void Cs64Digest(byte[] data, byte[] digest, out uint swapLastXorState, out uint swapAccXorAcc)
        {
            uint keyA = digest[0] | (uint)(digest[1] << 8) | (uint)(digest[2] << 16) | (uint)(digest[3] << 24);
            uint keyB = digest[4] | (uint)(digest[5] << 8) | (uint)(digest[6] << 16) | (uint)(digest[7] << 24);
            keyA |= 1; keyB |= 1;
            uint factA = keyA * Cs64Factor, factB = keyB * Cs64Factor;

            List<uint> terms = new List<uint>();
            List<uint> offsets = new List<uint>();
            for (int i = 0; i < 14; i++)
            {
                terms.Add(Cs64CoefA[i] * (i % 2 == 0 ? factA : factB));
                offsets.Add(Cs64CoefB[i]);
            }

            // python 传入 b"\x00" + data（前导零字节参与 LE 分词）
            byte[] prefixed = new byte[data.Length + 1];
            prefixed[0] = 0;
            Array.Copy(data, 0, prefixed, 1, data.Length);
            uint[] words = WordsLe4Even(prefixed);
            for (int index = 0; index < words.Length; index++)
            {
                uint word = words[index];
                uint term = word * (index % 2 == 0 ? keyA : keyB);
                uint offset = Rol16(word) * (index % 2 == 0 ? 0xEF0569FBu : 0xC31713DBu);
                if (index == 0)
                {
                    term += Cs64Adjustment0 * factA;
                    offset += Cs64Adjustment1;
                }
                terms.Add(term);
                offsets.Add(offset);
            }

            uint swapAcc = 0, swapLast = 0, state = 0, acc = 0;
            for (int index = 0; index < terms.Count; index += 2)
            {
                uint x = terms[index], y = terms[index + 1];
                uint t = Rol16(offsets[index] + x);
                uint q = t * 0x76F50F34u;
                swapAcc += Rol16(q) * 0xC3EFEA97u + q;
                t = Rol16(offsets[index + 1] + y);
                q = t * 0x1881CE3Cu;
                swapLast = Rol16(q) * 0x35BD1EC9u + q;
                swapAcc += swapLast;

                state = state * keyA + x;
                state = Rol16(state) * 0xCF98B111u;
                state = Rol16(state) * 0x87085B9Fu;
                state = Rol16(state) * 0x12CEB96Du;
                state = Rol16(state) * 0x257E1D83u;
                acc += state;
                t = state * keyB + y;
                t = Rol16(t) * 0xA27416F5u;
                t = Rol16(t) * 0xD38396FFu;
                state = Rol16(Rol16(t) * 0x7C932B89u) * 0xBFA49F69u;
                acc += state;
            }
            swapLastXorState = swapLast ^ state;
            swapAccXorAcc = swapAcc ^ acc;
        }

        // python _token_hash → "<cs64hex16>-<sha256hex64>"（大写）
        static string TokenHash(byte[] data)
        {
            byte[] digest = Sha256Digest(data);
            Cs64Digest(data, digest, out uint swapLastXorState, out uint swapAccXorAcc);
            byte[] cs64 = new byte[8];
            cs64[0] = (byte)swapLastXorState; cs64[1] = (byte)(swapLastXorState >> 8);
            cs64[2] = (byte)(swapLastXorState >> 16); cs64[3] = (byte)(swapLastXorState >> 24);
            cs64[4] = (byte)swapAccXorAcc; cs64[5] = (byte)(swapAccXorAcc >> 8);
            cs64[6] = (byte)(swapAccXorAcc >> 16); cs64[7] = (byte)(swapAccXorAcc >> 24);

            StringBuilder sb = new StringBuilder(81);
            foreach (byte b in cs64) sb.Append(b.ToString("X2", CultureInfo.InvariantCulture));
            sb.Append('-');
            foreach (byte b in digest) sb.Append(b.ToString("X2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        /// <summary>Sec-MS-GEC v2：时间对齐到 5 分钟，乘 1e7 后拼 TrustedToken 做双摘要。</summary>
        public static string GenerateSecMsGec(long? unixOverride = null)
        {
            long ticks = unixOverride ?? (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
            ticks += WinEpoch;
            ticks -= ticks % 300;
            string strToHash = (ticks * 10000000L).ToString(CultureInfo.InvariantCulture) + TrustedToken;
            return TokenHash(Encoding.ASCII.GetBytes(strToHash));
        }
    }

    /// <summary>最小 WebSocket 客户端（RFC 6455 子集）：文本/二进制收发、掩码、ping/pong、分片聚合。</summary>
    class SimpleWs
    {
        readonly Stream _s;
        readonly Random _rng = new Random();

        public class Message { public int Opcode; public byte[] Data; }

        public SimpleWs(Stream stream) { _s = stream; }

        public void SendText(string msg) { SendFrame(0x1, Encoding.UTF8.GetBytes(msg)); }

        void SendFrame(int opcode, byte[] payload)
        {
            byte[] mask = new byte[4];
            lock (_rng) _rng.NextBytes(mask);
            byte[] masked = new byte[payload.Length];
            for (int i = 0; i < payload.Length; i++)
                masked[i] = (byte)(payload[i] ^ mask[i & 3]);

            // 帧头
            WriteToStream(new[] { (byte)(0x80 | opcode) });
            int len = payload.Length;
            if (len < 126) WriteToStream(new[] { (byte)(0x80 | len) });
            else if (len <= 0xFFFF)
                WriteToStream(new[] { (byte)(0x80 | 126), (byte)(len >> 8), (byte)(len & 0xFF) });
            else
            {
                byte[] ext = new byte[8];
                long l = len;
                for (int i = 0; i < 8; i++) ext[i] = (byte)(l >> (8 * (7 - i)));
                WriteToStream(new byte[] { 0x80 | 127 });
                WriteToStream(ext);
            }
            WriteToStream(mask);
            WriteToStream(masked);
            _s.Flush();
        }

        void WriteToStream(byte[] b) { _s.Write(b, 0, b.Length); }

        public Message Receive()
        {
            int opcode = -1;
            List<byte> acc = new List<byte>();

            while (true)
            {
                int b0 = ReadByte();
                int b1 = ReadByte();
                int frameOp = b0 & 0x0F;
                bool fin = (b0 & 0x80) != 0;
                bool masked = (b1 & 0x80) != 0;
                long len = b1 & 0x7F;
                if (len == 126) len = (ReadByte() << 8) | ReadByte();
                else if (len == 127)
                {
                    len = 0;
                    for (int i = 0; i < 8; i++) len = (len << 8) | (long)ReadByte();
                }

                byte[] mask = null;
                if (masked)
                {
                    mask = new byte[4];
                    ReadExact(mask, 4);
                }

                byte[] payload = new byte[len];
                ReadExact(payload, (int)len);
                if (mask != null)
                    for (int i = 0; i < payload.Length; i++)
                        payload[i] ^= mask[i & 3];

                if (frameOp == 0x9) { SendFrame(0xA, payload); continue; } // ping → pong
                if (frameOp == 0xA) continue;                              // pong 忽略
                if (frameOp == 0x8) return new Message { Opcode = 8, Data = payload };

                if (frameOp != 0 && opcode == -1) opcode = frameOp;
                acc.AddRange(payload);
                if (fin) return new Message { Opcode = opcode, Data = acc.ToArray() };
            }
        }

        int ReadByte()
        {
            int b = _s.ReadByte();
            if (b < 0) throw new IOException("edge-tts 连接中断");
            return b;
        }

        void ReadExact(byte[] buf, int count)
        {
            int off = 0;
            while (off < count)
            {
                int n = _s.Read(buf, off, count - off);
                if (n <= 0) throw new IOException("edge-tts 连接中断");
                off += n;
            }
        }
    }
}
}
