using System;
using System.Collections.Generic;
using System.Text;
using RimWorld;
using Verse;

namespace RimTalkWatcher
{
    /// <summary>
    /// 导演策展层（知识库科学化 v2）——从 WorldComp 抽出的「记忆整理半边」：
    ///   ① 实体注册表（谁在剧本里）：小人/派系名倒排索引——评论时按涉事实体直接拉相关旧事；
    ///   ② 相关性检索：召回分 = 相关度(2 字滑窗共现) × 存量分量(Score)——评论袭击时
    ///      优先想起同派系/同人的旧事，而不是分数最高但无关的旧事；
    ///   ③ 主题分槽装填：190 字预算内每主题至多 1 条（防单主题刷屏占满回望）；
    ///   ④ 使用反馈回路：AI 回复里**真的提到**某条被注入断言 → 强化+刷新
    ///      （「被使用才耐久」——被装填 ≠ 被想起，这是记忆插件最核心的一课）。
    /// 数据层边界：账本/生命周期/合并策略在 ColonyKnowledge（数据不变式）；
    /// 本类只做策略（选谁出场、怎么装填、哪些算被使用）。未来 embedding / 外部 MCP
    /// 记忆服务 = 本类新增一个路由实现，调用方零改动。
    /// </summary>
    public static class DirectorCurator
    {
        // ═══ 实体注册表 ═══

        private static HashSet<string> _entities;          // 小人/派系名（Ordinal，去空白）
        private static bool _registryBuilt;                // 懒重建标记（新会话从流水涉事人重建）

        /// <summary>新开局/读档时重置注册表（WorldComp 构造 + ExposeData LoadingVars 调用）。
        /// 第 15 轮：原来 _registryBuilt 一旦置位永不复位——换世界后旧世界的小人/派系名
        /// 残留（墙外话题判断拿 A 世界的人名匹配 B 世界的聊天）。重置后下次 EnsureRegistry
        /// 从新世界侧车 + 新流水重建。脏标记复位防旧世界待写数据刷进新世界键文件。</summary>
        internal static void ResetRegistry()
        {
            _entities = null;
            _registryBuilt = false;
            _entitiesDirty = false;
        }

        // ── 实体注册表持久化 ──
        // 流水重建只能找回小人名（journal 全量），派系名/快照关键人重启即丢——侧车文件补上。
        // 落盘节奏与常识侧车同款：脏标记 + 心跳节流（ColonyKnowledge.FlushIfDue 搭车）+ 存档时立即。
        private static bool _entitiesDirty;
        private static int _entitiesLastFlushMs;

        /// <summary>登记一个实体名（小人/派系；幂等，≥2 字才收）。上限 32：
        /// 16 会杀掉英文派系名（如 "United Volcanos Tribes"）——实体召回的主信号
        /// （TotalScore 的实体命中）对这些派系直接失效。</summary>
        /// <summary>登记一个实体名（小人/派系；幂等，≥2 字才收）。上限 32：
        /// 16 会杀掉英文派系名（如 "United Volcanos Tribes"）——实体召回的主信号
        /// （TotalScore 的实体命中）对这些派系直接失效。
        /// v0.6.41：返回 bool = 是否「本会话首次登记」（新实体才 true）——角色卡归档的触发信号。</summary>
        public static bool RegisterEntity(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            string n = name.Trim();
            if (n.Length < 2 || n.Length > 32) return false;
            if (_entities == null) _entities = new HashSet<string>(StringComparer.Ordinal);
            if (_entities.Add(n)) { _entitiesDirty = true; return true; } // 新实体才脏（幂等重登记不触发写盘）
            return false;
        }

        /// <summary>心跳调用（Root.Update postfix 经 ColonyKnowledge.FlushIfDue 搭车）：脏了且距上次 ≥30s 才写。</summary>
        public static void FlushEntitiesIfDue()
        {
            if (!_entitiesDirty) return;
            try
            {
                int nowMs = Environment.TickCount;
                if (nowMs - _entitiesLastFlushMs < 30000) return;
                _entitiesLastFlushMs = nowMs;
                _entitiesDirty = false;
                SaveEntities();
            }
            catch { _entitiesDirty = true; }
        }

        /// <summary>立即落盘（存档点调用，SaveSidecarPublic 顺路）。</summary>
        public static void FlushEntitiesNow()
        {
            if (!_entitiesDirty) return;
            _entitiesDirty = false;
            _entitiesLastFlushMs = Environment.TickCount;
            SaveEntities();
        }

        private static void SaveEntities()
        {
            try
            {
                string path = ColonyKnowledge.SidecarFilePath("Entities");
                if (path == null || _entities == null) return;
                var sb = new System.Text.StringBuilder(256);
                sb.Append("{\"e\":[");
                bool first = true;
                foreach (string e in _entities)
                {
                    if (!first) sb.Append(",");
                    first = false;
                    sb.Append("\"").Append(JsonUtil.Escape(e)).Append("\"");
                }
                sb.Append("]}");
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
                ColonyKnowledge.AtomicWrite(path, sb.ToString());
            }
            catch { }
        }

        private static void LoadEntities()
        {
            try
            {
                string path = ColonyKnowledge.SidecarFilePath("Entities");
                if (path == null || !System.IO.File.Exists(path)) return;
                string json = System.IO.File.ReadAllText(path);
                string[] arr = JsonUtil.ExtractStringArray(json, "e");
                if (arr == null) return;
                if (_entities == null) _entities = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < arr.Length; i++) _entities.Add(arr[i]);
            }
            catch { }
        }

        /// <summary>注册表懒重建：侧车文件优先（派系名等流水重建不回的），再从流水涉事人补
        /// （读档后第一评前必然先建好）。</summary>
        private static void EnsureRegistry()
        {
            if (_registryBuilt) return;
            _registryBuilt = true;
            if (_entities == null) _entities = new HashSet<string>(StringComparer.Ordinal);
            try { LoadEntities(); } catch { }
            try
            {
                foreach (string p in EventJournal.AllPawnNames()) RegisterEntity(p);
            }
            catch { }
        }

        /// <summary>文本是否命中注册表里的任何实体名（小人/派系）——墙外话题判断用：玩家在隔窗
        /// 聊天里提到殖民地的人/势力 → 这句话在聊游戏（磨砂窗自动开窗）。零 token 纯本地。</summary>
        public static bool TextMentionsEntity(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            EnsureRegistry();
            if (_entities == null || _entities.Count == 0) return false;
            foreach (string e in _entities)
            {
                if (string.IsNullOrEmpty(e) || e.Length < 2) continue;
                if (text.IndexOf(e, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        /// <summary>文本里第一个已注册实体名（不分配列表；同题续说的主体键用）。
        /// 多个命中取最长名，避免简称抢掉全称主体。无命中返回 null。</summary>
        public static string FirstEntity(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            EnsureRegistry();
            if (_entities == null || _entities.Count == 0) return null;
            string best = null;
            foreach (string name in _entities)
            {
                if (string.IsNullOrEmpty(name) || name.Length < 2) continue;
                if (text.IndexOf(name, StringComparison.Ordinal) < 0) continue;
                if (best == null || name.Length > best.Length) best = name;
            }
            return best;
        }

        /// <summary>从文本中抽取已注册实体（断言入库时随条目持久化）。</summary>
        public static List<string> ExtractEntities(string text)
        {
            EnsureRegistry();
            var result = new List<string>();
            if (string.IsNullOrEmpty(text) || _entities.Count == 0) return result;
            foreach (string name in _entities)
            {
                if (text.IndexOf(name, StringComparison.Ordinal) >= 0) result.Add(name);
                if (result.Count >= 4) break;
            }
            return result;
        }

        // ═══ 相关性检索 + 分槽装填 ═══

        /// <summary>最近一次召回注入的断言原文（MarkUsed 消费；单 in-flight 请求安全）。</summary>
        private static List<string> _lastInjected = new List<string>();

        /// <summary>注入明细（溯源）：装填了哪条断言、召回总分、措辞分档——交接卡"为什么带这条"。</summary>
        public class RecalledItem
        {
            public string Text;
            public float Score;
            public string Policy;   // Direct/SoftEcho/ToneOnly
        }
        private static List<RecalledItem> _lastRecallDetail = new List<RecalledItem>();

        /// <summary>调用方在请求发射前快照注入清单（防补发路径重建 userMsg 时被覆盖——时序竞争防御）。</summary>
        public static List<string> SnapshotInjected()
        {
            return new List<string>(_lastInjected);
        }

        /// <summary>注入明细快照（溯源：text+score+policy，与 SnapshotInjected 同一时点）。</summary>
        public static List<RecalledItem> SnapshotRecallDetail()
        {
            return new List<RecalledItem>(_lastRecallDetail);
        }

        /// <summary>
        /// 旧事回望组装（策展主入口）：query = 当前事件文本（标题+描述，涉事人名自然在内）。
        /// 召回分 = 存量分量 × 相关度加成（与 query 的 2 字滑窗共现，无关=1.0，最多 ×2.5）；
        /// 主题分槽：每主题至多 1 条先装满 3 槽/190 字，未满再按分数补。
        /// 返回带措辞分档的注入文本（无可用断言返回 null——调用方退回 EventMemory 池）。
        /// </summary>
        public static string BuildRecall(string query)
        {
            _lastInjected = new List<string>();
            _lastRecallDetail = new List<RecalledItem>();
            if (!PlusOn()) return null; // 轻模式：plus 关闭不注入，回退 EventMemory 旧池
            int today = ColonyKnowledge.PrepareCandidates(out List<KnowledgeEntry> act);
            if (act == null || act.Count == 0) return null;

            string queryNorm = ColonyKnowledge.NormText(query, 120);
            HashSet<string> queryBi = string.IsNullOrEmpty(queryNorm)
                ? null : new HashSet<string>(ColonyKnowledge.Bigrams(queryNorm));

            // 打分：相关度 ×0.75 + 存量分量（加权和公式——scratch 竞品测试 94% vs 旧乘法 57%）
            act.Sort(delegate (KnowledgeEntry a, KnowledgeEntry b)
            {
                return TotalScore(b, today, queryNorm, queryBi).CompareTo(TotalScore(a, today, queryNorm, queryBi));
            });

            // 主题分槽：第一轮每主题 1 条（高分优先），第二轮未满 3 条/190 字按分数补
            var chosen = new List<KnowledgeEntry>();
            var perTopic = new Dictionary<string, int>(StringComparer.Ordinal);
            int used = 0;
            for (int round = 0; round < 2 && chosen.Count < 3; round++)
            {
                for (int i = 0; i < act.Count && chosen.Count < 3; i++)
                {
                    KnowledgeEntry e = act[i];
                    if (chosen.Contains(e)) continue;
                    string line = e.Text + AgedSuffix(e, today);
                    if (used + line.Length > 190) continue; // 预算内才装填
                    int cnt;
                    perTopic.TryGetValue(e.Topic, out cnt);
                    if (round == 0 && cnt >= 1) continue;   // 第一轮：每主题 1 条
                    chosen.Add(e);
                    perTopic[e.Topic] = cnt + 1;
                    used += line.Length;
                }
            }
            if (chosen.Count == 0) return null;

            // 措辞分档（mention_policy）：Direct 可自然明说 / SoftEcho 轻呼应 / ToneOnly 只剩语气
            var direct = new List<KnowledgeEntry>();
            var soft = new List<KnowledgeEntry>();
            var tone = new List<KnowledgeEntry>();
            foreach (KnowledgeEntry e in chosen)
            {
                if (e.Policy == KPolicy.Direct) direct.Add(e);
                else if (e.Policy == KPolicy.ToneOnly) tone.Add(e);
                else soft.Add(e);
                ColonyKnowledge.NoteInjected(e); // 注入记账（数据层）：Mentions++ + 被使用反馈的底账
                _lastInjected.Add(e.Text);
                _lastRecallDetail.Add(new RecalledItem
                {
                    Text = e.Text,
                    Score = TotalScore(e, today, queryNorm, queryBi),
                    Policy = e.Policy.ToString(),
                });
            }

            var sb = new StringBuilder("旧事回望（背景资料，不是新消息；冲突时以当前为准）");
            AppendSlot(sb, "。可自然提起：", direct, today);
            AppendSlot(sb, "。可轻轻呼应（不要像查档案一样复述）：", soft, today);
            AppendSlot(sb, "。只需作为语气底色（不必复述内容）：", tone, today);
            return sb.ToString();
        }

        private static string AgedSuffix(KnowledgeEntry e, int today)
        {
            int ago = today - e.LastDay;
            return ago > 0 ? "（" + ago + "天前）" : "";
        }

        private static void AppendSlot(StringBuilder sb, string lead, List<KnowledgeEntry> list, int today)
        {
            if (list == null || list.Count == 0) return;
            sb.Append(lead);
            for (int i = 0; i < list.Count; i++)
            {
                if (i > 0) sb.Append("、");
                sb.Append(list[i].Text).Append(AgedSuffix(list[i], today));
            }
        }

        /// <summary>
        /// 召回总分（scratch 竞品测试定稿：加权和公式，金标准命中率 94%，旧乘法公式仅 57%）：
        ///   = 相关度(共现 2 字组+实体命中, 上限4) × 0.75 + 存量分量(归一 0~1)
        /// 实体命中（涉事人名出现在 query 里）一次 +2——中文 bigram 对名字太弱，实体是主信号。
        /// </summary>
        private static float TotalScore(KnowledgeEntry e, int today, string queryNorm, HashSet<string> queryBi)
        {
            int shared = 0;
            if (queryBi != null && queryBi.Count > 0)
            {
                List<string> bi = ColonyKnowledge.Bigrams(ColonyKnowledge.NormText(e.Text, 60));
                for (int i = 0; i < bi.Count; i++)
                    if (queryBi.Contains(bi[i])) shared++;
            }
            if (e.Entities != null && queryNorm != null)
                for (int i = 0; i < e.Entities.Count; i++)
                    if (e.Entities[i] != null && queryNorm.IndexOf(e.Entities[i], StringComparison.Ordinal) >= 0)
                        shared += 2;
            float relN = Math.Min(shared, 4) / 4f;
            return 3f * relN + ColonyKnowledge.EntryScore(e, today) / 8.5f;
        }

        // ═══ 使用反馈回路 ═══

        /// <summary>
        /// 回执对账：AI 回复里真的提到了哪条被注入断言（与回复文本共现 ≥3 个 2 字组）
        /// → 强化+1（上限 9）+ 刷新 LastDay（被想起 = 复活）。返回命中的条数（调试用）。
        /// injectedTexts = 该次请求 BuildRecall 时捕获的注入清单（调用方随 pending 请求保存，
        /// 防止补发路径重建 userMsg 时被覆盖——单 in-flight 下的时序竞争）。
        /// </summary>
        public static int MarkUsed(string reply, List<string> injectedTexts)
        {
            if (string.IsNullOrEmpty(reply) || injectedTexts == null || injectedTexts.Count == 0) return 0;
            HashSet<string> replyBi = new HashSet<string>(ColonyKnowledge.Bigrams(ColonyKnowledge.NormText(reply, 120)));
            int hits = 0;
            for (int i = 0; i < injectedTexts.Count; i++)
            {
                bool hit = ColonyKnowledge.EntityMentioned(injectedTexts[i], reply); // 主信号：涉事人被点名
                if (!hit)
                {
                    // 兜底：无实体条目按 bigram 共现 ≥3 判（回复大段复述该旧事内容）
                    List<string> bi = ColonyKnowledge.Bigrams(ColonyKnowledge.NormText(injectedTexts[i], 60));
                    int shared = 0;
                    for (int k = 0; k < bi.Count; k++)
                        if (replyBi.Contains(bi[k])) shared++;
                    hit = shared >= 3;
                }
                if (!hit) continue;
                if (ColonyKnowledge.TouchEntry(injectedTexts[i])) hits++;
            }
            if (hits > 0 && IsDebug()) Log.Message("[RimTalkWatcher] 常识使用反馈：" + hits + " 条被回复实际提及（强化+1）");
            return hits;
        }

        private static bool IsDebug()
        {
            try { return RimTalkWatcherMod.Instance != null && RimTalkWatcherMod.Instance.Settings != null
                && RimTalkWatcherMod.Instance.Settings.debugMode; }
            catch { return false; }
        }

        /// <summary>大肥鱼plus 总开关（=网页导演台开关）：关闭即旧轻量模式——常识库不注入，
        /// 调用方（?? EventMemory.BuildRecallText）自动回退旧事件池，与 2026-11-25 之前的行为一致。</summary>
        private static bool PlusOn()
        {
            try { return RimTalkWatcherMod.Instance != null && RimTalkWatcherMod.Instance.Settings != null
                && RimTalkWatcherMod.Instance.Settings.enableWebConsole; }
            catch { return false; }
        }

        // ═══ 选材半边（从 WorldComp 抽出）：事件评论 user message 组装 ═══
        // WorldComp 只留薄壳（传评论史文本 + 捕获注入清单）；态势/瞥人/召回/资源取材全在此层。

        /// <summary>事件评论 user message（导演预算组装：核心+相关取材+限额背景，软预算 700 字符）。
        /// threadText = 同题续说的旧输出（短时窗口内同一主体才有值，进相关取材区）。</summary>
        public static string BuildEventUserMessage(string eventType, string description, string extraContext,
            ColonySnapshot snap, string commentHistoryText, string threadText)
        {
            string situation = "人口" + snap.population + "，武装" + snap.armedPawns
                + "，季节" + snap.season + "，" + NaturalDesc.Temperature(snap.temperature)
                + "（背景参考，勿主动提及）";

            // 涉事人一瞥：优先本主题最近记名的 Pawn（导演方向感），无则不瞥（省 token，
            // 深读已在 extraContext 里逐人给状态时不再瞥——同一人两份档案 = 重复 token）
            string glance = null;
            bool hasDeepDetail = !string.IsNullOrEmpty(extraContext)
                && extraContext.Contains("涉事角色当前状态");
            if (!hasDeepDetail)
            {
                CommentTopic topic = TopicHeat.Classify(eventType + " " + description);
                Pawn topicPawn = TopicHeat.PickTopicPawn(topic);
                if (topicPawn != null)
                    glance = RimContextReader.GetPawnContextShort(topicPawn);
            }

            // 常识断言回望（策展层：相关性检索+主题分槽）优先；无断言退回内存回望池（旧机制）。
            // 待决信件不拿正文里的袭击词去翻旧账（否则「Y 曾袭击过」会被当成这次要打），只按标记查。
            string query = ChoiceLetterGuard.IsPending(eventType, description, extraContext)
                ? ChoiceLetterGuard.Marker : (eventType + " " + description);
            string recall = ColonyKnowledge.BuildRecallText(query) ?? EventMemory.BuildRecallText();

            return ContextDirector.BuildEventMessage(
                eventType, description, extraContext,
                situation,
                GetRelevantResources(eventType, description, extraContext),
                glance,
                snap.recentEvents,
                recall,
                commentHistoryText,
                AlertTracker.Snapshot(),
                eventType, description, threadText);
        }

        /// <summary>按事件标题/描述关键词，返回相关资源概况文本（无匹配返回 null）。
        /// v0.6.32：待决信件（标记可能只在正文/上下文里）不取武备——选项里的袭击是假设，
        /// 「相关武备：武器 X / 药品 Y」会诱导 AI 给出「快组织防御」式误报。</summary>
        public static string GetRelevantResources(string eventType, string description, string extraContext = null)
        {
            if (ChoiceLetterGuard.IsPending(eventType, description, extraContext)) return null;
            string combined = (eventType + " " + description).ToLower();
            Map map = Find.CurrentMap;
            if (map == null) return null;

            // 采矿/深钻 → 矿石库存
            if (HasKeyword(combined, "采矿", "挖矿", "深钻", "采石", "矿脉", "钻探"))
                return "相关资源：钢 " + CountOf("Steel") + " / 零件 "
                    + CountOf("Component") + " / 玻璃钢 " + CountOf("Plasteel");

            // 制作/锻造/裁缝 → 原料 + 活跃订单
            if (HasKeyword(combined, "制作", "锻造", "裁缝", "建造", "加工", "craft", "制造"))
                return "相关资源：布料 " + CountOf("Cloth") + " / 木材 "
                    + CountOf("WoodLog") + " / 钢 " + CountOf("Steel")
                    + " / 活跃订单 " + CountBills();

            // 袭击/战斗 → 武备
            if (HasKeyword(combined, "袭击", "突袭", "伏击", "战斗", "攻打", "raid"))
                return "相关武备：武器 " + CountWeapons() + " / 护甲 "
                    + CountApparel() + " / 药品 " + CountOf("Medicine");

            // 衣服/温度 → 衣物库存
            if (HasKeyword(combined, "衣服", "衣", "寒冷", "隔热", "冻", "apparel"))
                return "相关衣物：布料 " + CountOf("Cloth") + " / 衣物共 "
                    + CountApparel() + " 件";

            // 伤病 → 医疗
            if (HasKeyword(combined, "疾病", "伤", "感染", "瘟疫", "中毒", "disease"))
                return "相关医疗：药品 " + CountOf("Medicine") + " / 医生 "
                    + CountDoctors() + " 人";

            // 食物 → 食品存量
            if (HasKeyword(combined, "饥饿", "食物", "营养", "餐", "food", "meal"))
                return "相关食品：储量 " + (map.resourceCounter.TotalHumanEdibleNutrition
                    + map.resourceCounter.TotalHumanBabyEdibleNutrition).ToString("F1")
                    + " 天 / 料理 " + (CountOf("MealSimple") + CountOf("MealFine")
                    + CountOf("MealLavish")) + " 份";

            return null;
        }

        private static bool HasKeyword(string text, params string[] keywords)
        {
            if (string.IsNullOrEmpty(text)) return false;
            for (int i = 0; i < keywords.Length; i++)
                if (text.Contains(keywords[i])) return true;
            return false;
        }

        // ── 资源采集辅助（一次 CountOf = O(1) 字典查找） ──

        private static int CountOf(string defName)
        {
            Map map = Find.CurrentMap;
            if (map == null) return 0;
            // 1.7/Waylith 下部分 def 名不存在（如 Component），Named 会刷 ERROR——静默查不到按 0 处理
            ThingDef def = DefDatabase<ThingDef>.GetNamedSilentFail(defName);
            if (def == null) return 0;
            Dictionary<ThingDef, int> counts = map.resourceCounter.AllCountedAmounts;
            if (counts == null) return 0;
            int result;
            if (counts.TryGetValue(def, out result)) return result;
            return 0;
        }

        private static int CountWeapons()
        {
            Map map = Find.CurrentMap;
            if (map == null) return 0;
            // ThingsInGroup 按类目索引取（O(类目)），不再 O(全图 Things) 全量遍历
            List<Thing> list = map.listerThings.ThingsInGroup(ThingRequestGroup.Weapon);
            return list != null ? list.Count : 0;
        }

        private static int CountApparel()
        {
            Map map = Find.CurrentMap;
            if (map == null) return 0;
            List<Thing> list = map.listerThings.ThingsInGroup(ThingRequestGroup.Apparel);
            return list != null ? list.Count : 0;
        }

        private static int CountBills()
        {
            Map map = Find.CurrentMap;
            if (map == null) return 0;
            int c = 0;
            // 1.7 没有 WorkTable 独立类目——退一级用人工建筑组（远小于全图 Things），再过滤工作台
            List<Thing> tables = map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial);
            if (tables != null)
                for (int i = 0; i < tables.Count; i++)
                {
                    Building_WorkTable wt = tables[i] as Building_WorkTable;
                    if (wt != null && wt.billStack != null)
                        c += wt.billStack.Count;
                }
            return c;
        }

        private static int CountDoctors()
        {
            Map map = Find.CurrentMap;
            if (map == null) return 0;
            int c = 0;
            foreach (Pawn p in map.mapPawns.FreeColonists)
            {
                if (p.skills != null && p.skills.GetSkill(SkillDefOf.Medicine).Level >= 6)
                    c++;
            }
            return c;
        }
    }
}
