using System;
using System.Collections.Generic;
using System.Text;

namespace RimTalkWatcher
{
    /// <summary>
    /// AI 导演·预算组装器（token 专项）：
    /// 原 BuildUserMessage 无差别堆料（态势+随机一瞥+全部背景+回望+警报+历史，
    /// 每次 600~900 token，一半与话题无关）。导演改为「核心+相关取材」：
    ///   核心（必带）：当前事件 + 简略态势（人口/武装/季节温度一行）
    ///   相关（按主题）：同主题故事线追溯 / 同主题涉事人一瞥 / 主题相关库存
    ///   背景（限额）：跨主题新鲜事件 ≤2 条 + 旧事回望 ≤1 条 + AI 自己的话 ≤3 条
    ///   警报快照：仅食物/衣物主题或无焦点时带（医疗战斗焦点下是陪跑料）
    /// 软预算 700 字符（≈400~500 token）：超出后按优先级砍背景段，核心永不砍。
    /// 全部字符串拼装，零反射零遍历（Pawn/库存读取由调用方按需传入）。
    /// </summary>
    public static class ContextDirector
    {
        private const int SoftBudgetChars = 700;

        /// <summary>
        /// 组装事件评论 user message。
        /// eventType/description = 当前事件；extraContext = 入口自带上下文（信件正文/警报深读等）；
        /// situationLine = 简略态势一行（调用方用缓存快照拼，零采集）；
        /// resourceCtx = 主题相关库存（GetRelevantResources 产物，可空）；
        /// pawnGlance = 同主题涉事人一瞥（可空）；
        /// backgroundEvents = 已过滤冷却的背景事件列表（可空）；
        /// recallText = 旧事回望（可空）；commentHistory = AI 自己说过的话（调用方已截条数，可空）；
        /// alertSnapshot = 警报快照（可空，导演决定是否带）；threadText = 同题续说的旧输出（可空，核心区永不砍）。
        /// </summary>
        public static string BuildEventMessage(
            string eventType, string description, string extraContext,
            string situationLine, string resourceCtx, string pawnGlance,
            List<string> backgroundEvents, string recallText,
            string commentHistory, string alertSnapshot,
            string excludeEvent, string excludeDesc, string threadText)
        {
            CommentTopic topic = TopicHeat.Classify(eventType + " " + description);

            // 深读标记先于截断判定（截断可能切掉文尾标记——先用原文判断再用截断文）
            bool hasDeepDetail = !string.IsNullOrEmpty(extraContext)
                && extraContext.Contains("涉事角色当前状态");

            // extraContext 截断护栏：核心段永不砍，但信件正文/警报深读可能很长——
            // 上限 500 字符，防 700 软预算被单段挤爆（超长时保留头部 + 省略号）
            if (!string.IsNullOrEmpty(extraContext) && extraContext.Length > 500)
                extraContext = extraContext.Substring(0, 500) + "…";

            // 背景事件预过滤：冷却内（已提过）+ 当前事件真剔除（防「评论X又背景X」互搏）。
            // 剔除匹配按长度分级：短语（≤2 字，如「袭击」）只按前缀剔（防 Contains 连坐
            // 把「袭击警报解除」「反袭击演习」这类无辜背景全剔掉），长词才用包含匹配。
            List<string> freshBg = null;
            if (backgroundEvents != null)
            {
                for (int i = 0; i < backgroundEvents.Count; i++)
                {
                    string ev = backgroundEvents[i];
                    if (string.IsNullOrEmpty(ev)) continue;
                    ev = EventJournal.CleanCountSuffix(ev); // 老存档流水可能带聚合计数（x14）——剥掉再判再进 prompt
                    if (EventMemory.IsOnCooldown(ev)) continue;
                    if (Excludes(ev, excludeEvent) || Excludes(ev, excludeDesc)) continue;
                    if (freshBg == null) freshBg = new List<string>();
                    freshBg.Add(ev);
                }
            }

            // ── 核心（永不砍）──
            StringBuilder core = new StringBuilder();
            core.Append("刚刚发生了「").Append(eventType).Append("」。\n");
            if (!string.IsNullOrEmpty(description))
                core.Append("详情：").Append(description).Append("\n");
            if (!string.IsNullOrEmpty(situationLine))
                core.Append("殖民地背景：").Append(situationLine).Append("\n");
            if (!string.IsNullOrEmpty(extraContext))
                core.Append("\n").Append(extraContext).Append("\n");

            // ── 相关取材（按主题，优先级高于背景）──
            // 入口自带上下文已含悬停详情+涉事人（警报深读）时，故事线让位（同源信息不重复）
            StringBuilder related = new StringBuilder();
            string story = hasDeepDetail ? null : TopicHeat.BuildStoryLine(topic, description);
            if (!string.IsNullOrEmpty(story))
                related.Append("\n这条线的来龙去脉（可自然衔接，不要复述）：").Append(story).Append("\n");
            if (!string.IsNullOrEmpty(pawnGlance))
                related.Append("\n涉事的人（一瞥——活动随时会变，不要断言）：").Append(pawnGlance).Append("\n");
            if (!string.IsNullOrEmpty(resourceCtx))
                related.Append("\n").Append(resourceCtx).Append("\n");
            // 同题续说：短时窗口内又聊同一个主体，把她刚才的几句带在核心区（不被预算砍掉）
            if (!string.IsNullOrEmpty(threadText))
                related.Append("\n").Append(threadText).Append("\n");

            // ── 背景（限额，超预算先砍这里）──
            // 跨主题新鲜事件 ≤2 条：同主题的已进故事线，不再重复占位
            string bgEvents = null;
            if (freshBg != null && freshBg.Count > 0)
            {
                StringBuilder sb = new StringBuilder();
                int shown = 0;
                for (int i = 0; i < freshBg.Count && shown < 2; i++)
                {
                    string ev = freshBg[i];
                    if (TopicHeat.Classify(ev) == topic && topic != CommentTopic.Misc) continue;
                    if (shown > 0) sb.Append("、");
                    sb.Append(ev);
                    shown++;
                }
                if (shown > 0) bgEvents = sb.ToString();
            }

            // 警报快照：仅食物/衣物主题或无焦点时带（其他焦点下是陪跑料）
            bool includeAlerts = !string.IsNullOrEmpty(alertSnapshot)
                && (topic == CommentTopic.Misc || topic == CommentTopic.Food || topic == CommentTopic.Apparel);

            // ── 预算组装：核心+相关先入，背景按剩余空间从低优先级往高优先级砍 ──
            StringBuilder msg = new StringBuilder();
            msg.Append(core).Append(related);

            int remain = SoftBudgetChars - msg.Length;
            // 优先级：AI 自己的话（连贯性）> 背景事件 > 回望 > 警报快照
            if (!string.IsNullOrEmpty(commentHistory))
            {
                if (remain > commentHistory.Length)
                {
                    msg.Append("\n").Append(commentHistory);
                    remain -= commentHistory.Length;
                }
                else
                {
                    // 第 33 轮保底：整段放不下也不整段饿掉——至少保最后一条（最新立场）。
                    // 「他们终于来了」式失忆复述的根因之一就是预算挤爆时评论史全丢，
                    // 她不知道自己 90 秒前刚评论过同一支商队。一行 ≈ 70 字，永远塞得进。
                    string lastLine = LastNonEmptyLine(commentHistory);
                    if (lastLine != null)
                    {
                        if (lastLine.Length > 80) lastLine = lastLine.Substring(0, 80) + "…";
                        msg.Append("\n注意：你上一条说过「").Append(lastLine)
                           .Append("」——不要重复相同说法或忘掉它。\n");
                        remain -= 100;
                    }
                }
            }
            if (!string.IsNullOrEmpty(bgEvents) && remain > bgEvents.Length + 30)
            {
                msg.Append("\n背景事件（仅参考，不要重复）：").Append(bgEvents).Append("\n");
                remain -= bgEvents.Length + 30;
            }
            if (!string.IsNullOrEmpty(recallText) && remain > recallText.Length + 10)
            {
                msg.Append("\n").Append(recallText).Append("\n");
                remain -= recallText.Length + 10;
            }
            if (includeAlerts && remain > alertSnapshot.Length + 10)
            {
                msg.Append("\n").Append(alertSnapshot).Append("\n");
            }

            // v0.6.6：user 末尾祈使句语言感知——它是 ReplyRule 之后发出的最强中文指令，
            // 英语玩家必须换成英文（事件类型名也做展示级翻译，内部冷却键仍用原文；
            // 译名表外置在 Data/Glossary.json 的 eventTypeEn 段，可扩展）
            string typeLabel = OutputLanguage.IsChinese() ? eventType : DirectorCodex.TranslateEventType(eventType);
            if (OutputLanguage.IsChinese())
                msg.Append("\n请针对「").Append(typeLabel).Append("」发表一句评论（一句话，不要复述背景数据）：");
            else
                msg.Append("\nPlease give one short comment about \"").Append(typeLabel)
                   .Append("\" (one sentence, do not repeat the background data):");
            return msg.ToString();
        }

        /// <summary>
        /// 背景剔除匹配（分级）：排除词 ≥3 字用包含匹配（语义完整），≤2 字只按前缀剔
        /// （短词 Contains 连坐太宽——「袭击」会把「袭击解除」也剔掉）。
        /// </summary>
        static bool Excludes(string ev, string exclude)
        {
            if (string.IsNullOrEmpty(exclude)) return false;
            return exclude.Length >= 3 ? ev.Contains(exclude) : ev.StartsWith(exclude, StringComparison.Ordinal);
        }

        /// <summary>评论史保底用：取文本里最后一条非空行（BuildCommentHistoryText 每行一条，最新在尾）。</summary>
        static string LastNonEmptyLine(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            string[] lines = text.Split('\n');
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                string l = lines[i].Trim();
                if (l.Length > 0) return l;
            }
            return null;
        }
    }
}