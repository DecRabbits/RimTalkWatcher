using System;
using System.Collections.Generic;
using System.Text;
using Verse;

namespace RimTalkWatcher
{
    /// <summary>提法分档（记忆插件逆向笔记 2.5 mention_policy）。</summary>
    public enum KPolicy
    {
        Direct,    // 稳定事实/重大事件——可自然明说
        SoftEcho,  // 日常经历——轻轻呼应，不要像查档案一样复述
        ToneOnly   // 只影响语气与分寸，不再作为内容注入
    }

    /// <summary>衰减模式：Normal 随时间淡出归档；Scar 疤痕慢衰减（永不归档，可反复回望——叙事连续性的来源就是这些疤）。</summary>
    public enum KDecay { Normal, Scar }

    /// <summary>殖民地常识断言（≤60 字一句：谁+发生了什么+因果），随存档持久化。</summary>
    public class KnowledgeEntry : IExposable
    {
        public string Text;
        public string Topic;                       // CommentTopic 名
        public string SrcEvent;                    // 触发它的原始事件文本（思考流配对用；AI/玩家来源可为空）
        public int FirstDay;                       // 首次发生（游戏日）
        public int LastDay;                        // 最近发生/最近强化（游戏日）
        public KPolicy Policy = KPolicy.SoftEcho;
        public KDecay Decay = KDecay.Normal;
        public int Reinforce;                      // 强化分：事件复发/AI 重申/玩家手动记入才 ++
        public int Mentions;                       // 被注入评论的次数（提法降档用）
        public string Origin;                      // rule/ai/web
        public bool Corrected;                     // 玩家纠正过（思考流纠正 → 归档标记）
        public int Merged;                         // 吸并同义改写的次数（聚类合并计数）
        public List<string> Entities;              // 涉事实体（小人/派系名，策展层实体检索用）
        public string KCat;                        // 知识类别（势力/性格/天气/工业…磁力贴 tag；空=按 Topic）
        public string KName;                       // 主体名（势力名/人名——后续角色建档的锚点）
        public bool Hidden;                        // 玩家隐藏：保留但不注入、常识墙默认不显示（比删除轻）
        public bool Pinned;                        // 玩家钉住：常驻注入、不参与淡出/降档/淘汰（手动疤痕级）
        public bool Pending;                       // AI 沉淀待审：未确认前不注入不显示（草稿确认流）
        // ── 跨存档兼容（第 18 轮 P1，plan-cross-save-knowledge.md §2）──
        public byte Scope;                         // 0=存档专属（随世界键侧车）/ 1=通用（KnowledgeShared.json 全局共用）
        public bool ScopeExplicit;                 // Scope 是否已显式定过：旧数据补标只补未定过的，玩家手动改档不被规则覆盖
        public string ModId;                       // 归属 mod（"core"=原版；P2 起为 PackageId 注入守门）——主键（隐藏内部键）
        public string WsId;                        // 创意工坊 ID（第 21 轮副键：随条目持久化，网页展示/玩家定位订阅页；卸载后仍可查）
        public string SaveTag;                     // 最近所在档位名（落盘时盖章，仅展示/调试，永不作键）

        public void ExposeData()
        {
            Scribe_Values.Look(ref Text, "text", null);
            Scribe_Values.Look(ref Topic, "topic", null);
            Scribe_Values.Look(ref SrcEvent, "srcEvent", null);
            Scribe_Values.Look(ref FirstDay, "day0", 0);
            Scribe_Values.Look(ref LastDay, "day1", 0);
            Scribe_Values.Look(ref Policy, "policy", KPolicy.SoftEcho);
            Scribe_Values.Look(ref Decay, "decay", KDecay.Normal);
            Scribe_Values.Look(ref Reinforce, "rein", 0);
            Scribe_Values.Look(ref Mentions, "ment", 0);
            Scribe_Values.Look(ref Origin, "origin", null);
            Scribe_Values.Look(ref Corrected, "corr", false);
            Scribe_Values.Look(ref Merged, "mrgd", 0);
            Scribe_Collections.Look(ref Entities, "ents", LookMode.Value);
            Scribe_Values.Look(ref KCat, "kcat", null);
            Scribe_Values.Look(ref KName, "kname", null);
            Scribe_Values.Look(ref Hidden, "hid", false);
            Scribe_Values.Look(ref Pinned, "pin", false);
            Scribe_Values.Look(ref Pending, "pnd", false);
            Scribe_Values.Look(ref Scope, "kscope", (byte)0);
            Scribe_Values.Look(ref ScopeExplicit, "ksexp", false);
            Scribe_Values.Look(ref ModId, "kmod", null);
            Scribe_Values.Look(ref WsId, "kws", null);
            Scribe_Values.Look(ref SaveTag, "ksave", null);
            if (Entities == null) Entities = new List<string>();
        }
    }

    /// <summary>
    /// 常识沉淀层（记忆插件逆向笔记 2.1 断言层 + 2.3 衰减遗忘 + 2.5 提法分档的移植）：
    ///   ① 规则抽取（零成本即时）：事件入口旁挂，套模板沉淀断言——「X 死了」「Y 派系袭击过」；
    ///   ② 每日 AI 结算（预算制）：游戏日翻篇时把昨日流水沉淀 1~3 条断言（WorldComp 调度，
    ///      借单 in-flight 槽位，证据门控防编造）；
    ///   ③ 忘记 = 淡出不删：Normal 断言 20 游戏日未强化归档（退出注入但原文可查）；疤痕永不归档；
    ///   ④ 提法分档：被注入 3 次且从未强化 → 降为 ToneOnly（只剩语气底色）——「哪些旧事能提」
    ///      的自我收敛，无需玩家反馈回路。
    /// 读档后旧事回望池不从零开始——「我记得你们的过去」（跨会话人格连续性）。
    /// </summary>
    public static class ColonyKnowledge
    {
        private const int MaxEntries = 150;
        private const int MaxTextChars = 60;
        public const int ArchiveDays = 20;           // Normal 断言 20 游戏日未强化 → 淡出（快照 faded 判定同用）
        private const int ToneOnlyAfterMentions = 3; // 提过 3 次且零强化 → 降为语气底色

        // 跨存档范围（第 18 轮 P1）：断言两分——「殖民地发生过什么」（Save）vs「游戏如何运作」（Shared）
        public const byte ScopeSave = 0;             // 存档专属：随世界键侧车（势力/角色/伤亡/经济/研究…）
        public const byte ScopeShared = 1;           // 通用：KnowledgeShared.json 全局单文件（方案 A，用户定调 2026-11-27）

        private static List<KnowledgeEntry> _items = new List<KnowledgeEntry>();
        private static int _lastSettledDay = -999;   // 已结算的最后流水日（每日结算幂等）
        private static List<KnowledgeEntry> _trash = new List<KnowledgeEntry>(); // 回收站（可撤回）
        private const int MaxTrash = 30;

        /// <summary>AI 结算的 system prompt（结算不是叙事者发言，不用叙事者人格）。</summary>
        public const string SettlementSystemPrompt =
            "你是殖民地事件的档案员，任务是从事件流水里沉淀长期事实（殖民地断言）。只输出断言本身，不要输出任何解释或寒暄。";

        // ═══ 规则抽取（零成本即时，事件入口旁挂）═══

        /// <summary>死亡关键词公共判定（Observe 死亡断言 + WorldComp 情绪联动 + AI 结算 scar 判定共用一份词表）。
        /// 中文走子串；拉丁走词首前缀（TopicHeat.LatinHit）——"died" 子串会误吃 "studied"。</summary>
        public static bool ContainsDeathKeyword(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            if (ContainsAny(text, "死亡", "死了", "牺牲", "殒命", "去世")) return true;
            string lower = text.ToLowerInvariant();
            return TopicHeat.LatinHit(lower, "died") || TopicHeat.LatinHit(lower, "perished")
                || TopicHeat.LatinHit(lower, "death");
        }

        /// <summary>
        /// 事件观察：按入口来源套模板沉淀断言。source 取值：
        /// incident / letter:xx / rescue / tend / infected / alert / research / choice / message / battle。
        /// 只挑有长期价值的；琐碎事件（救治/警报/消息）只进时间线不进断言。
        /// </summary>
        public static void Observe(string source, string text, EventWeight weight, List<Pawn> pawns, string faction, string modId = null)
        {
            if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(text)) return;
            // 实体注册（策展层检索用）：断言里出现的名字先得在册
            if (!string.IsNullOrEmpty(faction)) DirectorCurator.RegisterEntity(faction);
            string pawnName = null;
            if (pawns != null)
                for (int i = 0; i < pawns.Count; i++)
                    if (pawns[i] != null && !pawns[i].Dead)
                    {
                        try { pawnName = pawns[i].LabelShortCap; } catch { }
                        if (!string.IsNullOrEmpty(pawnName)) break;
                    }
            if (pawnName != null) DirectorCurator.RegisterEntity(pawnName);

            try
            {
                if (source == "rescue")
                {
                    if (pawnName != null) Learn(pawnName + " 曾倒下，被救了回来", KPolicy.SoftEcho, KDecay.Normal, weight, "rule", text, "健康", null, false, null, modId);
                }
                else if (source == "tend" || source == "alert" || source == "message" || source == "battle")
                {
                    // 琐碎/高频/内部待办：只进时间线，不配断言（断言被灌水=回望池失真）
                }
                else if (source == "infected")
                {
                    // D1 修复后本通道覆盖全部免疫病（不止伤口感染）：断言带真实病名，
                    // 不再把所有病都沉淀成「受过感染」。text 形如「小明 染上了病（流感）」。
                    if (pawnName != null)
                    {
                        string disease = null;
                        if (text != null)
                        {
                            int lo = text.IndexOf('（');
                            int hi = text.LastIndexOf('）');
                            if (lo >= 0 && hi > lo + 1) disease = text.Substring(lo + 1, hi - lo - 1);
                        }
                        string assertion = disease != null
                            ? pawnName + " 曾患过" + Trunc(disease, 16)
                            : pawnName + " 生过病";
                        Learn(assertion, KPolicy.SoftEcho, KDecay.Normal, weight, "rule", text, "健康", null, false, null, modId);
                    }
                }
                else if (source == "research")
                {
                    if (text.Contains("完成")) Learn(text, KPolicy.Direct, KDecay.Normal, weight, "rule", text, "研究", null, false, null, modId);
                }
                else if (source == "choice")
                {
                    Learn(text, KPolicy.SoftEcho, KDecay.Normal, weight, "rule", text, null, null, false, null, modId);
                }
                else if (source == "incident")
                {
                    if (weight != EventWeight.Major) return;
                    if (!string.IsNullOrEmpty(faction))
                        Learn(faction + " 曾袭击过殖民地", KPolicy.Direct, KDecay.Scar, weight, "rule", text, "威胁", null, false, null, modId);
                    else
                        Learn("殖民地经历过「" + Trunc(text, 24) + "」", KPolicy.Direct, KDecay.Normal, weight, "rule", text, "事件", null, false, null, modId);
                }
                else if (source.StartsWith("letter:"))
                {
                    string def = source.Substring(7).ToLower();
                    bool death = def.Contains("death") || ContainsDeathKeyword(text);
                    if (death)
                    {
                        if (pawnName != null) Learn(pawnName + " 死了", KPolicy.Direct, KDecay.Scar, EventWeight.Major, "rule", text, "伤亡", null, false, null, modId);
                        else Learn("殖民地有成员死亡（" + Trunc(text, 20) + "）", KPolicy.Direct, KDecay.Scar, EventWeight.Major, "rule", text, "伤亡", null, false, null, modId);
                    }
                    else if (weight == EventWeight.Major)
                        Learn("殖民地收到过「" + Trunc(text, 24) + "」", KPolicy.Direct, KDecay.Normal, weight, "rule", text, "事件", null, false, null, modId);
                    // Normal/Minor 信件（商队/访客/日常）：只进时间线
                }
            }
            catch (Exception ex)
            {
                Log.Warning("[RimTalkWatcher] 常识规则抽取异常：" + ex.Message);
            }
        }
        // ═══ 断言入库（去重/强化/容量）═══

        /// <summary>
        /// 范围自动打标（入库一次性，不在热路径；plan §3）：这条断言是「殖民地发生过什么」（Save）
        /// 还是「游戏如何运作」（Shared）。优先级从上到下：
        ///   1. KCat 白名单：机制/词条（📖归档解释，恒真）→ Shared；其余具名类别 → Save；
        ///   2. 势力/性格模板正则命中 → Save；
        ///   3. 文本命中实体注册表（人名/派系名在册）→ Save；
        ///   4. 兜底 Save（保守：错标 Shared 会污染别的存档，反之只是少注入一条）。
        /// </summary>
        internal static byte InferScope(string kcat, string text)
        {
            if (!string.IsNullOrEmpty(kcat))
                return (kcat == "机制" || kcat == "词条") ? ScopeShared : ScopeSave;
            string t = text ?? "";
            if (FactionPattern.Match(t).Success || PersonalityPattern.Match(t).Success) return ScopeSave;
            try
            {
                List<string> found = DirectorCurator.ExtractEntities(t);
                if (found != null && found.Count > 0) return ScopeSave;
            }
            catch { }
            return ScopeSave;
        }

        /// <summary>断言入库：精确重复 = 强化 + 刷新时间；新断言 = 入库 + 容量淘汰。web/ai 来源走这里。</summary>
        public static void Learn(string raw, KPolicy policy, KDecay decay, EventWeight weight, string origin)
        {
            Learn(raw, policy, decay, weight, origin, null);
        }

        /// <summary>带来源事件的 Learn（思考流配对用：srcEvent = 触发它的流水文本，可空）。
        /// pending=true：AI 沉淀待审——入库但不注入不显示，网页台确认后才生效（草稿确认流）；
        /// 精确重复/相似合并路径不受 pending 影响（已知事复发=强化，不回退成待审）。</summary>
        public static void Learn(string raw, KPolicy policy, KDecay decay, EventWeight weight, string origin,
            string srcEvent, string kcat = null, string kname = null, bool pending = false, byte? scope = null, string modId = null)
        {
            string text = NormalizeAssertion(raw);
            if (string.IsNullOrEmpty(text)) return;
            int today = CurrentDay();

            for (int i = 0; i < _items.Count; i++)
            {
                if (_items[i].Text == text)
                {
                    _items[i].LastDay = today;
                    if (_items[i].Reinforce < 9) _items[i].Reinforce++;
                    if (!string.IsNullOrEmpty(srcEvent) && string.IsNullOrEmpty(_items[i].SrcEvent))
                        _items[i].SrcEvent = srcEvent;
                    // 网页手动记入补主体名：同模板断言去重后仍要让前端 recorded 命中（否则候选卡留空位）
                    if (!string.IsNullOrEmpty(kname) && string.IsNullOrEmpty(_items[i].KName))
                        _items[i].KName = kname;
                    UpgradeModOrigin(_items[i], modId);
                    MarkDirty();
                    return; // 已知事（复发 = 更有分量，不重复占位）
                }
            }

            // 相似合并（聚类去重）：仅对 **AI/网页来源**（自由文本）生效——模板化规则断言
            // （「X 死了」「Y 曾袭击过」）不同事实只差引号里的人名，滑窗合并会误并，交给精确重复路径。
            // 条件：重合率 ≥60%（2 字滑窗）+ 双方 ≥8 字 + 对方未被纠正过（纠正口径绝不覆盖）。
            // 网页候选卡「记入」带 kname（明确主体名）与 kcat——这类结构化断言绝不能被相似度吞并：
            // 「势力 X 是敌对派系（好感 -80）」与「势力 Y 是敌对派系（好感 -80）」重合率 0.62~0.65，
            // 旧逻辑把两个不同势力并成一条只留前一个 KName → 候选卡 recorded 永不命中 → 记入后留空位。
            // 带 kname 的网页手动记入跳过聚类（AI 自动沉淀仍照常聚类，不受影响）。
            bool explicitKname = origin == "web" && !string.IsNullOrEmpty(kname);
            if (!explicitKname && (origin == "ai" || origin == "web") && text.Length >= 8)
            {
                List<string> newBi = Bigrams(text);
                int bestIdx = -1;
                float bestRatio = 0f;
                for (int i = 0; i < _items.Count; i++)
                {
                    if (_items[i].Corrected) continue;
                    if (_items[i].Text.Length < 8) continue;
                    List<string> oldBi = Bigrams(_items[i].Text);
                    int denom = Math.Min(newBi.Count, oldBi.Count);
                    if (denom == 0) continue;
                    int shared = 0;
                    for (int k = 0; k < oldBi.Count; k++)
                        if (newBi.Contains(oldBi[k])) shared++;
                    float ratio = (float)shared / denom;
                    if (ratio >= 0.6f && ratio > bestRatio) { bestRatio = ratio; bestIdx = i; }
                }
                if (bestIdx >= 0)
                {
                    KnowledgeEntry m = _items[bestIdx];
                    m.LastDay = today;                                // 吸并 = 复发：刷新 + 强化
                    if (m.Reinforce < 9) m.Reinforce++;
                    m.Merged++;
                    if (string.IsNullOrEmpty(m.SrcEvent) && !string.IsNullOrEmpty(srcEvent))
                        m.SrcEvent = srcEvent;
                    if (!string.IsNullOrEmpty(kcat) && string.IsNullOrEmpty(m.KCat)) m.KCat = kcat;
                    if (!string.IsNullOrEmpty(kname) && string.IsNullOrEmpty(m.KName)) m.KName = kname;
                    UpgradeModOrigin(m, modId);
                    UnionEntities(m, text);
                    MarkDirty();
                    return; // 同义改说不新增——回望池不再被 AI 每日复述灌水
                }
            }

            KnowledgeEntry e = new KnowledgeEntry();
            e.Text = text;
            e.Topic = TopicHeat.Classify(text).ToString();
            e.FirstDay = today;
            e.LastDay = today;
            e.Policy = policy;
            e.Decay = decay;
            e.Reinforce = 0;
            e.Mentions = 0;
            e.Origin = origin;
            e.SrcEvent = srcEvent;
            if (!string.IsNullOrEmpty(kcat)) e.KCat = kcat;
            if (!string.IsNullOrEmpty(kname)) e.KName = kname;
            e.Pending = pending;
            // 跨存档范围（第 18 轮 P1）：网页台可显式指定，否则按 InferScope 自动打标；
            // ModId（第 19 轮 P2）：显式指定（P3 事件 def 反查自动填充），缺省原版——守门见 PrepareCandidates/ModGate
            e.Scope = scope ?? InferScope(kcat, text);
            e.ScopeExplicit = true;
            e.ModId = string.IsNullOrEmpty(modId) ? "core" : modId;
            if (e.ModId != "core") e.WsId = ModGate.WorkshopIdOf(e.ModId);   // 工坊 ID 副键同步（第 21 轮）
            UnionEntities(e, text);
            _items.Add(e);

            while (_items.Count > MaxEntries) EvictOne(today);
            MarkDirty();
        }

        /// <summary>
        /// 归属升级（第 21 轮 D1 修复，重复/合并路径共用）：**单向 core → mod**。
        /// 已知 core 条目被 mod 来源事件复发强化 → 归属升级到该 mod（这条事实的来源确实是 mod）。
        /// 反向绝不降级（mod → core 不改）：mod 条目先入库、原版事件同文复发时保持 mod 归属
        /// 会把卸载后的原版事实也隔离——违背「宁多勿丢」，所以只做升级不做覆盖。
        /// mod A → mod B 也不换（先来者优先，避免归属抖动）。
        /// </summary>
        private static void UpgradeModOrigin(KnowledgeEntry e, string modId)
        {
            if (string.IsNullOrEmpty(modId) || modId == "core") return;
            if (string.IsNullOrEmpty(e.ModId) || e.ModId == "core")
            {
                e.ModId = modId;
                e.WsId = ModGate.WorkshopIdOf(modId);   // 副键同步（第 21 轮：工坊 ID 随归属落盘）
            }
        }

        /// <summary>条目实体 = 既有 ∪ 文本中新发现的注册实体（策展层注册表抽取）。</summary>
        private static void UnionEntities(KnowledgeEntry e, string text)
        {
            try
            {
                List<string> found = DirectorCurator.ExtractEntities(text);
                if (found == null || found.Count == 0) return;
                if (e.Entities == null) e.Entities = new List<string>();
                for (int i = 0; i < found.Count; i++)
                    if (!e.Entities.Contains(found[i])) e.Entities.Add(found[i]);
            }
            catch { }
        }

        /// <summary>
        /// 纠正改写（思考流的纠正闭环）：把断言 oldText 的文本改为 newText——
        /// 保留强化/提及/日期统计，只换措辞并标记 Corrected。这才是「归入常识」的正确姿势：
        /// 玩家的纠正覆盖机器的解读，叙事者以后按纠正后的口径说。
        /// </summary>
        public static bool Correct(string oldText, string newText)
        {
            if (string.IsNullOrEmpty(oldText) || string.IsNullOrEmpty(newText)) return false;
            string t = NormalizeAssertion(newText);
            if (string.IsNullOrEmpty(t)) return false;
            for (int i = 0; i < _items.Count; i++)
            {
                if (_items[i].Text == oldText.Trim())
                {
                    _items[i].Text = t;
                    _items[i].Corrected = true;
                    _items[i].LastDay = CurrentDay();
                    MarkDirty();
                    return true;
                }
            }
            return false;
        }

        /// <summary>网页导演台手动记入（玩家要求记住 = Direct 可明说）。</summary>
        public static void LearnExternal(string text) { Learn(text, KPolicy.Direct, KDecay.Normal, EventWeight.Normal, "web"); }

        /// <summary>带类别/主体名的手动记入（网页候选卡/结构化知识）；scope 可显式指定跨档范围，modId 可指定归属（P3 起自动）。</summary>
        public static void LearnExternal(string text, string kcat, string kname, byte? scope = null, string modId = null)
        {
            Learn(text, KPolicy.Direct, KDecay.Normal, EventWeight.Normal, "web", null, kcat, kname, false, scope, modId);
        }

        /// <summary>网页导演台删除断言。**精确匹配**（前缀匹配曾可一刀切掉同开头条目——太危险）。</summary>
        public static bool Remove(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            string t = text.Trim();
            for (int i = _items.Count - 1; i >= 0; i--)
            {
                if (_items[i].Text == t)
                {
                    KnowledgeEntry dead = _items[i];
                    _items.RemoveAt(i);
                    dead.LastDay = CurrentDay();
                    _trash.Add(dead);                       // 回收站（可撤回；环形 30 条）
                    while (_trash.Count > MaxTrash) _trash.RemoveAt(0);
                    MarkDirty();
                    SaveTrash();
                    return true;
                }
            }
            return false;
        }

        public static List<KnowledgeEntry> Items { get { return _items; } }

        /// <summary>条目标志（网页台 pin/hide/scope 开关）：flag = "pin"|"hide"|"scope"，on = 置位/复位。精确匹配。
        /// scope：on=通用（跨存档共用）/ off=存档专属——切换即改 Scope 字段，落盘按 Scope 分桶自动归位。</summary>
        public static bool SetFlag(string text, string flag, bool on)
        {
            if (string.IsNullOrEmpty(text)) return false;
            string t = text.Trim();
            for (int i = 0; i < _items.Count; i++)
            {
                if (_items[i].Text == t)
                {
                    if (flag == "pin") _items[i].Pinned = on;
                    else if (flag == "hide") _items[i].Hidden = on;
                    else if (flag == "scope") { _items[i].Scope = on ? ScopeShared : ScopeSave; _items[i].ScopeExplicit = true; }
                    else return false;
                    MarkDirty();
                    return true;
                }
            }
            return false;
        }

        /// <summary>待审确认（草稿确认流）：pending → 正式生效（即刻可注入）。</summary>
        public static bool ReviewOk(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            string t = text.Trim();
            for (int i = 0; i < _items.Count; i++)
            {
                if (_items[i].Text == t && _items[i].Pending)
                {
                    _items[i].Pending = false;
                    MarkDirty();
                    return true;
                }
            }
            return false;
        }

        /// <summary>待审丢弃：进回收站（撤回闭环可用）。</summary>
        public static bool ReviewDrop(string text) { return Remove(text); }

        /// <summary>容量淘汰：优先已淡出的最旧条目，其次最旧的 Normal（疤痕/钉住不淘汰——忘疤/忘钉=失格）。</summary>
        private static void EvictOne(int today)
        {
            int idx = -1;
            int bestDay = int.MaxValue;
            for (int i = 0; i < _items.Count; i++)
            {
                KnowledgeEntry e = _items[i];
                if (e.Decay == KDecay.Scar || e.Pinned) continue;
                bool faded = (today - e.LastDay) > ArchiveDays;
                if (!faded) continue;
                if (e.LastDay < bestDay) { bestDay = e.LastDay; idx = i; }
            }
            if (idx < 0)
            {
                for (int i = 0; i < _items.Count; i++)
                {
                    if (_items[i].Decay == KDecay.Scar || _items[i].Pinned) continue;
                    if (idx < 0 || _items[i].LastDay < _items[idx].LastDay) idx = i;
                }
            }
            // ⚠ 兜底会破坏「疤痕永不淘汰」的承诺：库满且全是疤痕时砍最旧的一条疤痕。
            // 这是容量上限（MaxEntries=150）下的最后手段——没它新断言永远进不来。
            // 想彻底不砍疤痕只能提高上限，代价是 prompt 预算与检索开销。
            if (idx < 0) idx = 0; // 全是疤痕的极端情况：保容量砍最旧
            _items.RemoveAt(idx);
        }

        // ═══ 回望注入（ContextDirector 接口，替代内存回望池）═══

        /// <summary>存量分量（疤痕 4 / 一般 2）× 新近度 + 强化分 × 0.5。</summary>
        private static float Score(KnowledgeEntry e, int today)
        {
            float basePts = e.Decay == KDecay.Scar ? 4f : 2f;
            float recency = e.Decay == KDecay.Scar ? 1f : Math.Max(0.2f, 1f - (today - e.LastDay) / 30f);
            return basePts * recency + e.Reinforce * 0.5f;
        }

        // ═══ 策展层数据服务（DirectorCurator 调用；账本读写只在此层）═══

        /// <summary>候选整备：隐藏/待审剔除 + 淡出过滤 + 提法降档（真降档并持久化，网页台可见）——策展层打分前的账本准备。
        /// 钉住（pin）条目跳过淡出与降档——玩家手动钉 = 常驻注入。</summary>
        internal static int PrepareCandidates(out List<KnowledgeEntry> act)
        {
            int today = CurrentDay();
            act = new List<KnowledgeEntry>();
            for (int i = 0; i < _items.Count; i++)
            {
                KnowledgeEntry e = _items[i];
                if (e.Hidden || e.Pending) continue;    // 隐藏/待审：保留但不注入
                if (!ModGate.Allowed(e.ModId)) continue; // P2 mod 守门：条目所属 mod 未启用 → 隔离不注入不删除（启用后自动恢复）；一次 HashSet.Contains
                bool faded = e.Decay != KDecay.Scar && !e.Pinned && (today - e.LastDay) > ArchiveDays;
                if (faded) continue;
                // 提法降档：提了多次从没被强化 → 这条旧事不适合再复述，降为 ToneOnly（疤痕/钉住例外）
                if (!e.Pinned && e.Policy != KPolicy.ToneOnly && e.Decay != KDecay.Scar
                    && e.Mentions >= ToneOnlyAfterMentions && e.Reinforce == 0)
                {
                    e.Policy = KPolicy.ToneOnly;
                    continue;
                }
                act.Add(e);
            }
            return today;
        }

        /// <summary>存量分量（疤痕 4 / 一般 2）× 新近度 + 强化分 × 0.5——策展层检索的底分。</summary>
        internal static float EntryScore(KnowledgeEntry e, int today)
        {
            return Score(e, today);
        }

        // ── 命中率自评（会话级统计，网页快照可见；重启归零）──
        // 注入 ≠ 被想起：injTotal 是装填进 prompt 的断言条数，hitTotal 是 AI 回复真的提到的条数。
        // 玩家和外部 agent 据此看记忆质量；中期可据此自动调 Score 权重。
        private static int _injTotal, _hitTotal, _recallCalls;

        /// <summary>命中率快照（注入总数/命中总数/召回调用次数）。</summary>
        public static void Stats(out int injTotal, out int hitTotal, out int recallCalls)
        {
            injTotal = _injTotal; hitTotal = _hitTotal; recallCalls = _recallCalls;
        }

        /// <summary>注入记账：被策展层装填进 prompt 时 Mentions++（提法降档的依据）。</summary>
        internal static void NoteInjected(KnowledgeEntry e)
        {
            e.Mentions++;
            _injTotal++;
        }

        /// <summary>使用回执：断言被 AI 回复实际提及 → 强化+1（上限 9）+ 刷新 LastDay（被想起 = 复活）。</summary>
        internal static bool TouchEntry(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            string t = text.Trim();
            for (int i = 0; i < _items.Count; i++)
            {
                if (_items[i].Text == t)
                {
                    if (_items[i].Reinforce < 9) _items[i].Reinforce++;
                    _items[i].LastDay = CurrentDay();
                    _hitTotal++;
                    MarkDirty();
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// 实体提及判定：该断言的涉事实体（小人/派系名）是否出现在回复文本里。
        /// 中文 bigram 对「只点名」的检测太弱（「老王」只共享 1 个 2 字组）——
        /// 实体子串命中才是「被想起」的主信号，bigram 共现（≥3）做兜底。
        /// </summary>
        internal static bool EntityMentioned(string assertionText, string reply)
        {
            for (int i = 0; i < _items.Count; i++)
            {
                if (_items[i].Text != assertionText) continue;
                if (_items[i].Entities == null) return false;
                for (int k = 0; k < _items[i].Entities.Count; k++)
                {
                    string ent = _items[i].Entities[k];
                    if (!string.IsNullOrEmpty(ent) && reply.IndexOf(ent, StringComparison.Ordinal) >= 0) return true;
                }
                return false;
            }
            return false;
        }

        /// <summary>策展层 bigram 前的统一归一（去标点 + 截断）。</summary>
        internal static string NormText(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return null;
            string t = NormalizeAssertion(s);
            if (t == null) return null;
            return t.Length > max ? t.Substring(0, max) : t;
        }

        /// <summary>2 字滑窗（中文 bigram 列表；策展层相关性计算用）。</summary>
        internal static List<string> Bigrams(string norm)
        {
            var list = new List<string>();
            if (string.IsNullOrEmpty(norm) || norm.Length < 2) return list;
            for (int i = 0; i + 2 <= norm.Length; i++) list.Add(norm.Substring(i, 2));
            return list;
        }

        // ═══ 旧事回望（策展层接管）═══

        /// <summary>旧事回望：query = 当前事件文本（可空 = 按存量分量）。检索/分槽/措辞全在 DirectorCurator。</summary>
        public static string BuildRecallText(string query)
        {
            try { return DirectorCurator.BuildRecall(query); }
            catch (Exception ex) { Log.Warning("[RimTalkWatcher] 常识回望异常：" + ex.Message); return null; }
        }

        /// <summary>无 query 兼容入口（按存量分量召回）。</summary>
        public static string BuildRecallText()
        {
            return BuildRecallText(null);
        }

        // ═══ 每日 AI 结算（预算制：每游戏日至多 1 次，借单 in-flight 槽位）═══

        /// <summary>昨日流水是否值得一次结算（幂等：同一天不重复；流水 &lt; minEntries 不值得调用）。
        /// 用相等判断（而非 ≥）：网页台可手动强制结算当天，不阻塞次日日翻篇的正常结算。</summary>
        public static bool ShouldSettle(int yesterdayDay, int minEntries)
        {
            if (yesterdayDay < 0 || _lastSettledDay == yesterdayDay) return false;
            List<JournalEvent> evs = EventJournal.TakeDay(yesterdayDay);
            return evs != null && evs.Count >= minEntries;
        }

        /// <summary>
        /// 结算 user message：昨日流水清单 + 沉淀规则。无流水返回 null。
        /// 按**字符预算**截断（流水单条 ≤80 字符但长事件一条顶十条 Minor——按条数截不准）：
        /// Major/Normal 全保，Minor 从最新往回补到预算为止（消息刷屏一天能灌几十条——
        /// 不截断则结算 prompt 膨胀，还有把 meaningful 事件挤掉的反而风险）。
        /// </summary>
        private const int SettlementBudgetChars = 4000; // ≈50 条流水的 prompt 预算（AI 结算 token 可控）

        public static string BuildSettlementUserMsg(int day)
        {
            List<JournalEvent> evs = EventJournal.TakeDay(day);
            if (evs == null || evs.Count == 0) return null;

            List<JournalEvent> used = evs;
            int totalChars = 0;
            for (int i = 0; i < evs.Count; i++) totalChars += evs[i].Text != null ? evs[i].Text.Length : 0;
            if (totalChars > SettlementBudgetChars)
            {
                used = new List<JournalEvent>();
                int budget = SettlementBudgetChars;
                for (int i = 0; i < evs.Count; i++)
                {
                    if (evs[i].Weight == "Minor") continue;
                    used.Add(evs[i]); // Major/Normal 全保（预算超支也保——这些才是值得沉淀的）
                    if (evs[i].Text != null) budget -= evs[i].Text.Length;
                }
                for (int i = evs.Count - 1; i >= 0 && budget > 0; i--)
                    if (evs[i].Weight == "Minor")
                    {
                        used.Add(evs[i]);
                        if (evs[i].Text != null) budget -= evs[i].Text.Length;
                    }
            }

            StringBuilder sb = new StringBuilder();
            sb.Append("第 ").Append(day).Append(" 天的事件流水：\n");
            for (int i = 0; i < used.Count; i++)
            {
                sb.Append("· [").Append(used[i].Weight).Append("/").Append(used[i].Topic).Append("] ").Append(used[i].Text);
                if (!string.IsNullOrEmpty(used[i].Pawns)) sb.Append("（涉事：").Append(used[i].Pawns).Append("）");
                sb.Append('\n');
            }
            sb.Append("\n请从上面的事件里沉淀出值得长期记住的事（殖民地断言）：\n");
            sb.Append("1. 只挑有长期叙事价值的事（死亡、袭击、关系变化、重大转折、约定、第一次经历），日常琐事不要。\n");
            sb.Append("2. 每条不超过 40 字，陈述句，尽量带人名或派系名。不要精确数字（银币数/百分比），");
            sb.Append("但允许概数（几名袭击者、死了一人、三人受伤）——概数让后续叙事连贯。\n");
            sb.Append("3. 每行开头用【类别】标注类别，类别从 势力/性格/健康/伤亡/事件/经济/机制 里选，也可以自拟；");
            sb.Append("标注之后写断言本身。最多 3 条，一行一条，不要序号、引号或解释。\n");
            sb.Append("4. 断言必须能在上面的流水里找到依据，禁止编造。\n");
            sb.Append("5. 用与流水相同的语言书写。没有值得记的就只输出：无");
            return sb.ToString();
        }

        /// <summary>
        /// 结算结果入库：逐行解析 + 证据门控（流水里找不到依据的隔离丢弃）。
        /// 返回沉淀条数。markSettled=false = 网页台手动强制结算（不记账）——
        /// 当天结算过半截流水后，日翻篇的正式结算仍会跑全量（手动只是预览，不占幂等键）。
        /// </summary>
        public static int ApplySettlement(string reply, int settledDay, bool markSettled = true)
        {
            if (markSettled && _lastSettledDay < settledDay) _lastSettledDay = settledDay;
            if (string.IsNullOrEmpty(reply)) return 0;

            int learned = 0;
            string[] lines = reply.Replace("\r", "\n").Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string line = StripBullet(lines[i]);
                if (string.IsNullOrEmpty(line) || line.Length < 4) continue;
                if (line == "无" || line == "None" || line == "无。") break;
                // 【类别】前缀解析（结算 prompt 要求 AI 自标类别）：剥前缀入 kcat，
                // 不再一律塞"AI 沉淀"污染类别索引；AI 没标则维持旧兜底。
                string kcat = "AI 沉淀";
                if (line.Length > 2 && line[0] == '【')
                {
                    int close = line.IndexOf('】');
                    if (close > 1 && close <= 8)
                    {
                        string cat = line.Substring(1, close - 1).Trim();
                        if (!string.IsNullOrEmpty(cat)) kcat = cat;
                        line = line.Substring(close + 1).Trim();
                    }
                }
                if (string.IsNullOrEmpty(line) || line.Length < 4) continue;
                if (line.Length > MaxTextChars) line = line.Substring(0, MaxTextChars);
                if (!EventJournal.HasEvidence(settledDay, line))
                {
                    Log.Message("[RimTalkWatcher] 常识沉淀证据不足，隔离：" + line);
                    continue;
                }
                // scar 判定 = 死亡词表（ContainsDeathKeyword，单一词表来源）+ 灾难补充词
                bool scar = ContainsDeathKeyword(line)
                    || ContainsAny(line, "袭击", "毁灭", "绑架", "全灭")
                    || (line.ToLowerInvariant().Contains("destro"));
                // AI 沉淀 = 待审（草稿确认流）：入库但不注入不显示，网页台 ✓确认 / ✗丢弃 / 改字后确认；
                // 证据门控（上方 HasEvidence）已挡编造，待审再给人最终否决权。
                // mod 归属继承（第 21 轮 D2）：证据事件带 Mod 盖章 → 断言归属同 mod（P3 闭环）；
                // 无 mod 证据 → core（不臆测）。每日结算低频，逐事件滑窗成本可忽略。
                string evMod = EventJournal.EvidenceMod(settledDay, line);
                Learn(line, KPolicy.Direct, scar ? KDecay.Scar : KDecay.Normal, EventWeight.Normal, "ai", null, kcat, null, pending: true, scope: null, modId: evMod);
                learned++;
            }
            if (learned > 0) MarkDirty();
            return learned;
        }

        // ═══ 矛盾巩固（每 6 结算日一次；侧车合并只做并集永不处理矛盾——这里补 AI 裁决）═══

        /// <summary>一个互斥组：同主体的多条口径（请 AI 合并成一条权威断言）。</summary>
        public class ConsolidationGroup
        {
            public string Subject;
            public string KCat;
            public List<KnowledgeEntry> Entries = new List<KnowledgeEntry>();
        }

        /// <summary>单次巩固最多处理的组数（防 token 失控；剩下的下轮再并）。</summary>
        private const int MaxConsolidationGroups = 8;

        /// <summary>找互斥断言组：势力关系冲突（同派系多条口径）+ 性格口径冲突（同小人多条性格）。
        /// 无组返回 null。条目列表是库内引用——应用前需按文本仍在库校验（网页可能中途删）。</summary>
        public static List<ConsolidationGroup> FindContradictions()
        {
            var fac = new Dictionary<string, List<KnowledgeEntry>>(StringComparer.Ordinal);
            var per = new Dictionary<string, List<KnowledgeEntry>>(StringComparer.Ordinal);
            for (int i = 0; i < _items.Count; i++)
            {
                KnowledgeEntry e = _items[i];
                var fm = FactionPattern.Match(e.Text ?? "");
                if (fm.Success)
                {
                    string f = fm.Groups[1].Value;
                    List<KnowledgeEntry> l;
                    if (!fac.TryGetValue(f, out l)) { l = new List<KnowledgeEntry>(); fac[f] = l; }
                    l.Add(e);
                }
                else
                {
                    var pm = PersonalityPattern.Match(e.Text ?? "");
                    if (pm.Success)
                    {
                        string p = pm.Groups[1].Value;
                        List<KnowledgeEntry> l2;
                        if (!per.TryGetValue(p, out l2)) { l2 = new List<KnowledgeEntry>(); per[p] = l2; }
                        l2.Add(e);
                    }
                }
            }
            List<ConsolidationGroup> result = new List<ConsolidationGroup>();
            foreach (KeyValuePair<string, List<KnowledgeEntry>> kvp in fac)
                if (kvp.Value.Count > 1)
                    result.Add(new ConsolidationGroup { Subject = kvp.Key, KCat = "势力", Entries = kvp.Value });
            foreach (KeyValuePair<string, List<KnowledgeEntry>> kvp in per)
                if (kvp.Value.Count > 1)
                    result.Add(new ConsolidationGroup { Subject = kvp.Key, KCat = "性格", Entries = kvp.Value });
            if (result.Count > MaxConsolidationGroups) result.RemoveRange(MaxConsolidationGroups, result.Count - MaxConsolidationGroups);
            return result.Count > 0 ? result : null;
        }

        /// <summary>巩固 user message：逐组列口径 + 合并规则。组列表由 FindContradictions 提供。</summary>
        public static string BuildConsolidationUserMsg(List<ConsolidationGroup> groups)
        {
            if (groups == null || groups.Count == 0) return null;
            var sb = new StringBuilder(1024);
            sb.Append("以下每组是同一个主体在常识库里的多条口径（时间推移产生了矛盾或过时信息）。请对每组输出一条合并后的权威断言：\n");
            sb.Append("· 关系变化取最新口径（标注的天数越新越可信）；\n");
            sb.Append("· 保留仍然成立的信息，融合进一句话，不超过 40 字；\n");
            sb.Append("· 不要编造组里没有的信息；不要输出解释或寒暄。\n");
            sb.Append("按组序号逐组输出，每组一行，格式：组号|合并后的断言\n\n");
            for (int g = 0; g < groups.Count; g++)
            {
                sb.Append("组 ").Append(g + 1).Append("（").Append(groups[g].KCat)
                   .Append("·").Append(groups[g].Subject).Append("）：\n");
                for (int i = 0; i < groups[g].Entries.Count; i++)
                {
                    KnowledgeEntry e = groups[g].Entries[i];
                    sb.Append("  - ").Append(e.Text).Append("（最后记录第 ").Append(e.LastDay).Append(" 天）\n");
                }
            }
            return sb.ToString();
        }

        /// <summary>
        /// 巩固结果应用：按行序对齐组列表（宽容解析「组号|文本」），删旧纳新。
        /// 不走证据门控（素材就是库内断言本身，不是新事件）；组内条目被网页中途删除时该组跳过。
        /// 返回合并组数。
        /// </summary>
        public static int ApplyConsolidation(string reply, List<ConsolidationGroup> groups)
        {
            if (string.IsNullOrEmpty(reply) || groups == null || groups.Count == 0) return 0;
            string[] lines = reply.Replace("\r", "\n").Split('\n');
            int applied = 0;
            for (int i = 0; i < lines.Length && applied < groups.Count; i++)
            {
                string line = lines[i].Trim();
                if (string.IsNullOrEmpty(line)) continue;
                int bar = line.IndexOf('|');
                string text = bar >= 0 && bar + 1 < line.Length ? line.Substring(bar + 1).Trim() : line;
                text = NormalizeAssertion(text);
                if (string.IsNullOrEmpty(text) || text.Length < 4) continue;

                ConsolidationGroup g = groups[i];
                bool anyPresent = false;
                for (int k = _items.Count - 1; k >= 0; k--)
                    if (g.Entries.Contains(_items[k])) { _items.RemoveAt(k); anyPresent = true; }
                if (!anyPresent) continue;

                bool scar = false;
                int firstDay = int.MaxValue, lastDay = 0;
                for (int k = 0; k < g.Entries.Count; k++)
                {
                    if (g.Entries[k].Decay == KDecay.Scar) scar = true;
                    if (g.Entries[k].FirstDay < firstDay) firstDay = g.Entries[k].FirstDay;
                    if (g.Entries[k].LastDay > lastDay) lastDay = g.Entries[k].LastDay;
                }
                Learn(text, KPolicy.Direct, scar ? KDecay.Scar : KDecay.Normal,
                    EventWeight.Normal, "ai", null, g.KCat, g.Subject);
                // 合并履历写进新条目（FirstDay/LastDay 取组内极值，叙事连续性不丢）
                for (int k = _items.Count - 1; k >= 0; k--)
                    if (_items[k].Text == text)
                    {
                        _items[k].FirstDay = firstDay;
                        _items[k].LastDay = lastDay;
                        _items[k].Merged = g.Entries.Count;
                        break;
                    }
                applied++;
            }
            if (applied > 0) MarkDirty();
            return applied;
        }

        // ═══ 持久化 ═══

        public static void HardReset()
        {
            _items = new List<KnowledgeEntry>();
            _lastSettledDay = -999;
            // 第 15 轮：回收站也随新开局/读档清——原来只清 _items，新世界构造后
            // 旧世界回收站残留（可撤回条目跨世界串）。读档路径随后 LoadTrash 从侧车灌回。
            _trash = new List<KnowledgeEntry>();
            // 侧车脏标记复位：新世界空账本不应把旧世界的待写数据刷进新世界键文件
            _sidecarDirty = false;
        }

        // ═══ 侧车持久化（记忆插件 SQLite 模式的轻量版）═══
        // RimWorld 只在存档时写 Scribe——网页台改完直接退游戏会丢。侧车文件随每次
        // 变更落盘，读档时与存档数据合并（并集+取新）。
        // 存放位置：Ludeon 用户配置目录下 RimTalkWatcher/ 子目录。不放 mod 目录——
        // Steam 创意工坊更新会整体替换 mod 目录，侧车放里面等于常识库随时可能被清零。
        // 写盘走原子替换（先 .tmp 再 Replace），崩溃/掉电不会留下半个 JSON。

        private static string _userDataDir;
        private static bool _userDataDirResolved;

        /// <summary>侧车存放目录（探测一次缓存）。探测失败回退 mod 目录 Data/（旧行为）。</summary>
        private static string UserDataDir()
        {
            if (_userDataDirResolved) return _userDataDir;
            _userDataDirResolved = true;
            _userDataDir = null;
            try
            {
                // GenFilePaths.ConfigFolderPath = Ludeon 用户配置目录（mod 目录之外的玩家数据区，
                // 1.6/1.7 均存在）。反射取值：Waylith 改名风险下探测失败只会回退，不会炸。
                Type t = typeof(Verse.GenFilePaths);
                var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
                var p = t.GetProperty("ConfigFolderPath", flags);
                if (p != null) _userDataDir = p.GetValue(null, null) as string;
                else
                {
                    var f = t.GetField("ConfigFolderPath", flags);
                    if (f != null) _userDataDir = f.GetValue(null) as string;
                }
                if (!string.IsNullOrEmpty(_userDataDir))
                    _userDataDir = System.IO.Path.Combine(_userDataDir, "RimTalkWatcher");
            }
            catch { _userDataDir = null; }
            return _userDataDir;
        }

        /// <summary>
        /// 旧键迁移（用户目录内）：把「纯名字键」升级到「名字+种子」键
        /// （仅新文件不存在时拷贝，避免覆盖新数据；旧文件保留不删）。
        ///
        /// 第 16 轮修复：原来用**进程级 bool** 一次性置位——本次启动读的第一个世界迁完就置位，
        /// 之后切/读第二个世界**不再迁移**，第二个世界的旧侧车数据永远找不回。
        /// 现在按**世界键**记录（每个世界首次访问各迁一次），多世界交替读档都能各自迁移。
        ///
        /// 第 17 轮验收修正（对抗式审查）：**删除 mod 目录按名哈希迁移路径**
        /// （原 LegacyNetFxStringHash + mod 目录 Data/ 两个 TryMigrateLegacy）。
        /// 证据链（本机实测，见 OUTLINE §46）：
        ///   1. 该复刻对长度 ≡3 (mod 4) 的世界名（3/7/11 字…）抛 IndexOutOfRangeException
        ///      ——原实现先 _migratedWorlds.Add 再算哈希，异常被外层 catch 吞掉，
        ///      该世界本次启动迁移被永久跳过且不重试；
        ///   2. 复刻与桌面 .NET Framework 4.8 真值（PowerShell 5.1 宿主，跨进程稳定）
        ///      13/13 全不匹配（含 ""）——「复刻 net48/Mono 哈希」的前提不成立；
        ///   3. mod 目录遗留文件 Knowledge_46ef277e.json（11-25 21:11）经内容取证
        ///      （House of Pipkin / 沃芬军工巨企 派系名命中 0莱茵生命2 存档）
        ///      归属现存世界「天枢η|边缘幻想」——第 16 轮 §44.9「已删世界孤儿」结论有误。
        ///      真实成因：a860b57 时代（11-25 晚）游戏已是 1.7/net10，
        ///      文件名 = string.GetHashCode（Marvin 每进程随机化），**原理上不可复现**。
        ///   → 按名哈希迁移永远命中不了任何真实文件，属死代码，删除。
        ///   遗留孤儿文件只可内容取证人工恢复：46ef277e 已手工拷为
        ///   用户目录 Knowledge_44bc20ce.json（= FNV(天枢η|边缘幻想)，字节级一致）。
        ///   FNV 域内的迁移（纯名字键→名字+种子键）不受影响，保留于下。
        /// </summary>
        private static readonly HashSet<string> _migratedWorlds = new HashSet<string>();

        private static void EnsureLegacyKeysMigrated()
        {
            try
            {
                string wname = WorldIdentity.Name;
                if (string.IsNullOrEmpty(wname)) return;
                string curKey = WorldIdentity.KeyOf(wname, WorldIdentity.SeedString);
                if (_migratedWorlds.Contains(curKey)) return;
                _migratedWorlds.Add(curKey);

                string dir = UserDataDir();
                if (string.IsNullOrEmpty(dir)) return;
                string newKey = StableWorldKey(wname);
                // 第 15 轮：纯名字键 → 名字+种子键（用户目录内）。
                // 仅新键文件不存在时拷贝（不覆盖新数据）；旧文件保留不删（同名不同世界的
                // 旧桶无法归属，留着无害——新键读取永远不再碰它）。
                if (curKey != newKey)
                {
                    TryMigrateLegacy(
                        System.IO.Path.Combine(dir, "Knowledge_" + newKey + ".json"),
                        System.IO.Path.Combine(dir, "Knowledge_" + curKey + ".json"));
                    TryMigrateLegacy(
                        System.IO.Path.Combine(dir, "KnowledgeTrash_" + newKey + ".json"),
                        System.IO.Path.Combine(dir, "KnowledgeTrash_" + curKey + ".json"));
                    TryMigrateLegacy(
                        System.IO.Path.Combine(dir, "Entities_" + newKey + ".json"),
                        System.IO.Path.Combine(dir, "Entities_" + curKey + ".json"));
                }
            }
            catch { }
        }

        private static void TryMigrateLegacy(string oldPath, string newPath)
        {
            try
            {
                if (!System.IO.File.Exists(oldPath) || System.IO.File.Exists(newPath)) return;
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(newPath));
                System.IO.File.Copy(oldPath, newPath, false);
                Log.Message("[RimTalkWatcher] 常识侧车已迁移到当前世界键：" + newPath);
            }
            catch { }
        }

        private static string SidecarPath()
        {
            return SidecarFilePath("Knowledge");
        }

        /// <summary>
        /// 通用知识桶路径（第 18 轮 P1，方案 A）：全局单文件、无世界键——机制/词条类知识
        /// 「游戏如何运作」跨世界恒真，重开新世界/换存档自动共用。用户目录与 Save 桶同区。
        /// </summary>
        private static string SharedPath()
        {
            try
            {
                string dir = UserDataDir();
                return string.IsNullOrEmpty(dir) ? null : System.IO.Path.Combine(dir, "KnowledgeShared.json");
            }
            catch { return null; }
        }

        /// <summary>用户目录下世界键控的辅助持久化文件路径（实体注册表等共用）；目录不可用返回 null。</summary>
        internal static string SidecarFilePath(string baseName)
        {
            try
            {
                string dir = UserDataDir();
                if (string.IsNullOrEmpty(dir)) return null;
                // 世界隔离键（第 15 轮加固 / 第 16 轮统一到 WorldIdentity）：
                // 以**主世界**（WorldInfo）为准——同存档内多张地图（主基地/分基地/远征图）、
                // 换家放弃旧家都算同一个世界；不同存档即使撞名也是别的世界（名字+种子双分量）。
                // 键值与第 15 轮逐字符一致 → 本轮零迁移。
                string worldKey = WorldIdentity.CurrentKey;
                return System.IO.Path.Combine(dir, baseName + "_" + worldKey + ".json");
            }
            catch { return null; }
        }

        /// <summary>世界种子字符串——第 16 轮起转发 WorldIdentity（单一事实源）。</summary>
        private static string WorldSeedString()
        {
            return WorldIdentity.SeedString;
        }

        /// <summary>旧世界键（纯名字 FNV-1a，第 15 轮前的命名）——一次性迁移用。</summary>
        internal static string LegacyWorldKey(string wname)
        {
            return StableWorldKey(wname);
        }

        /// <summary>
        /// 世界名的稳定哈希（FNV-1a 32 位）——转发 WorldIdentity.StableHash。
        /// 不能用 string.GetHashCode：.NET Core 起（1.7/net10.0）字符串哈希每进程随机化，
        /// 会导致每次启动文件名都不同，LoadSidecarMerge 永远读不到旧侧车、目录堆积孤儿文件。
        /// FNV-1a 无随机化，1.6/1.7、跨进程、跨机器结果一致。
        /// </summary>
        internal static string StableWorldKey(string name)
        {
            return WorldIdentity.StableHash(name);
        }

        /// <summary>侧车落盘（延迟落盘机制：只由 FlushIfDue/SaveSidecarPublic 调用）。失败静默（不打断游戏）。
        /// 第 18 轮 P1 双桶分写：Scope=0 → 世界键桶（Knowledge_&lt;worldkey&gt;.json，现状不变）；
        /// Scope=1 → 全局 KnowledgeShared.json。_items 是两桶的并集，每次整写两文件（都很小）；
        /// SaveTag 落盘时盖章（最近所在档位，仅展示）。</summary>
        private static void SaveSidecar()
        {
            try
            {
                // 主菜单态（Find.World=null）WorldIdentity.CurrentKey="default"：此时写桶会把
                // 上一个世界留在内存里的账本倒进 Knowledge_default.json，而加载时读的是真实世界键桶
                // → 回复后账本"清空"。无世界一律不写侧车（内存数据留待回到游戏内由心跳/存档点落盘）。
                if (WorldIdentity.CurrentKey == "default") return;
                string path = SidecarPath();
                string sharedPath = SharedPath();
                if (path == null && sharedPath == null) return;
                string saveTag = WorldComp_Watcher.CurrentSaveLabel;
                var saveSb = new System.Text.StringBuilder(4096);
                var sharedSb = new System.Text.StringBuilder(1024);
                saveSb.Append("[");
                sharedSb.Append("[");
                bool firstSave = true, firstShared = true;
                for (int i = 0; i < _items.Count; i++)
                {
                    KnowledgeEntry e = _items[i];
                    if (!string.IsNullOrEmpty(saveTag)) e.SaveTag = saveTag;
                    if (e.Scope == ScopeShared) { AppendEntryJson(sharedSb, e, firstShared); firstShared = false; }
                    else { AppendEntryJson(saveSb, e, firstSave); firstSave = false; }
                }
                saveSb.Append("]");
                sharedSb.Append("]");
                if (path != null)
                {
                    System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
                    AtomicWrite(path, saveSb.ToString());
                }
                if (sharedPath != null)
                {
                    System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(sharedPath));
                    AtomicWrite(sharedPath, sharedSb.ToString());
                }
            }
            catch { }
        }

        /// <summary>网页命令成功后的即时落盘（记入/删除/纠正/范围改动等）：
        /// 用户在网页点完常立刻回主菜单，30s 心跳来不及跑——主菜单态世界键变 default，
        /// 再落盘就写错桶（加载读真实世界键 → 看起来"清空"）。这些命令低频，主线程一次写盘无性能顾虑。
        /// 与 SaveSidecarPublic 的区别：不刷实体注册表（那是存档点专属），只保证断言侧车即时正确。</summary>
        public static void FlushSidecarNow()
        {
            try
            {
                if (WorldIdentity.CurrentKey == "default") return; // 主菜单不写（守护同 SaveSidecar）
                _sidecarDirty = false;
                _sidecarLastFlushMs = Environment.TickCount;
                SaveSidecar();
            }
            catch { _sidecarDirty = true; }
        }

        /// <summary>单条断言 → 侧车 JSON 对象（Save/Shared 两桶共用一份字段；sc/mod/st 第 18 轮新增，旧解析缺省容忍）。</summary>
        private static void AppendEntryJson(System.Text.StringBuilder sb, KnowledgeEntry e, bool first)
        {
            if (!first) sb.Append(",");
            sb.Append("{\"text\":\"").Append(JsonUtil.Escape(e.Text))
               .Append("\",\"topic\":\"").Append(JsonUtil.Escape(e.Topic))
               .Append("\",\"src\":\"").Append(JsonUtil.Escape(e.SrcEvent))
               .Append("\",\"first\":").Append(e.FirstDay)
               .Append(",\"last\":").Append(e.LastDay)
               .Append(",\"policy\":\"").Append(e.Policy)
               .Append("\",\"decay\":\"").Append(e.Decay)
               .Append("\",\"rein\":").Append(e.Reinforce)
               .Append(",\"ment\":").Append(e.Mentions)
               .Append(",\"merged\":").Append(e.Merged)
               .Append(",\"kcat\":\"").Append(JsonUtil.Escape(e.KCat))
               .Append("\",\"kname\":\"").Append(JsonUtil.Escape(e.KName))
               .Append("\",\"origin\":\"").Append(JsonUtil.Escape(e.Origin))
               .Append("\",\"corr\":").Append(e.Corrected ? "true" : "false")
               .Append(",\"hid\":").Append(e.Hidden ? "true" : "false")
               .Append(",\"pin\":").Append(e.Pinned ? "true" : "false")
               .Append(",\"pnd\":").Append(e.Pending ? "true" : "false")
               .Append(",\"sc\":").Append(e.Scope)
               // sc 是数字字段，后面直接逗号接下一个键（第 1127 行旧写法多拼了一个闭合引号 → "sc":0" 坏 JSON）
               .Append(",\"mod\":\"").Append(JsonUtil.Escape(e.ModId))
               // mod/ws 是字符串值，需由下一行的前导引号闭合（最初 bug：漏闭合 → "mod":"core,"ws":" 坏 JSON）
               .Append("\",\"ws\":\"").Append(JsonUtil.Escape(e.WsId))
               .Append("\",\"st\":\"").Append(JsonUtil.Escape(e.SaveTag))
               // st 是最后一个字符串字段，闭合引号在这里补上（旧写法只有 "}" → "st":" 悬空）
               .Append("\"}");
        }

        /// <summary>原子写：先写 .tmp 再替换目标——崩溃/掉电不会留下半个 JSON
        /// （读取侧对坏文件是静默忽略，坏半个 = 丢整库）。实体注册表等辅助文件共用。</summary>
        internal static void AtomicWrite(string path, string content)
        {
            string tmp = path + ".tmp";
            System.IO.File.WriteAllText(tmp, content);
            if (System.IO.File.Exists(path)) System.IO.File.Replace(tmp, path, null);
            else System.IO.File.Move(tmp, path);
        }

        /// <summary>延迟落盘心跳（Root.Update postfix，每帧）：只有脏了才可能写，常数开销。
        /// 实体注册表等辅助数据的脏检查也搭这班车（见末尾）。</summary>
        public static void FlushIfDue()
        {
            if (_sidecarDirty)
            {
                try
                {
                    int nowMs = Environment.TickCount;
                    if (nowMs - _sidecarLastFlushMs < 30000)
                    {
                        DirectorCurator.FlushEntitiesIfDue();
                        return;
                    }
                    _sidecarLastFlushMs = nowMs;
                    _sidecarDirty = false;
                    SaveSidecar();
                    SaveTrash();
                }
                catch { _sidecarDirty = true; }
            }
            DirectorCurator.FlushEntitiesIfDue();
        }

        /// <summary>从回收站撤回（文本精确匹配；成功则回到常识库并落盘）。</summary>
        public static bool Restore(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            string t = text.Trim();
            for (int i = _trash.Count - 1; i >= 0; i--)
            {
                if (_trash[i].Text == t)
                {
                    KnowledgeEntry e = _trash[i];
                    _trash.RemoveAt(i);
                    int today = CurrentDay();
                    _items.Add(e);
                    while (_items.Count > MaxEntries) EvictOne(today);
                    MarkDirty();
                    SaveTrash();
                    return true;
                }
            }
            return false;
        }

        public static List<KnowledgeEntry> TrashItems { get { return _trash; } }

        /// <summary>回收站侧车落盘（Data/KnowledgeTrash_<世界ID>.json；撤回=移回常识库）。</summary>
        private static void SaveTrash()
        {
            try
            {
                string path = SidecarPath();
                if (path == null) return;
                path = path.Replace("Knowledge_", "KnowledgeTrash_");
                var sb = new System.Text.StringBuilder(2048);
                sb.Append("[");
                for (int i = 0; i < _trash.Count; i++)
                {
                    KnowledgeEntry e = _trash[i];
                    if (i > 0) sb.Append(",");
                    sb.Append("{\"text\":\"").Append(JsonUtil.Escape(e.Text))
                       .Append("\",\"kcat\":\"").Append(JsonUtil.Escape(e.KCat))
                       .Append("\",\"kname\":\"").Append(JsonUtil.Escape(e.KName))
                       .Append("\",\"src\":\"").Append(JsonUtil.Escape(e.SrcEvent))
                       .Append("\",\"first\":").Append(e.FirstDay)
                       .Append(",\"last\":").Append(e.LastDay)
                       .Append(",\"origin\":\"").Append(JsonUtil.Escape(e.Origin))
                       .Append("\",\"corr\":").Append(e.Corrected ? "true" : "false")
                       .Append(",\"pin\":").Append(e.Pinned ? "true" : "false")
                       .Append(",\"hid\":").Append(e.Hidden ? "true" : "false")
                       .Append(",\"pnd\":").Append(e.Pending ? "true" : "false").Append("}");
                }
                sb.Append("]");
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
                AtomicWrite(path, sb.ToString());
            }
            catch { }
        }

        /// <summary>读档时恢复回收站（LoadingVars 调用；撤回闭环跨会话可用）。</summary>
        public static void LoadTrash()
        {
            try
            {
                EnsureLegacyKeysMigrated();
                string path = SidecarPath();
                if (path == null) return;
                path = path.Replace("Knowledge_", "KnowledgeTrash_");
                if (!System.IO.File.Exists(path)) return;
                string json = System.IO.File.ReadAllText(path);
                List<string> objs = JsonUtil.SplitObjects(json);
                _trash.Clear();
                for (int i = 0; i < objs.Count; i++)
                {
                    KnowledgeEntry e = ParseEntry(objs[i]);
                    if (e == null) continue;
                    _trash.Add(e);
                }
            }
            catch { }
        }

        /// <summary>存档时侧车同步（WorldComp.ExposeData SavingVars 调用）——立即写盘并清脏标记；
        /// 实体注册表同步落盘（存档点是它最可靠的落盘时机）。</summary>
        public static void SaveSidecarPublic()
        {
            _sidecarDirty = false;
            _sidecarLastFlushMs = Environment.TickCount;
            SaveSidecar();
            SaveTrash();
            DirectorCurator.FlushEntitiesNow();
        }

        // ── 延迟落盘：写盘不再跟着每次变更同步走（战斗一波能把 SaveSidecar 连打十几次，
        // 全在主线程）。改脏标记 + 心跳统一落盘。刷新点：Root.Update 心跳（脏后 30s 内落盘）
        // + 存档时（SaveSidecarPublic）。代价：崩溃时最多丢最近 30 秒内的改动（存档点不丢）。
        private static bool _sidecarDirty;
        private static int _sidecarLastFlushMs;

        /// <summary>侧车数据变更（原 SaveSidecar 同步写点统一改这里）。</summary>
        private static void MarkDirty() { _sidecarDirty = true; }

        // ═══ 旧数据结构化补全（KCat/KName 引入前的存量条目，一次跑完落盘）═══

        /// <summary>势力断言模板：「势力 X 是敌对/盟友/中立派系」+ 可选好感度后缀。</summary>
        private static readonly System.Text.RegularExpressions.Regex FactionPattern =
            new System.Text.RegularExpressions.Regex("^势力 (.+) 是(敌对|盟友|中立)派系(（好感 (-?\\d+)）)?$");
        /// <summary>性格断言模板：「X 的性格：A、B」。</summary>
        private static readonly System.Text.RegularExpressions.Regex PersonalityPattern =
            new System.Text.RegularExpressions.Regex("^(.+) 的性格：(.+)$");

        /// <summary>
        /// 结构化补全：势力/性格模板断言 → 拆出类别+主体名；词条解释（来自📖归档）→
        /// CategoryByText/TitleByText 反查。读完档跑一次，填完即落盘（幂等）。
        /// </summary>
        public static void NormalizeLegacy()
        {
            try
            {
                int patched = 0;
                for (int i = 0; i < _items.Count; i++)
                {
                    KnowledgeEntry e = _items[i];
                    bool dirty = false;
                    // 类别更名（2026-11-26 用户定调：性格类断言统一归"角色"）——旧数据一次性迁移
                    if (e.KCat == "性格") { e.KCat = "角色"; dirty = true; }
                    // 跨存档范围补标（第 18 轮 P1，plan §7）：旧条目无显式 Scope → InferScope 补；
                    // 只补未显式定过的（ScopeExplicit=true = 网页台手动改过档/新版本写盘），幂等不覆盖玩家决定。
                    // 保守缺省 Save 已在字段默认值里；这里把 机制/词条 类存量正确升到 Shared 桶。
                    if (!e.ScopeExplicit)
                    {
                        e.Scope = InferScope(e.KCat, e.Text);
                        e.ScopeExplicit = true;
                        if (string.IsNullOrEmpty(e.ModId)) e.ModId = "core";
                        dirty = true;
                    }
                    // 工坊 ID 副键补全（第 21 轮）：v0.6.14 条目只有 mod 主键无 ws——读档时 mod 在场则补一次。
                    // mod 不在场不补（查不到），保持 null 等重装后下次读档再补；幂等（有值跳过）。
                    if (string.IsNullOrEmpty(e.WsId) && !string.IsNullOrEmpty(e.ModId) && e.ModId != "core")
                    {
                        string wid = ModGate.WorkshopIdOf(e.ModId);
                        if (wid != null) { e.WsId = wid; dirty = true; }
                    }
                    if (string.IsNullOrEmpty(e.KCat) || string.IsNullOrEmpty(e.KName))
                    {
                        var fm = FactionPattern.Match(e.Text ?? "");
                        if (fm.Success)
                        {
                            if (string.IsNullOrEmpty(e.KCat)) { e.KCat = "势力"; dirty = true; }
                            if (string.IsNullOrEmpty(e.KName)) { e.KName = fm.Groups[1].Value; dirty = true; }
                        }
                        else
                        {
                            var pm = PersonalityPattern.Match(e.Text ?? "");
                            if (pm.Success)
                            {
                                if (string.IsNullOrEmpty(e.KCat)) { e.KCat = "角色"; dirty = true; }
                                if (string.IsNullOrEmpty(e.KName)) { e.KName = pm.Groups[1].Value; dirty = true; }
                            }
                            else
                            {
                                string cat = DirectorCodex.CategoryByText(e.Text);
                                string name = DirectorCodex.TitleByText(e.Text);
                                if (!string.IsNullOrEmpty(cat) && string.IsNullOrEmpty(e.KCat)) { e.KCat = cat; dirty = true; }
                                if (!string.IsNullOrEmpty(name) && string.IsNullOrEmpty(e.KName)) { e.KName = name; dirty = true; }
                            }
                        }
                    }
                    if (dirty) patched++;
                }
                if (patched > 0) MarkDirty();
            }
            catch { }
        }

        /// <summary>
        /// 势力关系判定（角色候选卡的关系色）：查 KCat=势力 的断言，势力名精确匹配 →
        /// 返回 敌对/盟友/中立；常识库没记过该势力 → null（调用方用游戏关系兜底）。
        /// 用户定调：角色磁力贴的势力色按常识库判断，而不是直接暴露游戏全知关系。
        /// </summary>
        public static string FactionRelOf(string factionName)
        {
            if (string.IsNullOrEmpty(factionName)) return null;
            string fn = factionName.Trim();
            for (int i = 0; i < _items.Count; i++)
            {
                KnowledgeEntry e = _items[i];
                if (e.KCat != "势力" || string.IsNullOrEmpty(e.Text)) continue;
                var fm = FactionPattern.Match(e.Text);
                if (!fm.Success) continue;
                if (string.Equals(fm.Groups[1].Value.Trim(), fn, StringComparison.Ordinal))
                    return fm.Groups[2].Value; // 敌对/盟友/中立
            }
            return null;
        }

        /// <summary>侧车对象 → 条目（LoadSidecarMerge/LoadTrash 共用一份解析；残缺返回 null）。
        /// 回收站文件只存子集字段，缺失字段走各自默认。</summary>
        private static KnowledgeEntry ParseEntry(string o)
        {
            string text = JsonUtil.ExtractString(o, "text");
            if (string.IsNullOrEmpty(text)) return null;
            KnowledgeEntry s = new KnowledgeEntry();
            s.Text = text;
            s.Topic = JsonUtil.ExtractString(o, "topic") ?? "Misc";
            s.SrcEvent = JsonUtil.ExtractString(o, "src");
            s.FirstDay = JsonUtil.ExtractInt(o, "first", 0);
            s.LastDay = JsonUtil.ExtractInt(o, "last", 0);
            string policy = JsonUtil.ExtractString(o, "policy");
            s.Policy = policy == "Direct" ? KPolicy.Direct : policy == "ToneOnly" ? KPolicy.ToneOnly : KPolicy.SoftEcho;
            s.Decay = JsonUtil.ExtractString(o, "decay") == "Scar" ? KDecay.Scar : KDecay.Normal;
            s.Reinforce = JsonUtil.ExtractInt(o, "rein", 0);
            s.Mentions = JsonUtil.ExtractInt(o, "ment", 0);
            s.Merged = JsonUtil.ExtractInt(o, "merged", 0);
            s.KCat = JsonUtil.ExtractString(o, "kcat");
            s.KName = JsonUtil.ExtractString(o, "kname");
            s.Origin = JsonUtil.ExtractString(o, "origin") ?? "web";
            s.Corrected = JsonUtil.ExtractBool(o, "corr", false);
            s.Hidden = JsonUtil.ExtractBool(o, "hid", false);
            s.Pinned = JsonUtil.ExtractBool(o, "pin", false);
            s.Pending = JsonUtil.ExtractBool(o, "pnd", false);
            // 跨存档字段（第 18 轮 P1）：旧文件无 "sc" → ScopeExplicit=false，NormalizeLegacy 补标；
            // IndexOfKey 要求 "key": 带冒号，"sc" 不会误匹配 "src" 等
            s.Scope = (byte)JsonUtil.ExtractInt(o, "sc", ScopeSave);
            s.ScopeExplicit = JsonUtil.IndexOfKey(o, "sc", 0) >= 0;
            s.ModId = JsonUtil.ExtractString(o, "mod") ?? "core";
            s.WsId = JsonUtil.ExtractString(o, "ws");   // 第 21 轮副键：旧文件无 ws → null（落盘时在场则补）
            s.SaveTag = JsonUtil.ExtractString(o, "st");
            return s;
        }

        /// <summary>读档时合并侧车（存档数据为主，侧车条目并集补回：同文取新，不同文新增）。
        /// 第 18 轮 P1：Save 桶（世界键）先并入，随后通用桶（KnowledgeShared.json）并入——
        /// 同文冲突时 Save 桶优先（存档内纠正口径覆盖通用口径，plan §4）。</summary>
        public static void LoadSidecarMerge()
        {
            try
            {
                EnsureLegacyKeysMigrated();
                string path = SidecarPath();
                if (path == null || !System.IO.File.Exists(path))
                {
                    // 本世界还没 Save 桶文件也要接通用知识（新世界开局即得）；
                    // 报一声世界键——若老玩家突然见「文件不存在」，多半是世界键算错而不是没数据。
                    Log.Message("[RimTalkWatcher] 常识侧车不存在，跳过合并（世界键 " + WorldIdentity.CurrentKey + "）");
                    LoadSharedMerge();
                    return;
                }
                string json = System.IO.File.ReadAllText(path);
                List<string> objs = JsonUtil.SplitObjects(json);
                int merged = 0;
                for (int i = 0; i < objs.Count; i++)
                {
                    KnowledgeEntry s = ParseEntry(objs[i]);
                    if (s == null) continue;
                    string text = s.Text;

                    KnowledgeEntry existing = null;
                    for (int k = 0; k < _items.Count; k++)
                        if (_items[k].Text == text) { existing = _items[k]; break; }
                    if (existing == null) { _items.Add(s); merged++; }
                    else
                    {
                        // 同文取新（存档与侧车互不覆盖较新数据）
                        if (s.LastDay > existing.LastDay) existing.LastDay = s.LastDay;
                        if (s.FirstDay < existing.FirstDay) existing.FirstDay = s.FirstDay;
                        if (s.Reinforce > existing.Reinforce) existing.Reinforce = s.Reinforce;
                        if (s.Merged > existing.Merged) existing.Merged = s.Merged;
                        if (s.Corrected) existing.Corrected = true;
                    }
                }
                if (merged > 0)
                {
                    while (_items.Count > MaxEntries) EvictOne(CurrentDay());
                }
                // 读取诊断（第 19 轮）：无论合并几条都报一声——「文件在但解析 0 条」「合并 0 条（存档已有）」
                // 「文件不存在」是三种完全不同的故障，曾经全部静默，排查侧车丢失时无从下手。
                Log.Message("[RimTalkWatcher] 常识侧车读取：" + System.IO.Path.GetFileName(path)
                            + " 解析 " + objs.Count + " 条，补回 " + merged + " 条（世界键 " + WorldIdentity.CurrentKey + "）");
                LoadSharedMerge();
            }
            catch (Exception ex)
            {
                Log.Warning("[RimTalkWatcher] 常识侧车读取失败（忽略）：" + ex.Message);
            }
        }

        /// <summary>
        /// 通用桶合并（第 18 轮 P1，方案 A 全局单文件）：KnowledgeShared.json 并入注入池——
        /// 跨存档/跨世界共用「游戏如何运作」类知识。规则：
        ///   · 同文已存在（= Save 桶或存档内已有）→ **跳过**：Save 口径优先，不动存档内数据；
        ///   · 新文 → 按侧车 Scope（=Shared）入池，LastDay 保留原值（不因换存档回拨）。
        /// </summary>
        private static void LoadSharedMerge()
        {
            try
            {
                string path = SharedPath();
                if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path)) return;
                string json = System.IO.File.ReadAllText(path);
                List<string> objs = JsonUtil.SplitObjects(json);
                int merged = 0;
                for (int i = 0; i < objs.Count; i++)
                {
                    KnowledgeEntry s = ParseEntry(objs[i]);
                    if (s == null) continue;
                    bool exists = false;
                    for (int k = 0; k < _items.Count; k++)
                        if (_items[k].Text == s.Text) { exists = true; break; }
                    if (exists) continue; // Save 口径优先
                    _items.Add(s);
                    merged++;
                }
                if (merged > 0)
                {
                    while (_items.Count > MaxEntries) EvictOne(CurrentDay());
                    Log.Message("[RimTalkWatcher] 通用常识合并：跨存档共用 " + merged + " 条（KnowledgeShared.json）");
                }
            }
            catch (Exception ex)
            {
                Log.Warning("[RimTalkWatcher] 通用常识读取失败（忽略）：" + ex.Message);
            }
        }

        public static void ExposeData()
        {
            if (Scribe.mode == LoadSaveMode.LoadingVars) HardReset();
            Scribe_Collections.Look(ref _items, "watcherKnowledge", LookMode.Deep);
            Scribe_Collections.Look(ref _trash, "watcherTrash", LookMode.Deep);
            if (_trash == null) _trash = new List<KnowledgeEntry>();
            Scribe_Values.Look(ref _lastSettledDay, "watcherKSettledDay", -999);
            if (_items == null) _items = new List<KnowledgeEntry>();
        }

        // ═══ 工具 ═══

        private static int CurrentDay()
        {
            try { return RimWorld.GenDate.DaysPassed; } catch { }
            return 0;
        }

        private static string Trunc(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Trim();
            return s.Length > max ? s.Substring(0, max) + "…" : s;
        }

        /// <summary>断言归一：去首尾空白与句末标点，截断上限。</summary>
        private static string NormalizeAssertion(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return null;
            string s = raw.Trim().TrimEnd('。', '.', '！', '？', '?', '，', ',', '、', '；', ';');
            if (s.Length > MaxTextChars) s = s.Substring(0, MaxTextChars);
            return s.Trim();
        }

        /// <summary>
        /// 剥行首项目符/序号（AI 结算输出容错）。
        /// 数字只在编号模式（"1." "2、" "3)"）才剥——裸剥会把「3名袭击者攻进来」这类
        /// 以数字开头的正文啃掉第一个字（对抗性审查发现）。
        /// </summary>
        private static string StripBullet(string line)
        {
            string s = line.Trim();
            while (s.Length > 0)
            {
                char c = s[0];
                if (c == '·' || c == '-' || c == '*' || c == '•' || c == '—' || char.IsWhiteSpace(c))
                {
                    s = s.Substring(1).TrimStart();
                    continue;
                }
                if (char.IsDigit(c))
                {
                    int j = 0;
                    while (j < s.Length && char.IsDigit(s[j])) j++;
                    if (j < s.Length && (s[j] == '.' || s[j] == '、' || s[j] == ')'))
                    {
                        s = s.Substring(j + 1).TrimStart();
                        continue;
                    }
                }
                break;
            }
            return s.Trim();
        }

        private static bool ContainsAny(string text, params string[] keys)
        {
            if (string.IsNullOrEmpty(text)) return false;
            string lower = text.ToLower();
            for (int i = 0; i < keys.Length; i++)
                if (lower.Contains(keys[i])) return true;
            return false;
        }
    }
}
