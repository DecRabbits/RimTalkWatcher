using System;
using System.Collections.Generic;
using System.Text;
using Verse;

namespace RimTalkWatcher
{
    /// <summary>评论主题（导演选焦点用）。Misc=未分类杂项，不参与焦点竞争。</summary>
    public enum CommentTopic
    {
        Misc,       // 日常消息/杂项
        Battle,     // 袭击/战斗/威胁
        Medical,    // 伤病/治疗/救援/感染/崩溃
        Food,       // 食物/饥饿/营养
        Apparel,    // 衣物/御寒/温度
        Research,   // 研究/建造/制作
        Social      // 访客/商队/社交/决策
    }

    /// <summary>
    /// AI 导演·主题热度表 + 故事线（token 专项核心）：
    /// 兴趣分标量（WorldComp）只管「多久说一句」；本表管「说哪个方向、挖多深」——
    /// ① 事件登记时打主题标签并按轻重积热（时间衰减）；
    /// ② 每主题保留最近事件短记录（故事线），评论时同主题追溯串因果；
    /// ③ 涉事 Pawn 记名——环境评论按热度定向瞥人，不再纯随机。
    /// 全部主线程调用；字典规模有硬上限，条目过期清理，零轮询零反射。
    /// </summary>
    public static class TopicHeat
    {
        private class TopicState
        {
            public float Heat;
            public int LastTick;
            public readonly List<StoryEntry> Story = new List<StoryEntry>();
            public readonly List<Pawn> Pawns = new List<Pawn>(); // 涉事人（最近优先，去重）
            public int LastStoryTick;       // 最近入线时刻（去重窗口）
            public string LastStoryText;    // 最近入线文本（去重比对）
        }

        private struct StoryEntry
        {
            public int Tick;
            public string Text;
        }

        // 故事线去重冷却：同主题同文本 2 游戏小时内不重复入线——
        // 救援/救治入口挂在作业分配补丁上（JobOnThing/TendPatient 每 tick 重评估），
        // 无此防线一次救援 = 故事线被同一句话灌满 6 条 + 热度虚高钉死焦点。
        private const int StoryDedupTicks = 5000;

        private static readonly Dictionary<CommentTopic, TopicState> States =
            new Dictionary<CommentTopic, TopicState>();

        // ── 同题续说（短时话题串，会话内、不入存档）──
        // 主体键 E:实体名（同一个人/势力）优先，无实体退 T:主题。短时窗口内再次选中同一主体
        // → 注入该主体最近 2 条 AI 旧输出，让连着的几句都围绕同一件事（不是每句各聊各的）。
        // 纯内存环形表，O(1) 读写、零反射；只在评论/对话生成时碰，无每帧成本。
        private class ThreadEntry
        {
            public string Key;
            public string Text;
            public int Tick;
        }
        private static readonly List<ThreadEntry> _thread = new List<ThreadEntry>();
        private static readonly Dictionary<string, int> _threadLast = new Dictionary<string, int>(StringComparer.Ordinal);
        private const int ThreadWindowTicks = 5000;     // ~2 游戏小时：隔太久算翻篇，不串
        private const int ThreadEntryTtlTicks = 18000;  // 半天后清条目，防旧话回魂
        private const int ThreadMaxEntries = 12;
        private const int ThreadEntryChars = 80;       // 单条旧输出截断（token 纪律）

        // ── 导演台指挥棒（会话级，不持久化——导演意图本就是当下的）──
        // 静音话题：事件/战斗/环境评论整体绕开该方向（时间线与常识照记——闭嘴 ≠ 失忆）；
        // 焦点覆盖：环境闲聊优先聊这个方向（常规仍按热度衰减自然回归）。
        private static readonly HashSet<CommentTopic> Muted = new HashSet<CommentTopic>();
        private static CommentTopic _focusOverride = CommentTopic.Misc;

        // 衰减：1 游戏日线性归零（与兴趣分同量级）；故事线保留 3 游戏日
        private const float DecayTicks = 60000f;
        private const int StoryRetentionTicks = 3 * 60000;
        private const int MaxStoryPerTopic = 6;
        private const int MaxStoryChars = 60;      // 单条故事截断
        private const int MaxPawnsPerTopic = 4;
        private const float FocusMinHeat = 1.5f;   // 低于此热度不算「有焦点」（≈1 个 Normal 事件）

        /// <summary>
        /// 登记事件：打标签 + 积热 + 入故事线。所有 EventMemory.Register 调用点旁挂。
        /// text = 人可读的事件短句（标题或描述）；pawns = 涉事人（可空）。
        /// </summary>
        public static void Note(string text, EventWeight weight, List<Pawn> pawns = null)
        {
            if (string.IsNullOrEmpty(text)) return;
            CommentTopic topic = Classify(text);
            NoteTopic(topic, text, weight, pawns);
        }

        /// <summary>已知主题的直接登记（医疗/研究等入口自己知道方向，免二次关键词匹配）。
        /// heatScale = 脱敏降权系数（v0.6.30，默认 1 不影响既有调用）。</summary>
        public static void NoteTopic(CommentTopic topic, string text, EventWeight weight, List<Pawn> pawns = null,
            float heatScale = 1f)
        {
            if (topic == CommentTopic.Misc || string.IsNullOrEmpty(text)) return;
            TopicState st = GetState(topic);
            int now = Find.TickManager.TicksGame;

            // 去重前置：同主题同文本冷却内 = 作业补丁的每 tick 重复调用——
            // 热度/故事线/记名全部跳过（否则一次救援热度虚高钉死焦点 + 故事线灌满同一句）
            string s = text.Length > MaxStoryChars ? text.Substring(0, MaxStoryChars) + "…" : text;
            if (st.LastStoryText == s && now - st.LastStoryTick < StoryDedupTicks) return;

            float pts = weight == EventWeight.Major ? 3f : weight == EventWeight.Normal ? 2f : 1f;
            pts *= heatScale; // 伤病脱敏：常驻高压下医疗方向热度不钉死焦点
            // now < LastTick = 读档回溯到更早时间（未走 Reset 的路径）：负时差会把衰减算成 >1 放大热度，钳到 0
            float decay = Math.Max(0f, 1f - Math.Max(0, now - st.LastTick) / DecayTicks);
            st.Heat = Math.Min(st.Heat * decay + pts, 12f);
            st.LastTick = now;

            // 故事线：环形上限 + 过期清理
            st.Story.Add(new StoryEntry { Tick = now, Text = s });
            st.LastStoryTick = now;
            st.LastStoryText = s;
            while (st.Story.Count > MaxStoryPerTopic) st.Story.RemoveAt(0);
            for (int i = st.Story.Count - 1; i >= 0; i--)
                if (now - st.Story[i].Tick > StoryRetentionTicks) st.Story.RemoveAt(i);

            // 涉事人：最近优先，去重，硬上限
            if (pawns != null)
            {
                for (int i = 0; i < pawns.Count; i++)
                {
                    Pawn p = pawns[i];
                    if (p == null || p.Destroyed) continue;
                    st.Pawns.Remove(p);
                    st.Pawns.Insert(0, p);
                }
                while (st.Pawns.Count > MaxPawnsPerTopic) st.Pawns.RemoveAt(st.Pawns.Count - 1);
            }
        }

        /// <summary>当前最高热度主题（衰减后；低于门槛返回 Misc = 无焦点）。</summary>
        public static CommentTopic HottestTopic()
        {
            int now = Find.TickManager.TicksGame;
            CommentTopic best = CommentTopic.Misc;
            float bestHeat = FocusMinHeat;
            foreach (KeyValuePair<CommentTopic, TopicState> kvp in States)
            {
                float h = kvp.Value.Heat * Math.Max(0f, 1f - Math.Max(0, now - kvp.Value.LastTick) / DecayTicks);
                if (h > bestHeat) { bestHeat = h; best = kvp.Key; }
            }
            return best;
        }

        /// <summary>网页导演台导出：各主题当前热度（衰减后，&gt;0.05 才带）。</summary>
        public static List<KeyValuePair<string, float>> HeatSnapshot()
        {
            int now = Find.TickManager.TicksGame;
            List<KeyValuePair<string, float>> result = new List<KeyValuePair<string, float>>();
            foreach (KeyValuePair<CommentTopic, TopicState> kvp in States)
            {
                float h = kvp.Value.Heat * Math.Max(0f, 1f - Math.Max(0, now - kvp.Value.LastTick) / DecayTicks);
                if (h > 0.05f) result.Add(new KeyValuePair<string, float>(kvp.Key.ToString(), h));
            }
            return result;
        }

        // ═══ 导演台指挥棒 ═══

        /// <summary>该话题是否被导演台静音。</summary>
        public static bool IsMuted(CommentTopic topic)
        {
            return topic != CommentTopic.Misc && Muted.Contains(topic);
        }

        /// <summary>静音/取消静音（名字容错：未知名字返回 false——回传给导演台拒绝原因）。</summary>
        public static bool SetMuted(string topicName, bool on)
        {
            CommentTopic t;
            if (!TryParseTopic(topicName, out t) || t == CommentTopic.Misc) return false;
            if (on) Muted.Add(t);
            else Muted.Remove(t);
            return true;
        }

        /// <summary>设置环境闲聊焦点（Misc/none = 清除，回归热度自动）。未知名字返回 false。</summary>
        public static bool SetFocus(string topicName)
        {
            CommentTopic t;
            if (!TryParseTopic(topicName, out t)) { _focusOverride = CommentTopic.Misc; return false; }
            _focusOverride = t;
            return true;
        }

        /// <summary>环境闲聊的实际焦点：导演台覆盖优先（且未被静音），否则按热度。</summary>
        public static CommentTopic EffectiveFocus()
        {
            if (_focusOverride != CommentTopic.Misc && !IsMuted(_focusOverride))
                return _focusOverride;
            return HottestTopic();
        }

        /// <summary>焦点覆盖名（网页台显示；Misc = 跟随热度）。</summary>
        public static string FocusName { get { return _focusOverride.ToString(); } }

        /// <summary>话题名解析（大小写不敏感；失败返回 false，t 输出 Misc）。</summary>
        private static bool TryParseTopic(string name, out CommentTopic topic)
        {
            topic = CommentTopic.Misc;
            if (string.IsNullOrEmpty(name)) return false;
            try
            {
                topic = (CommentTopic)Enum.Parse(typeof(CommentTopic), name, ignoreCase: true);
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// 故事线追溯文本：同主题最近 ≤3 条旧事（不含当前事件），带游戏时间距离。
        /// excludeText = 当前正在评论的事件短句（防自引）。无则 null。
        /// </summary>
        public static string BuildStoryLine(CommentTopic topic, string excludeText)
        {
            TopicState st;
            if (topic == CommentTopic.Misc || !States.TryGetValue(topic, out st)) return null;
            int now = Find.TickManager.TicksGame;

            StringBuilder sb = null;
            int shown = 0;
            for (int i = st.Story.Count - 1; i >= 0 && shown < 3; i--)
            {
                StoryEntry e = st.Story[i];
                if (now - e.Tick > StoryRetentionTicks) continue;
                if (!string.IsNullOrEmpty(excludeText) && e.Text.Contains(excludeText)) continue;
                if (sb == null) sb = new StringBuilder();
                else sb.Append("；");
                sb.Append(TimeAgo(now - e.Tick)).Append("：").Append(e.Text);
                shown++;
            }
            return sb != null ? sb.ToString() : null;
        }

        /// <summary>取某主题最近涉事且未销毁的 Pawn（环境评论定向瞥人用）。无则 null。</summary>
        public static Pawn PickTopicPawn(CommentTopic topic)
        {
            TopicState st;
            if (topic == CommentTopic.Misc || !States.TryGetValue(topic, out st)) return null;
            for (int i = 0; i < st.Pawns.Count; i++)
            {
                Pawn p = st.Pawns[i];
                if (p != null && !p.Destroyed && !p.Dead && p.Spawned) return p;
            }
            return null;
        }

        /// <summary>
        /// 取某主题的记名涉事人（最近优先，已过滤死亡/销毁/未spawn）。
        /// **按需调用**：供 HealthTrend 等「兴趣选中才取数」的维度用——
        /// 只查记名的 1~4 人，不遍历全殖民地（第 22 轮实测再省 5 倍）。
        /// 复用调用方传入的 list 避免每次分配；无记名人时 list 清空后返回。
        /// </summary>
        public static void FillTopicPawns(CommentTopic topic, List<Pawn> into)
        {
            if (into == null) return;
            into.Clear();
            TopicState st;
            if (topic == CommentTopic.Misc || !States.TryGetValue(topic, out st)) return;
            for (int i = 0; i < st.Pawns.Count; i++)
            {
                Pawn p = st.Pawns[i];
                if (p != null && !p.Destroyed && !p.Dead && p.Spawned) into.Add(p);
            }
        }

        // ═══ 同题续说（短时话题串）═══

        /// <summary>主体键：文本提到已注册实体（人/势力）就用实体名，否则退回主题。
        /// Misc 不参与串联。调用方在请求发射前算一次，随请求保存到回复落地。</summary>
        public static string ThreadKey(string text, CommentTopic topic)
        {
            if (topic == CommentTopic.Misc || string.IsNullOrEmpty(text)) return null;
            string entity = DirectorCurator.FirstEntity(text);
            return entity != null ? "E:" + entity : ThreadKeyOfTopic(topic);
        }

        /// <summary>只有主题没有具体人/势力的主体键（环境闲聊无焦点人时用）。</summary>
        public static string ThreadKeyOfTopic(CommentTopic topic)
        {
            return topic == CommentTopic.Misc ? null : "T:" + topic;
        }

        /// <summary>短时窗口内再次选中同一主体 → 取该主体最近 2 条 AI 旧输出。
        /// 首次选中 / 隔太久 / 无旧话都返回 null（零注入）。excludeText = 当前事件描述，防自引。</summary>
        public static string BuildThreadLine(string key, string excludeText)
        {
            if (string.IsNullOrEmpty(key)) return null;
            int now = Find.TickManager.TicksGame;
            int last;
            if (!_threadLast.TryGetValue(key, out last) || now - last > ThreadWindowTicks) return null;

            StringBuilder sb = null;
            int shown = 0;
            for (int i = _thread.Count - 1; i >= 0 && shown < 2; i--)
            {
                ThreadEntry e = _thread[i];
                if (e.Key != key || now - e.Tick > ThreadEntryTtlTicks) continue;
                if (!string.IsNullOrEmpty(excludeText) && e.Text.Contains(excludeText)) continue;
                if (sb == null)
                    sb = new StringBuilder("你刚才还在说同一件事（顺着接着说，像连着的几句，别复述原话）：\n");
                else sb.Append("\n");
                sb.Append("· ").Append(e.Text);
                shown++;
            }
            return sb != null ? sb.ToString() : null;
        }

        /// <summary>本条请求真的发出去了才记「选中」——失败/冷却不占窗口。</summary>
        public static void NoteThreadSelection(string key)
        {
            if (string.IsNullOrEmpty(key)) return;
            _threadLast[key] = Find.TickManager.TicksGame;
            // 键表也可能随长时间游玩膨胀（主题最多 7 + 实体名）；超 40 清掉过期键即可
            if (_threadLast.Count > 40)
            {
                int now = Find.TickManager.TicksGame;
                var stale = new List<string>();
                foreach (KeyValuePair<string, int> kvp in _threadLast)
                    if (now - kvp.Value > ThreadEntryTtlTicks) stale.Add(kvp.Key);
                for (int i = 0; i < stale.Count; i++) _threadLast.Remove(stale[i]);
            }
        }

        /// <summary>回复落地记入话题串（截断+环形上限+过期清理）。</summary>
        public static void NoteThreadComment(string key, string comment)
        {
            if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(comment)) return;
            string text = comment.Trim();
            if (text.Length > ThreadEntryChars) text = text.Substring(0, ThreadEntryChars) + "…";
            _thread.Add(new ThreadEntry { Key = key, Text = text, Tick = Find.TickManager.TicksGame });
            while (_thread.Count > ThreadMaxEntries) _thread.RemoveAt(0);
            int now = Find.TickManager.TicksGame;
            for (int i = _thread.Count - 1; i >= 0; i--)
                if (now - _thread[i].Tick > ThreadEntryTtlTicks) _thread.RemoveAt(i);
        }

        /// <summary>只清短时话题串（换游戏日：让她翻篇，旧主体的连续感不跨日）。</summary>
        public static void ClearThreads()
        {
            _thread.Clear();
            _threadLast.Clear();
        }

        /// <summary>读档/换图重置（防跨存档串故事）。</summary>
        public static void Reset()
        {
            States.Clear();
            ClearThreads();
        }

        private static TopicState GetState(CommentTopic topic)
        {
            TopicState st;
            if (!States.TryGetValue(topic, out st))
            {
                st = new TopicState();
                States[topic] = st;
            }
            return st;
        }

        private static string TimeAgo(int ticks)
        {
            if (ticks < 2500) return "刚才";
            int hours = ticks / 2500;
            if (hours < 24) return hours + "小时前";
            return (hours / 24) + "天前";
        }

        /// <summary>
        /// 拉丁词命中（词首前缀）：text 须已 ToLowerInvariant，keyword 全小写。
        /// 按词首比较而非子串——"raid" 不再误吃 "afraid"（含但非词首），
        /// 仍可命中 "raiders"/"raided"（前缀）。中文/空格都是分隔符。
        /// 公开供死亡词表等跨类共用（"died" 子串会误吃 "studied"，同理必须按词首）。
        /// </summary>
        public static bool LatinHit(string textLower, string keyword)
        {
            if (string.IsNullOrEmpty(textLower) || string.IsNullOrEmpty(keyword)) return false;
            int klen = keyword.Length, len = textLower.Length;
            for (int i = 0; i < len; )
            {
                char c = textLower[i];
                if (!IsWordChar(c)) { i++; continue; }
                if (i == 0 || !IsWordChar(textLower[i - 1])) // 词首才比较
                {
                    if (i + klen <= len)
                    {
                        bool match = true;
                        for (int k = 0; k < klen; k++)
                            if (textLower[i + k] != keyword[k]) { match = false; break; }
                        if (match) return true;
                    }
                    while (i < len && IsWordChar(textLower[i])) i++; // 跳过整个词
                }
                else i++;
            }
            return false;
        }

        private static bool IsWordChar(char c)
        {
            return (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9');
        }

        /// <summary>
        /// 关键词分类（事件标题/描述 → 主题）。顺序即优先级：医疗&gt;战斗&gt;食物&gt;衣物&gt;研究&gt;社交。
        /// 中文走子串（无词边界可用，短字词已具体化防误伤："伤"→"受伤/伤势"，"衣"→"衣服/衣物"，
        /// "冻"→"冻伤/冻僵"——裸"冻"会吃掉食物的"解冻"）；拉丁走词首前缀（LatinHit）。
        /// </summary>
        public static CommentTopic Classify(string text)
        {
            if (string.IsNullOrEmpty(text)) return CommentTopic.Misc;
            // 待决信件先救：选项里写「等待袭击/攻打别人」不等于袭击发生——显式标记压过关键词，
            // 否则同一句话会在主题热度/武备取材/续说串里反复把机遇讲成战斗（v0.6.32）。
            if (ChoiceLetterGuard.IsPending(text)) return CommentTopic.Social;
            string t = text.ToLowerInvariant();
            if (Has(t, "受伤", "伤势", "治疗", "救治", "救援", "感染", "疾病", "瘟疫", "崩溃", "倒下", "倒地",
                "死亡", "急救")
                || HasLatin(t, "tend", "infect", "disease", "death", "downed", "resc", "mental"))
                return CommentTopic.Medical;
            if (Has(t, "袭击", "突袭", "伏击", "战斗", "攻打", "敌人", "威胁")
                || HasLatin(t, "raid", "attack", "hostile"))
                return CommentTopic.Battle;
            if (Has(t, "饥饿", "食物", "营养", "挨饿", "餐")
                || HasLatin(t, "food", "meal", "starv"))
                return CommentTopic.Food;
            if (Has(t, "衣服", "衣物", "御寒", "寒冷", "冻伤", "冻僵", "失温", "温度")
                || HasLatin(t, "apparel", "cloth", "hypotherm"))
                return CommentTopic.Apparel;
            if (Has(t, "研究", "建造", "制作", "锻造", "裁缝", "采矿", "完工")
                || HasLatin(t, "research", "craft", "construct"))
                return CommentTopic.Research;
            if (Has(t, "商队", "访客", "到访", "贸易", "囚犯", "加入", "选择", "决策")
                || HasLatin(t, "caravan", "visitor", "trade"))
                return CommentTopic.Social;
            return CommentTopic.Misc;
        }

        private static bool Has(string text, params string[] keys)
        {
            for (int i = 0; i < keys.Length; i++)
                if (text.Contains(keys[i])) return true;
            return false;
        }

        private static bool HasLatin(string textLower, params string[] keys)
        {
            for (int i = 0; i < keys.Length; i++)
                if (LatinHit(textLower, keys[i])) return true;
            return false;
        }
    }
}