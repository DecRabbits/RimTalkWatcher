using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace RimTalkWatcher.Tts
{
    /// <summary>
    /// 朗读文本的极简标记协议解析器。
    /// 大模型输出格式（prompt 约定，见 NarratorHelper）：
    ///   [开心]/[生气]/[悲伤]/[低语]/[惊讶] —— 句级情绪（映射为语速/音量，不动 pitch 保自然度）
    ///   [停顿] 或 [停顿0.8] —— 停顿秒数（默认 0.4s）
    ///   不认识的标签一律剥掉，绝不念出来。
    /// 标签只给 TTS 消费；玩家看到的字幕/消息永远是 StripTags 后的干净文本。
    /// </summary>
    public static class TtsTextParser
    {
        public class Segment
        {
            public string Text;      // 净文本段
            public string Rate;      // prosody rate，如 "+8%"
            public string Volume;    // prosody volume，如 "+15%"
            public int PauseMsAfter; // 段后停顿毫秒
        }

        // 情绪 → (相对语速增量, 音量)。E 档定稿（2026-11-09 试听拍板）：
        //   - 情绪段一律不加速（+8%~+15% 的加速听感像播报不像交谈，已废弃）；
        //   - 语速只降不升：悲伤/低语略放慢，其余保持基准；
        //   - 情绪的主要载体=音量 + 文本语气词（哇/哈哈/唉……，由 prompt 注入要求大模型书写）。
        static readonly Dictionary<string, string[]> Emotion = new Dictionary<string, string[]>
        {
            { "开心", new[] { "+0%",  "+10%" } },
            { "生气", new[] { "+0%",  "+15%" } },
            { "悲伤", new[] { "-8%",  "-12%" } },
            { "低语", new[] { "-4%",  "-40%" } },
            { "惊讶", new[] { "+0%",  "+15%" } },
        };

        static readonly Regex TagRegex = new Regex(@"(\[[^\[\]]{1,16}\])", RegexOptions.Compiled);

        // 云端（CosyVoice 克隆音色）专用拟声词/叹词滤网：
        // 克隆音色念这类词会发怪腔（2026-11-09 试听反馈「拟声词怪」），合成前剥掉。
        // 词表保守起见只收叠字拟声与纯叹词，不碰「吧/呢/哦/嘛」等正常语气助词。
        static readonly Regex CloudNoise = new Regex(
            "哎呀|哈{2,}|嘿{2,}|嘻嘻|呵呵|呜{2,}|哼{2,}|嗯{2,}|哇+|哇哦|欸+|诶+|咯|嘞|咕咕|汪汪|喵喵|噗",
            RegexOptions.Compiled);

        /// <summary>云端合成前清洗：剥拟声词/叹词，压平多余空白。</summary>
        public static string SanitizeCloud(string text)
        {
            if (string.IsNullOrEmpty(text)) return text ?? "";
            string t = CloudNoise.Replace(text, "");
            t = Regex.Replace(t, @"[ \t]{2,}", " ");
            t = Regex.Replace(t, @"^[，。、,. ]+|[，、, ]+$", "");
            return t.Trim();
        }

        /// <summary>剥掉所有 [xxx] 标签，得到可显示/可念的净文本。</summary>
        public static string StripTags(string text)
        {
            if (string.IsNullOrEmpty(text)) return text ?? "";
            return TagRegex.Replace(text, "").Trim();
        }

        /// <summary>把带标记文本切成合成段：每段携带情绪参数与段后停顿。</summary>
        public static List<Segment> Parse(string text)
        {
            var result = new List<Segment>();
            if (string.IsNullOrWhiteSpace(text)) return result;

            string rate = "+0%", volume = "+0%";
            var buf = new System.Text.StringBuilder();
            int pendingPause = 0;

            Action flush = delegate
            {
                string t = buf.ToString().Trim();
                buf.Length = 0;
                if (t.Length > 0)
                    result.Add(new Segment { Text = t, Rate = rate, Volume = volume, PauseMsAfter = pendingPause });
                pendingPause = 0;
            };

            foreach (string token in TagRegex.Split(text))
            {
                if (token.Length == 0) continue;

                if (token.Length >= 2 && token[0] == '[' && token[token.Length - 1] == ']')
                {
                    string tag = token.Substring(1, token.Length - 2).Trim();

                    string[] emo;
                    if (Emotion.TryGetValue(tag, out emo))
                    {
                        flush();
                        rate = emo[0];
                        volume = emo[1];
                        continue;
                    }

                    if (tag == "停顿" || tag.StartsWith("停顿", StringComparison.Ordinal))
                    {
                        double sec = 0.4;
                        string numPart = tag.Length > 2 ? tag.Substring(2).Trim() : "";
                        double parsed;
                        if (numPart.Length > 0 && double.TryParse(numPart, System.Globalization.NumberStyles.Float,
                                System.Globalization.CultureInfo.InvariantCulture, out parsed))
                            sec = parsed;
                        if (sec > 0.05)
                        {
                            flush();
                            pendingPause = (int)Math.Min(sec * 1000.0, 5000.0);
                        }
                        continue;
                    }

                    // 未知标签：静默剥掉
                    continue;
                }

                buf.Append(token);
            }
            flush();
            return result;
        }
    }
}
