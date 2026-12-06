using System;
using System.Collections.Generic;
using Verse;

namespace RimTalkWatcher
{
    /// <summary>
    /// 导演台·AI 交接记录（交接流程透明化）：
    /// 每次 AI 请求记一条——何时/哪个通道/导演提交了什么材料（完整 user message）/词条命中/AI 回了什么。
    /// 内存环形 30 条（会话内追踪，不入存档——它是策展过程日志不是事实底账）。
    /// 网页台「交接」页 GET /api/handoff 消费；词条命中以按钮呈现：看解释/改写归档一步到位。
    /// </summary>
    public static class HandoffTrace
    {
        public class Entry
        {
            public string Time;        // 本机时间 HH:mm:ss
            public long RealMs;        // 登记时刻现实时间（Unix 毫秒 UTC；第 14 轮：时间线相对时间用）
            public string Channel;     // 事件评论/战斗解说/环境闲聊/对话/常识结算
            public string Title;       // 事件类型/标题
            public string Desc;        // 事件描述
            public string UserMsg;     // 导演提交给 AI 的完整 user message（组装后的最终稿）
            public int SysLen;         // system prompt 长度（人格/纪律为大头，正文不重复展示）
            public List<string> Codex; // 命中的词条解释原文（按钮候选）
            public List<string> Triggers; // 命中触发词（与 Codex 一一对应；AI 回复内翻译式高亮用）
            public List<DirectorCurator.RecalledItem> Recalls; // 注入溯源：这次装填了哪些旧事断言（text+score+policy）
            public string Reply;       // AI 回复（CleanComment 后；进行中/失败为 null）
            public string Status;      // 进行中/已回复/失败/超时未回复/未发出（…）
            public bool Mine;          // 玩家字幕发出去的信（网页「我发的」筛选 + 橙色标记）
            public string Route;       // 发送通道：桥接/自直连/未发出（追溯「我的话到底送没送出去」）
        }

        private static readonly List<Entry> _entries = new List<Entry>();
        private const int Max = 30;

        public static Entry Begin(string channel, string title, string desc, string userMsg, int sysLen, List<string> codex)
        {
            return Begin(channel, title, desc, userMsg, sysLen, codex, null);
        }

        public static Entry Begin(string channel, string title, string desc, string userMsg, int sysLen,
            List<string> codex, List<string> triggers)
        {
            var e = new Entry();
            try { e.Time = DateTime.Now.ToString("HH:mm:ss"); } catch { e.Time = ""; }
            try { e.RealMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); } catch { e.RealMs = 0; }
            e.Channel = channel ?? "";
            e.Title = title ?? "";
            e.Desc = desc ?? "";
            e.UserMsg = userMsg ?? "";
            e.SysLen = sysLen;
            e.Codex = codex ?? new List<string>();
            e.Triggers = triggers ?? new List<string>();
            e.Status = "进行中";
            _entries.Add(e);
            while (_entries.Count > Max) _entries.RemoveAt(0);
            return e;
        }

        /// <summary>玩家字幕发信：先留卡再走桥/自直连，被忙/冷却拦下也留「未发出」卡。
        /// 网页据此追溯「我发的信到底有没有交给 AI、AI 回没回」。userMsg 可空（拦下时还没组装）。</summary>
        public static Entry BeginPlayer(string channelName, string inputText, string userMsg, int sysLen, string status)
        {
            string title = string.IsNullOrEmpty(channelName) ? "对话" : "与" + channelName + "对话";
            Entry e = Begin("对话", title, inputText, userMsg, sysLen, null);
            e.Mine = true;
            if (!string.IsNullOrEmpty(status)) e.Status = status;
            return e;
        }

        public static void Complete(Entry e, string reply, string status)
        {
            if (e == null) return;
            e.Reply = reply;
            // v0.6.36：状态默认语义——「已回复」只属于玩家私聊（Mine）且 AI 真回了话；
            // 其他通道说出口了叫「已播报」。显式传入 status 的调用点（未发出/超时/归档）不受影响。
            e.Status = status ?? (string.IsNullOrEmpty(reply)
                ? (e.Mine ? "无回复" : "无输出")
                : (e.Mine ? "已回复" : "已播报"));
        }

        public static List<Entry> Recent(int count)
        {
            List<Entry> result = new List<Entry>();
            for (int i = _entries.Count - 1; i >= 0 && result.Count < count; i--) result.Add(_entries[i]);
            return result;
        }

        /// <summary>JSON 数组（最新在前；字段名短省流）。</summary>
        public static string ToJson(int count)
        {
            var sb = new System.Text.StringBuilder(4096);
            sb.Append("[");
            List<Entry> list = Recent(count);
            bool first = true;
            foreach (Entry e in list)
            {
                if (!first) sb.Append(",");
                first = false;
                sb.Append("{\"t\":\"").Append(JsonUtil.Escape(e.Time))
                   .Append("\",\"r\":").Append(e.RealMs)
                   .Append(",\"ch\":\"").Append(JsonUtil.Escape(e.Channel))
                   .Append("\",\"ti\":\"").Append(JsonUtil.Escape(e.Title))
                   .Append("\",\"de\":\"").Append(JsonUtil.Escape(e.Desc))
                   .Append("\",\"um\":\"").Append(JsonUtil.Escape(e.UserMsg))
                   .Append("\",\"sl\":").Append(e.SysLen)
                   .Append(",\"st\":\"").Append(JsonUtil.Escape(e.Status))
                   .Append("\",\"rp\":\"").Append(JsonUtil.Escape(e.Reply)).Append("\"")
                   .Append(",\"me\":").Append(e.Mine ? 1 : 0)
                   .Append(",\"rt\":\"").Append(JsonUtil.Escape(e.Route ?? "")).Append("\"");
                if (e.Codex != null)
                {
                    sb.Append(",\"ck\":[");
                    if (e.Triggers != null)
                        for (int i = 0; i < e.Triggers.Count; i++)
                            sb.Append(i > 0 ? "," : "").Append("\"").Append(JsonUtil.Escape(e.Triggers[i])).Append("\"");
                    sb.Append("],\"cx\":[");
                    for (int i = 0; i < e.Codex.Count; i++)
                        sb.Append(i > 0 ? "," : "").Append("\"").Append(JsonUtil.Escape(e.Codex[i])).Append("\"");
                    sb.Append("]");
                }
                else
                {
                    sb.Append(",\"ck\":[],\"cx\":[]");
                }
                if (e.Recalls != null && e.Recalls.Count > 0)
                {
                    sb.Append(",\"rc\":[");
                    for (int i = 0; i < e.Recalls.Count; i++)
                    {
                        if (i > 0) sb.Append(",");
                        DirectorCurator.RecalledItem r = e.Recalls[i];
                        sb.Append("{\"x\":\"").Append(JsonUtil.Escape(r.Text))
                           .Append("\",\"s\":").Append(r.Score.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture))
                           .Append(",\"p\":\"").Append(r.Policy ?? "").Append("\"}");
                    }
                    sb.Append("]");
                }
                sb.Append("}");
            }
            sb.Append("]");
            return sb.ToString();
        }
    }
}
