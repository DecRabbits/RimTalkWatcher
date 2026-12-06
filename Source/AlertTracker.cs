using System;
using System.Collections.Generic;
using System.Text;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimTalkWatcher
{
    /// <summary>
    /// 活跃警报跟踪：由 Harmony Patch（AlertsReadout.CheckAddOrRemoveAlert Postfix）维护。
    /// 激活时记入事件日志（同类 10 分钟冷却防刷屏），Snapshot() 供评论附带「当前警报」行。
    /// 零反射、零轮询——Patch 增删即为实时状态。
    ///
    /// 第 33 轮（v0.6.22）「激活滞回」：判「首次激活」的键从 **引用相等** 改为 **类型+标签**。
    /// 根因：RimWorld 相当一部分警报（圈养动物饥饿/需要治疗等）引擎**每 tick new 一个新实例**
    /// 塞进 CheckAddOrRemoveAlert——引用比较对这类警报恒等于「首次激活」→ 每 tick 一次
    /// AddInterest(+1)/TopicHeat/Memorize 副作用重放（评论虽被 SameEventReady 挡住，
    /// 旁挂副作用全放行）→ 兴趣分恒满、话题热度钉死、时间线灌噪声 = 「常驻低级警报高心跳」。
    /// 滞回窗：解除后 &lt;5000 tick（~1.4 游戏小时）重现 = 阈值边缘闪烁（喂一口动物就灭），
    /// 不算新激活；真·隔夜复燃（&gt;滞回窗）照常放行。实例引用始终刷新为最新，
    /// 深读（BuildDetail）按 key 缓存、随解除失效。
    ///
    /// 深读（鼠标悬停详情 + 涉事角色）：Alert.GetExplanation() 就是悬停浮窗的完整正文
    /// （含涉事人名与处理办法）；Alert.GetReport() 的 culprits 是「这是谁的问题」——
    /// 通用遍历 + 常见警报子类强类型名单（需要治疗/救援/挨饿/失温/疲惫等）。
    /// 深读只在评论真正触发时做一次（低频），不在每 tick 的 SetActive 里做（性能约束）。
    /// </summary>
    public static class AlertTracker
    {
        // key = 警报「类型名|清洗后标签」；value = 最新实例（引擎可能每 tick 换新实例，引用只作数据源不作身份）
        private static readonly Dictionary<string, Alert> _byKey = new Dictionary<string, Alert>();
        // 对外只读视图（EngineFacts 等按 List 消费）。**惰性重建**：SetActive 高频（每 tick 换实例），
        // 读侧（Snapshot/ActiveCount/ActiveAlerts）低频（快照 250 tick、评论更低）——脏标记 + 读时重建，
        // 避免每次 SetActive 都 O(n) 重建视图（原实现 = O(n²)/tick 浪费）。
        private static readonly List<Alert> _active = new List<Alert>();
        private static bool _viewDirty = false;
        private static readonly Dictionary<string, int> _lastLoggedTick = new Dictionary<string, int>();
        private static readonly Dictionary<string, int> _removedAtTick = new Dictionary<string, int>();
        private static readonly Dictionary<string, string> _detailCache = new Dictionary<string, string>();
        private const int LogCooldownTicks = 10 * 60 * 60; // 10 分钟
        private const int DetailCacheCap = 64;             // 缓存条数上限（防同类新实例长期累积）
        private const int MaxCulpritPawns = 3;             // 涉事角色最多列 3 人
        private const int MaxExplanationChars = 400;       // 悬停正文截断（省 token）
        private const int FlickerHysteresisTicks = 5000;   // 解除后 5000 tick 内重现 = 闪烁，不算新激活

        /// <summary>
        /// 警报激活（CheckAddOrRemoveAlert Postfix 调）。
        /// 返回 bool = 是否「真·首次激活」（该「类型+标签」从无到有，或解除超过滞回窗后重新出现）——
        /// 供 Patch 仅在真新激活时进入评论管线与旁挂副作用（AddInterest/TopicHeat/Memorize）。
        /// 每 tick 换实例的常驻警报、阈值边缘闪烁的警报：刷新实例引用但返回 false（零副作用）。
        /// </summary>
        public static bool SetActive(Alert alert)
        {
            if (alert == null) return false;
            string key = KeyOf(alert);
            if (key == null) return false;

            int curTick = SafeTick();
            bool first;
            if (_byKey.ContainsKey(key))
            {
                first = false;                       // 已在活跃集：换实例（引擎 tick 重建），非新激活
            }
            else
            {
                int removedAt;
                first = !(_removedAtTick.TryGetValue(key, out removedAt)
                          && curTick - removedAt < FlickerHysteresisTicks);  // 滞回窗内重现 = 闪烁
            }
            _byKey[key] = alert;                     // 实例引用刷新（深读/解除都按最新实例）
            _viewDirty = true;

            // 记入事件日志（同类冷却防刷屏）——闪烁/换实例也走此冷却，本就幂等
            string label = SafeLabel(alert);
            if (!string.IsNullOrEmpty(label))
            {
                int last;
                if (_lastLoggedTick.TryGetValue(label, out last) && curTick - last < LogCooldownTicks)
                    return first;
                _lastLoggedTick[label] = curTick;
                // 语义：警报 = 殖民地内部待办提醒（自家事务面板），不是外来事件——
                // 事件日志里也叫「内部警报」，防 AI 把「衣衫褴褛」之类读成外部人员到访
                WatcherEventLog.Add("内部警报：" + label);
            }
            return first;
        }

        /// <summary>警报解除（CheckAddOrRemoveAlert Postfix 调，或不再激活时）。</summary>
        public static void Remove(Alert alert)
        {
            if (alert == null) return;
            string key = KeyOf(alert);
            if (key == null || !_byKey.ContainsKey(key)) return;
            _byKey.Remove(key);
            _removedAtTick[key] = SafeTick();        // 滞回窗起点
            if (_removedAtTick.Count > 128) _removedAtTick.Clear(); // 卫生封顶（mod 奇标签防累积）
            _detailCache.Remove(key);                // 解除即失效，重激活时重读（涉事名单可能已变）
            _viewDirty = true;
        }

        /// <summary>当前活跃警报数（供兴趣分加成——警报多说明有事可聊）。</summary>
        public static int ActiveCount()
        {
            EnsureView();
            return _active.Count;
        }

        /// <summary>
        /// Critical 级活跃警报数（v0.6.38）：引擎 AlertPriority.Critical（红脉冲顶置警报——
        /// 有人倒地待救/敌人正在进攻一类「正在发生」的事故）。常驻待办（缺研究项目/衣物破旧）
        /// 是 Medium/High，不计入——网页监护仪的「危机」判据用这个，别拿总数当危机。
        /// </summary>
        public static int CriticalCount()
        {
            EnsureView();
            int n = 0;
            for (int i = 0; i < _active.Count; i++)
            {
                try { if (_active[i] != null && _active[i].Priority == AlertPriority.Critical) n++; }
                catch { }
            }
            return n;
        }

        /// <summary>
        /// 活跃警报只读视图（白嫖层 EngineFacts 用：从引擎算好的悬停文案里取结论）。
        /// 返回内部列表本体以免每次分配——**调用方只许读，不许改**。
        /// </summary>
        public static List<Alert> ActiveAlerts
        {
            get { EnsureView(); return _active; }
        }

        /// <summary>当前警报快照（≤3 条，无则 null）。标题自带语义框架：内部待办，非外来事件。</summary>
        public static string Snapshot()
        {
            EnsureView();
            if (_active.Count == 0) return null;
            string result = "当前内部警报（殖民地自家事务面板：物资短缺/待维护/衣物破旧等"
                + "待办提醒，非外来事件）：";
            int shown = 0;
            for (int i = 0; i < _active.Count && shown < 3; i++)
            {
                string label = SafeLabel(_active[i]);
                if (string.IsNullOrEmpty(label)) continue;
                if (shown > 0) result += "、";
                result += label;
                shown++;
            }
            return shown > 0 ? result : null;
        }

        private static string SafeLabel(Alert alert)
        {
            try { return EventJournal.CleanCountSuffix(alert.Label); }
            catch { return null; }
        }

        /// <summary>身份键 = 类型全名|清洗后标签（聚合计数剥离）。失败 null（调用方跳过）。</summary>
        private static string KeyOf(Alert alert)
        {
            try
            {
                string label = EventJournal.CleanCountSuffix(alert.Label);
                if (string.IsNullOrEmpty(label)) return null;
                return alert.GetType().FullName + "|" + label;
            }
            catch { return null; }
        }

        private static int SafeTick()
        {
            try { return Find.TickManager != null ? Find.TickManager.TicksGame : 0; } catch { return 0; }
        }

        /// <summary>惰性重建对外 List 视图：仅脏时（增/删实例）重建一次，读侧共享。</summary>
        private static void EnsureView()
        {
            if (!_viewDirty) return;
            _viewDirty = false;
            _active.Clear();
            foreach (KeyValuePair<string, Alert> kv in _byKey)
                if (kv.Value != null) _active.Add(kv.Value);
        }

        // ──────────────────────────────────────────────
        //  深读：悬停详情 + 涉事角色（仅评论触发时调，低频）
        // ──────────────────────────────────────────────

        /// <summary>
        /// 警报完整情报（评论 extraContext 用）：
        /// 悬停浮窗正文（游戏原文，含涉事人名与处理办法）+ 涉事角色实时状态。
        /// 同一「类型+标签」键激活期内缓存；解除后重激活会重读（涉事名单可能已变）。
        /// 失败降级为 null（只剩标题）。
        /// </summary>
        public static string BuildDetail(Alert alert)
        {
            if (alert == null) return null;
            string key = KeyOf(alert);
            if (key == null) return null;
            string cached;
            if (_detailCache.TryGetValue(key, out cached)) return cached;

            string detail = null;
            try
            {
                StringBuilder sb = new StringBuilder();

                // ① 悬停浮窗正文：GetExplanation() 就是鼠标放上去那段
                //    （如「以下人员需要接受治疗…- 哈林 需要将他们送到一张医疗床上…」）
                try
                {
                    string expl = alert.GetExplanation().Resolve();
                    if (!string.IsNullOrEmpty(expl))
                    {
                        expl = expl.Replace("\r", "").Trim();
                        if (expl.Length > MaxExplanationChars)
                            expl = expl.Substring(0, MaxExplanationChars) + "…";
                        sb.Append("警报面板原文（悬停详情）：\n").Append(expl);
                    }
                }
                catch { }

                // ② 涉事角色：这是谁的问题 → 逐人给实时状态
                int totalPawns;
                List<Pawn> pawns = CollectCulpritPawns(alert, out totalPawns);
                if (pawns.Count > 0)
                {
                    if (sb.Length > 0) sb.Append("\n\n");
                    sb.Append("涉事角色当前状态（是谁的问题就盯着谁说）：");
                    for (int i = 0; i < pawns.Count; i++)
                    {
                        sb.Append("\n").Append(RimContextReader.GetPawnAlertContext(pawns[i]));
                    }
                    if (totalPawns > pawns.Count)
                        sb.Append("\n（另有更多涉事人员未列出）");
                }

                if (sb.Length > 0) detail = sb.ToString();
            }
            catch { detail = null; }

            // 缓存防爆：条目过多时整体清空（都是激活中的键，重建成本低）
            if (_detailCache.Count >= DetailCacheCap) _detailCache.Clear();
            _detailCache[key] = detail;
            return detail;
        }

        /// <summary>涉事 Pawn 公开入口（导演按主题记名用）。≤3 人，失败空列表。</summary>
        public static List<Pawn> GetCulpritPawns(Alert alert)
        {
            int total;
            return CollectCulpritPawns(alert, out total);
        }

        /// <summary>
        /// 涉事 Pawn 收集：统一走公开的 GetReport().AllCulprits。
        /// 已验证（反射 1.7 程序集）：各子类的强类型名单（NeedingColonists 等）是私有属性，
        /// 但 GetReport() 是公开虚方法，子类重写时把同一批名单塞进 culprits——
        /// 需要治疗/救援/挨饿/失温/疲惫/衣衫褴褛等「人的问题」全覆盖，DLC/mod 警报也通用。
        /// </summary>
        private static List<Pawn> CollectCulpritPawns(Alert alert, out int totalPawns)
        {
            List<Pawn> result = new List<Pawn>();
            totalPawns = 0;
            try
            {
                AlertReport report = alert.GetReport();
                if (!report.AnyCulpritValid) return result;
                foreach (GlobalTargetInfo t in report.AllCulprits)
                {
                    Pawn p = t.Pawn;
                    if (p == null || p.Destroyed) continue;
                    totalPawns++;
                    if (result.Count < MaxCulpritPawns && !result.Contains(p))
                        result.Add(p);
                }
            }
            catch { }
            return result;
        }
    }
}