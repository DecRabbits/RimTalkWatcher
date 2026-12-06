using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace RimTalkWatcher
{
    /// <summary>
    /// 任务生命周期阶段（引擎 QuestState 的纯静态投影）。
    /// 只表达引擎事实，不从标题/描述关键词倒推。
    /// </summary>
    public enum QuestStage
    {
        Unknown = 0,
        Available = 1,      // QuestState.NotYetAccepted
        Active = 2,         // QuestState.Ongoing
        Expired = 3,        // QuestState.EndedOfferExpired
        Completed = 4,      // QuestState.EndedSuccess
        Failed = 5,         // QuestState.EndedFailed
        Invalid = 6,        // QuestState.EndedInvalid
        EndedUnknown = 7,   // QuestState.EndedUnknownOutcome
        Removed = 8         // 已从 QuestManager 移除（调试/子任务清理等）
    }

    /// <summary>
    /// 从引擎 Quest 采到的只读事实。QuestLedger 不直接引用 Verse/Quest，
    /// 因此本文件可脱离游戏离线断言。
    /// </summary>
    public class QuestFacts
    {
        public int Id;
        public string Name;
        public string DefName;
        public int AppearanceTick = -1;
        public int AppearanceDay = -1;
        public int AcceptanceTick = -1;
        public int AcceptanceDay = -1;
        public int AcceptanceExpireTick = -1;
        public int CleanupTick = -1;
        public int CleanupDay = -1;
        public int ParentId;
        public int EngineState;
        public bool InitiallyAccepted;
        public bool Dismissed;
        public bool HiddenInUI;
        public bool Hidden;
        public bool HasDeadline;
        public int DeadlineTicks = -1;
    }

    /// <summary>
    /// 任务账本条目。字段全部可随存档持久化（ExposeData 在 QuestLedgerStore.cs）。
    /// 纯静态部分不依赖 Verse，方便离线断言。
    /// </summary>
    public partial class QuestRecord
    {
        public int Id;
        public string Name = "";
        public string DefName = "";
        public int AppearanceTick = -1;
        public int AppearanceDay = -1;
        public int AcceptanceTick = -1;
        public int AcceptanceDay = -1;
        public int AcceptanceExpireTick = -1;
        public int CleanupTick = -1;
        public int CleanupDay = -1;
        public int ParentId;
        public bool InitiallyAccepted;
        public bool Dismissed;
        public bool HiddenInUI;
        public bool Hidden;
        public QuestStage Stage = QuestStage.Unknown;
        public bool Seen;
        public int FirstSeenTick = -1;
        public int FirstSeenDay = -1;
        public int LastSeenTick = -1;
        public int LastSeenDay = -1;
        public int ViewCount;
        public int FirstViewTick = -1;
        public int FirstViewDay = -1;
        public int LastViewTick = -1;
        public int LastViewDay = -1;
        public List<int> RecentViews = new List<int>();
        public bool HasDeadline;
        public int DeadlineTicks = -1;
        public string LastTransition = "";
        public int LastTransitionTick = -1;
        public int LastTransitionDay = -1;
        public int MentionDay = -1;   // 导演上次提及的游戏日（配额：同一任务同一游戏日只主动提一次）
        public bool Removed;

        public bool IsNew
        {
            get { return Stage == QuestStage.Available && !Seen && !Dismissed; }
        }

        public bool IsExpired
        {
            get { return Stage == QuestStage.Expired; }
        }

        public bool IsExpiring
        {
            get
            {
                return (Stage == QuestStage.Available || Stage == QuestStage.Active)
                    && HasDeadline && DeadlineTicks > 0
                    && DeadlineTicks <= QuestLedger.ExpiryWarnTicks;
            }
        }

        public bool IsOverdue
        {
            get { return Stage == QuestStage.Active && HasDeadline && DeadlineTicks <= 0; }
        }

        public bool IsLive
        {
            get { return Stage == QuestStage.Available || Stage == QuestStage.Active; }
        }

        public bool IsEnded
        {
            get
            {
                return Stage == QuestStage.Expired || Stage == QuestStage.Completed
                    || Stage == QuestStage.Failed || Stage == QuestStage.Invalid
                    || Stage == QuestStage.EndedUnknown;
            }
        }

        /// <summary>账本展示状态（与引擎阶段解耦：New 是「未查看」的派生标记）。</summary>
        public string StatusCode
        {
            get
            {
                if (Stage == QuestStage.Removed) return "Removed";
                if (Stage == QuestStage.Expired) return "Expired";
                if (Stage == QuestStage.Completed) return "Completed";
                if (Stage == QuestStage.Failed) return "Failed";
                if (Stage == QuestStage.Invalid) return "Invalid";
                if (Stage == QuestStage.EndedUnknown) return "EndedUnknown";
                if (Dismissed) return "Dismissed";
                if (Stage == QuestStage.Available)
                {
                    if (!Seen) return "New";
                    if (IsExpiring) return "Expiring";
                    return "Available";
                }
                if (Stage == QuestStage.Active)
                {
                    if (IsExpiring) return "Expiring";
                    if (IsOverdue) return "Overdue";
                    return "Active";
                }
                return "Unknown";
            }
        }

        public string StatusZh
        {
            get { return QuestLedger.StatusZh(StatusCode); }
        }

        public int RecentViewCount(int nowTick, int windowTicks)
        {
            if (RecentViews == null) return 0;
            int count = 0;
            int floor = nowTick - windowTicks;
            for (int i = 0; i < RecentViews.Count; i++)
                if (RecentViews[i] >= floor) count++;
            return count;
        }

        public bool IsViewHot(int nowTick)
        {
            return RecentViewCount(nowTick, QuestLedger.RecentViewWindowTicks)
                >= QuestLedger.HotViewThreshold;
        }
    }

    /// <summary>
    /// 任务簿（v0.6.34）：导演侧对每个 Quest.id 的持续跟踪。
    ///
    /// 纪律：
    ///   ① 只吃引擎事实：阶段来自 Quest.State，期限来自 acceptanceExpireTick /
    ///      QuestPart_Delay，查看来自 MainTabWindow_Quests.Select——不从标题猜；
    ///   ② 「新」= 可接取且玩家尚未在任务列表点开过；玩家反复查看只提升导演关注，
    ///      不自动催接、不自动播报；
    ///   ③ 过期以引擎 EndedOfferExpired 为准；任务结束/移除同样留痕；
    ///   ④ 纯静态、无 Verse 依赖 → 可离线断言。
    /// </summary>
    public static class QuestLedger
    {
        public const int ExpiryWarnTicks = 60000;        // 1 游戏日内到期 = 即将过期
        public const int RecentViewWindowTicks = 120000; // 反复查看看最近 2 游戏日
        public const int HotViewThreshold = 3;           // 同一任务 2 日内点开 ≥3 次 = 反复查看
        public const int MissingGraceTicks = 600;        // 移除判定缓冲，防读档瞬间列表未就绪
        public const int MaxRecords = 160;

        internal static List<QuestRecord> Records = new List<QuestRecord>();

        public static int Count { get { return Records != null ? Records.Count : 0; } }

        public static void HardReset()
        {
            Records = new List<QuestRecord>();
        }

        /// <summary>读档灌回后调用：修掉旧档缺失字段，保证列表可用。</summary>
        public static void OnLoaded()
        {
            if (Records == null) Records = new List<QuestRecord>();
            for (int i = 0; i < Records.Count; i++)
            {
                QuestRecord r = Records[i];
                if (r == null) continue;
                if (r.Name == null) r.Name = "";
                if (r.DefName == null) r.DefName = "";
                if (r.RecentViews == null) r.RecentViews = new List<int>();
                if (r.LastTransition == null) r.LastTransition = "";
            }
            Prune();
        }

        public static QuestRecord Get(int id)
        {
            if (Records == null) return null;
            for (int i = 0; i < Records.Count; i++)
                if (Records[i] != null && Records[i].Id == id) return Records[i];
            return null;
        }

        /// <summary>把一帧引擎事实并入账本；返回条目（id 无效返回 null）。</summary>
        public static QuestRecord Ingest(QuestFacts facts, int nowTick, int day)
        {
            if (facts == null || facts.Id <= 0) return null;
            if (Records == null) Records = new List<QuestRecord>();

            QuestRecord r = Get(facts.Id);
            bool fresh = r == null;
            if (fresh)
            {
                r = new QuestRecord();
                r.Id = facts.Id;
                r.FirstSeenTick = nowTick;
                r.FirstSeenDay = day;
                Records.Add(r);
            }

            QuestStage oldStage = r.Stage;
            bool oldDismissed = r.Dismissed;
            bool oldHiddenInUI = r.HiddenInUI;
            bool oldRemoved = r.Removed;

            if (!string.IsNullOrEmpty(facts.Name)) r.Name = facts.Name;
            if (!string.IsNullOrEmpty(facts.DefName)) r.DefName = facts.DefName;
            if (facts.AppearanceTick > 0) r.AppearanceTick = facts.AppearanceTick;
            if (facts.AppearanceDay >= 0) r.AppearanceDay = facts.AppearanceDay;
            if (facts.AcceptanceTick >= 0)
            {
                r.AcceptanceTick = facts.AcceptanceTick;
                if (facts.AcceptanceDay >= 0) r.AcceptanceDay = facts.AcceptanceDay;
            }
            if (facts.AcceptanceExpireTick >= 0) r.AcceptanceExpireTick = facts.AcceptanceExpireTick;
            if (facts.CleanupTick >= 0)
            {
                r.CleanupTick = facts.CleanupTick;
                if (facts.CleanupDay >= 0) r.CleanupDay = facts.CleanupDay;
            }
            r.ParentId = facts.ParentId;
            r.InitiallyAccepted = facts.InitiallyAccepted;
            r.Dismissed = facts.Dismissed;
            r.HiddenInUI = facts.HiddenInUI;
            r.Hidden = facts.Hidden;
            r.Stage = StageOf(facts.EngineState);
            r.Removed = false;
            r.LastSeenTick = nowTick;
            r.LastSeenDay = day;

            // 期限：可接任务看 acceptanceExpireTick；进行中任务看引擎 QuestPart_Delay。
            if (r.Stage == QuestStage.Available && facts.AcceptanceExpireTick >= 0)
            {
                r.HasDeadline = true;
                r.DeadlineTicks = Math.Max(0, facts.AcceptanceExpireTick - nowTick);
            }
            else if (r.Stage == QuestStage.Active && facts.HasDeadline)
            {
                r.HasDeadline = true;
                r.DeadlineTicks = Math.Max(0, facts.DeadlineTicks);
            }
            else
            {
                r.HasDeadline = false;
                r.DeadlineTicks = -1;
            }

            if (fresh)
            {
                SetTransition(r, "appeared", nowTick, day);
            }
            else if (oldStage != r.Stage)
            {
                SetTransition(r, TransitionOf(r.Stage), nowTick, day);
            }
            else if (oldDismissed != r.Dismissed)
            {
                SetTransition(r, r.Dismissed ? "dismissed" : "undismissed", nowTick, day);
            }
            else if (oldHiddenInUI != r.HiddenInUI)
            {
                SetTransition(r, r.HiddenInUI ? "hidden" : "unhidden", nowTick, day);
            }
            else if (oldRemoved && !r.Removed)
            {
                SetTransition(r, "returned", nowTick, day);
            }

            Prune();
            return r;
        }

        /// <summary>玩家在任务列表点开某任务（Select 的第一次变化；重复点同一行不重复计数）。</summary>
        public static QuestRecord NoteView(int id, int nowTick, int day)
        {
            QuestRecord r = Get(id);
            if (r == null) return null;

            bool firstView = !r.Seen;
            r.Seen = true;
            r.ViewCount++;
            r.LastViewTick = nowTick;
            r.LastViewDay = day;
            if (r.FirstViewTick < 0)
            {
                r.FirstViewTick = nowTick;
                r.FirstViewDay = day;
            }

            if (r.RecentViews == null) r.RecentViews = new List<int>();
            r.RecentViews.Add(nowTick);
            // 修剪窗 = 统计窗（RecentViewWindowTicks）——旧代码硬编码 3*60000 与统计口径漂移
            int floor = nowTick - RecentViewWindowTicks;
            for (int i = r.RecentViews.Count - 1; i >= 0; i--)
                if (r.RecentViews[i] < floor) r.RecentViews.RemoveAt(i);
            while (r.RecentViews.Count > 12) r.RecentViews.RemoveAt(0);

            if (firstView && r.Stage == QuestStage.Available)
                SetTransition(r, "viewed", nowTick, day);
            return r;
        }

        /// <summary>同步结束后，把本帧不在 QuestManager 里的旧条目标为移除。</summary>
        public static void MarkMissing(int nowTick, int day, HashSet<int> seenIds)
        {
            if (Records == null) return;
            for (int i = 0; i < Records.Count; i++)
            {
                QuestRecord r = Records[i];
                if (r == null || r.Removed) continue;
                if (seenIds != null && seenIds.Contains(r.Id)) continue;
                if (r.LastSeenTick >= 0 && nowTick - r.LastSeenTick < MissingGraceTicks) continue;
                // 已结束的任务从 QuestManager 移除时保留结束结论（Expired/Completed/...），只补移除标记；
                // 未结束就消失才归为 Removed（调试移除/子任务清理等）。
                if (!r.IsEnded) r.Stage = QuestStage.Removed;
                r.Removed = true;
                SetTransition(r, "removed", nowTick, day);
            }
        }

        /// <summary>
        /// 导演上下文：只给相关/值得注意的任务，不塞完整清单。
        /// 事件正文里提到任务名，或正文带任务词，或存在新/即将过期/反复查看/刚过期，
        /// 才返回一段短背景；否则返回 null（沉默）。
        /// </summary>
        /// <summary>
        /// 导演上下文（v0.6.35 权重门控）：不强带——只有三层相关性才开口，
        /// 其余一律沉默（可以完全不带任务上下文输出）。
        ///   ① 点名：事件/玩家的话提到具体任务名 → 最强相关，直接给这一条的档案；
        ///   ② 新鲜跃迁：该任务「今天」发生引擎跃迁（接取/过期/完成/失败/忽略/移除…），
        ///      或今天跨过到期线（Expiring/Overdue）→ 提醒一次；同任务同游戏日只提一次；
        ///      「出现/玩家查看」不算新鲜跃迁——任务信与玩家动作已有别的管线播报；
        ///   ③ 询问：正文在聊任务（任务/委托/悬赏…）→ 给汇总。
        ///   八竿子打不着的日常事件不提；玩家没主动聊任务时绝不报清单、不催接。
        /// </summary>
        public static string BuildContext(string eventText, int nowTick, int maxLines)
        {
            if (Records == null || Records.Count == 0) return null;
            if (maxLines <= 0) maxLines = 1;

            int day = TickToDay(nowTick);

            // ① 点名：最强相关。
            QuestRecord match = FindMentioned(eventText);
            if (match != null)
            {
                match.MentionDay = day;
                StringBuilder named = new StringBuilder(360);
                named.Append("【任务簿】").Append(SummaryLine(nowTick));
                named.Append("\n- 相关：").Append(DetailLine(match, nowTick));
                named.Append("\n").Append(DisciplineLine());
                return named.ToString();
            }

            // ③ 询问：正文在聊任务 → 汇总 + 值得注意的条目（提及的同时记配额）。
            if (IsQuestText(eventText))
            {
                StringBuilder asked = new StringBuilder(360);
                asked.Append("【任务簿】").Append(SummaryLine(nowTick));
                AppendNotable(asked, nowTick, day, maxLines, markSpoken: true);
                asked.Append("\n").Append(DisciplineLine());
                return asked.ToString();
            }

            // ② 新鲜跃迁：今天发生的引擎状态变化 / 今天跨过到期线，每任务每天最多一次。
            List<QuestRecord> fresh = new List<QuestRecord>();
            for (int i = 0; i < Records.Count; i++)
            {
                QuestRecord r = Records[i];
                if (r == null || r.MentionDay >= day) continue;
                bool freshTransition = r.LastTransitionDay == day && FreshTransitionWorthy(r.LastTransition);
                bool threshold = (r.IsExpiring || r.IsOverdue);
                if (freshTransition || threshold) fresh.Add(r);
            }
            if (fresh.Count == 0) return null;   // 沉默：不强带，可以完全不给任务上下文

            fresh.Sort((a, b) => AttentionRank(a, nowTick).CompareTo(AttentionRank(b, nowTick)));
            StringBuilder sb = new StringBuilder(360);
            sb.Append("【任务簿】").Append(SummaryLine(nowTick));
            int shown = 0;
            for (int i = 0; i < fresh.Count && shown < Math.Min(maxLines, 3); i++)
            {
                sb.Append("\n- ").Append(DetailLine(fresh[i], nowTick));
                fresh[i].MentionDay = day;
                shown++;
            }
            sb.Append("\n").Append(DisciplineLine());
            return sb.ToString();
        }

        /// <summary>注入纪律句（v0.6.41 补防唐突措辞）：像随口知道的背景常识，不要「根据记录/我记得」。</summary>
        private static string DisciplineLine()
        {
            return "（仅作导演背景：像随口知道的背景常识那样自然带过，不要『根据记录/我记得/我的档案』这类清晰记忆的措辞；玩家没主动聊任务时不要报任务清单、不要催接；只有相关时才自然带一句。）";
        }

        /// <summary>「出现/玩家查看」由任务信与玩家动作管线播报，任务簿不抢戏；其余跃迁值得带一句。</summary>
        private static bool FreshTransitionWorthy(string code)
        {
            switch (code)
            {
                case "appeared":   // 新任务信 → OnLetter/OnChoiceLetter 已播
                case "viewed":     // 玩家自己点开 → 不用导演复述
                    return false;
                default:
                    return !string.IsNullOrEmpty(code) && code != "changed";
            }
        }

        /// <summary>tick→游戏日（60000 tick = 1 游戏日，与 GenDate 同口径）。</summary>
        private static int TickToDay(int tick)
        {
            return tick >= 0 ? tick / 60000 : -1;
        }

        /// <summary>网页导演台的任务簿 JSON（最新状态 + 汇总计数）。</summary>
        public static string BuildJson(int nowTick, int maxItems)
        {
            if (maxItems <= 0) maxItems = 1;
            int newC = 0, liveC = 0, activeC = 0, expiringC = 0, expiredC = 0, dismissedC = 0, hotC = 0;
            List<QuestRecord> sorted = new List<QuestRecord>();
            if (Records != null)
            {
                for (int i = 0; i < Records.Count; i++)
                {
                    QuestRecord r = Records[i];
                    if (r == null) continue;
                    sorted.Add(r);
                    if (r.IsNew) newC++;
                    if (r.IsLive) liveC++;
                    if (r.Stage == QuestStage.Active) activeC++;
                    if (r.IsExpiring) expiringC++;
                    if (r.IsExpired) expiredC++;
                    if (r.Dismissed && r.IsLive) dismissedC++;
                    if (r.IsViewHot(nowTick)) hotC++;
                }
            }
            sorted.Sort((a, b) => UiRank(a, nowTick).CompareTo(UiRank(b, nowTick)));

            StringBuilder sb = new StringBuilder(4096);
            sb.Append("{\"total\":").Append(sorted.Count)
              .Append(",\"new\":").Append(newC)
              .Append(",\"live\":").Append(liveC)
              .Append(",\"active\":").Append(activeC)
              .Append(",\"expiring\":").Append(expiringC)
              .Append(",\"expired\":").Append(expiredC)
              .Append(",\"dismissed\":").Append(dismissedC)
              .Append(",\"hot\":").Append(hotC)
              .Append(",\"items\":[");

            int shown = 0;
            for (int i = 0; i < sorted.Count && shown < maxItems; i++)
            {
                QuestRecord r = sorted[i];
                if (shown > 0) sb.Append(",");
                sb.Append("{\"id\":").Append(r.Id)
                  .Append(",\"name\":\"").Append(JsonUtil.Escape(r.Name)).Append("\"")
                  .Append(",\"def\":\"").Append(JsonUtil.Escape(r.DefName)).Append("\"")
                  .Append(",\"status\":\"").Append(r.StatusCode).Append("\"")
                  .Append(",\"label\":\"").Append(JsonUtil.Escape(r.StatusZh)).Append("\"")
                  .Append(",\"stage\":\"").Append(r.Stage.ToString()).Append("\"")
                  .Append(",\"live\":").Append(r.IsLive ? "true" : "false")
                  .Append(",\"new\":").Append(r.IsNew ? "true" : "false")
                  .Append(",\"expired\":").Append(r.IsExpired ? "true" : "false")
                  .Append(",\"expiring\":").Append(r.IsExpiring ? "true" : "false")
                  .Append(",\"overdue\":").Append(r.IsOverdue ? "true" : "false")
                  .Append(",\"seen\":").Append(r.Seen ? "true" : "false")
                  .Append(",\"dismissed\":").Append(r.Dismissed ? "true" : "false")
                  .Append(",\"hidden\":").Append((r.Hidden || r.HiddenInUI) ? "true" : "false")
                  .Append(",\"views\":").Append(r.ViewCount)
                  .Append(",\"viewHot\":").Append(r.IsViewHot(nowTick) ? "true" : "false")
                  .Append(",\"appDay\":").Append(r.AppearanceDay)
                  .Append(",\"accDay\":").Append(r.AcceptanceDay)
                  .Append(",\"cleanupDay\":").Append(r.CleanupDay)
                  .Append(",\"hasDeadline\":").Append(r.HasDeadline ? "true" : "false")
                  .Append(",\"deadlineDays\":").Append(r.HasDeadline
                      ? (r.DeadlineTicks / 60000.0).ToString("0.0", CultureInfo.InvariantCulture)
                      : "-1")
                  .Append(",\"lastViewDay\":").Append(r.LastViewDay)
                  .Append(",\"parent\":").Append(r.ParentId)
                  .Append(",\"trans\":\"").Append(JsonUtil.Escape(r.LastTransition)).Append("\"")
                  .Append(",\"transDay\":").Append(r.LastTransitionDay)
                  .Append("}");
                shown++;
            }
            sb.Append("],\"shown\":").Append(shown).Append("}");
            return sb.ToString();
        }

        public static string StatusZh(string code)
        {
            switch (code)
            {
                case "New": return "新任务·未查看";
                case "Available": return "可接取";
                case "Active": return "进行中";
                case "Dismissed": return "已忽略";
                case "Expiring": return "即将到期";
                case "Overdue": return "已到期限·待结算";
                case "Expired": return "已过期";
                case "Completed": return "已完成";
                case "Failed": return "已失败";
                case "Invalid": return "已失效";
                case "EndedUnknown": return "已结束·结果未知";
                case "Removed": return "已移除";
                default: return "未知";
            }
        }

        public static string TransitionZh(string code)
        {
            switch (code)
            {
                case "appeared": return "出现";
                case "viewed": return "玩家查看";
                case "accepted": return "已接取";
                case "expired": return "已过期";
                case "completed": return "已完成";
                case "failed": return "已失败";
                case "invalid": return "已失效";
                case "ended": return "已结束";
                case "dismissed": return "已忽略";
                case "undismissed": return "恢复关注";
                case "hidden": return "隐藏";
                case "unhidden": return "重新显示";
                case "removed": return "已移除";
                case "returned": return "重新出现";
                default: return code ?? "";
            }
        }

        // ═══ 内部 ═══

        private static QuestStage StageOf(int engineState)
        {
            switch (engineState)
            {
                case 0: return QuestStage.Available;      // NotYetAccepted
                case 1: return QuestStage.Active;         // Ongoing
                case 2: return QuestStage.EndedUnknown;   // EndedUnknownOutcome
                case 3: return QuestStage.Expired;        // EndedOfferExpired
                case 4: return QuestStage.Completed;      // EndedSuccess
                case 5: return QuestStage.Failed;         // EndedFailed
                case 6: return QuestStage.Invalid;        // EndedInvalid
                default: return QuestStage.Unknown;
            }
        }

        private static string TransitionOf(QuestStage stage)
        {
            switch (stage)
            {
                case QuestStage.Active: return "accepted";
                case QuestStage.Expired: return "expired";
                case QuestStage.Completed: return "completed";
                case QuestStage.Failed: return "failed";
                case QuestStage.Invalid: return "invalid";
                case QuestStage.EndedUnknown: return "ended";
                case QuestStage.Available: return "available";
                case QuestStage.Removed: return "removed";
                default: return "changed";
            }
        }

        private static void SetTransition(QuestRecord r, string code, int nowTick, int day)
        {
            r.LastTransition = code ?? "";
            r.LastTransitionTick = nowTick;
            r.LastTransitionDay = day;
        }

        private static bool IsQuestText(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            if (text.IndexOf("任务", StringComparison.Ordinal) >= 0) return true;
            if (text.IndexOf("委托", StringComparison.Ordinal) >= 0) return true;
            if (text.IndexOf("悬赏", StringComparison.Ordinal) >= 0) return true;
            if (text.IndexOf("赏金", StringComparison.Ordinal) >= 0) return true;
            if (text.IndexOf("契约", StringComparison.Ordinal) >= 0) return true;
            if (text.IndexOf("求助", StringComparison.Ordinal) >= 0) return true;
            return text.IndexOf("quest", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static QuestRecord FindMentioned(string text)
        {
            if (string.IsNullOrEmpty(text) || Records == null) return null;
            QuestRecord best = null;
            int bestLen = 0;
            for (int i = 0; i < Records.Count; i++)
            {
                QuestRecord r = Records[i];
                if (r == null || string.IsNullOrEmpty(r.Name) || r.Name.Length < 2) continue;
                if (r.Name.Length <= bestLen) continue;
                if (text.IndexOf(r.Name, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    best = r;
                    bestLen = r.Name.Length;
                }
            }
            return best;
        }

        private static string SummaryLine(int nowTick)
        {
            int live = 0, newC = 0, activeC = 0, expiringC = 0, expiredC = 0, dismissedC = 0, hotC = 0;
            if (Records != null)
            {
                for (int i = 0; i < Records.Count; i++)
                {
                    QuestRecord r = Records[i];
                    if (r == null) continue;
                    if (r.IsLive) live++;
                    if (r.IsNew) newC++;
                    if (r.Stage == QuestStage.Active) activeC++;
                    if (r.IsExpiring) expiringC++;
                    if (r.IsExpired) expiredC++;
                    if (r.Dismissed && r.IsLive) dismissedC++;
                    if (r.IsViewHot(nowTick)) hotC++;
                }
            }
            return "现存 " + live + "（新 " + newC + " / 进行中 " + activeC
                + " / 即将到期 " + expiringC + " / 已忽略 " + dismissedC
                + (hotC > 0 ? " / 反复查看 " + hotC : "") + "），已过期 " + expiredC + "。";
        }

        /// <summary>值得注意条目（询问路径用）。markSpoken=true 时把列出的条目记进当日配额。</summary>
        private static int AppendNotable(StringBuilder sb, int nowTick, int day, int maxLines, bool markSpoken)
        {
            List<QuestRecord> list = new List<QuestRecord>();
            if (Records != null)
            {
                for (int i = 0; i < Records.Count; i++)
                {
                    QuestRecord r = Records[i];
                    if (r == null) continue;
                    if (r.IsNew || r.IsExpiring || r.IsOverdue || r.IsViewHot(nowTick)
                        || r.IsExpired)
                        list.Add(r);
                }
            }
            list.Sort((a, b) => AttentionRank(a, nowTick).CompareTo(AttentionRank(b, nowTick)));
            int shown = 0;
            for (int i = 0; i < list.Count && shown < maxLines; i++)
            {
                sb.Append("\n- ").Append(DetailLine(list[i], nowTick));
                if (markSpoken) list[i].MentionDay = day;
                shown++;
            }
            if (shown == 0)
            {
                QuestRecord live = FirstLive();
                if (live != null) sb.Append("\n- 当前可关注：").Append(DetailLine(live, nowTick));
            }
            return shown;
        }

        private static QuestRecord FirstLive()
        {
            if (Records == null) return null;
            for (int i = 0; i < Records.Count; i++)
                if (Records[i] != null && Records[i].IsLive) return Records[i];
            return null;
        }

        private static string DetailLine(QuestRecord r, int nowTick)
        {
            StringBuilder sb = new StringBuilder(160);
            sb.Append("「").Append(string.IsNullOrEmpty(r.Name) ? ("任务 #" + r.Id) : r.Name).Append("」")
              .Append(r.StatusZh);
            if (r.AppearanceDay >= 0) sb.Append("，D").Append(r.AppearanceDay).Append(" 出现");
            if (r.AcceptanceDay >= 0) sb.Append("，D").Append(r.AcceptanceDay).Append(" 接取");
            if (r.HasDeadline)
            {
                sb.Append("，");
                sb.Append(r.DeadlineTicks <= 0 ? "期限已到" : "剩 " + FmtTicks(r.DeadlineTicks));
            }
            if (r.ViewCount > 0)
            {
                sb.Append("，玩家看过 ").Append(r.ViewCount).Append(" 次");
                if (r.IsViewHot(nowTick)) sb.Append("（反复查看）");
            }
            else if (r.IsNew)
            {
                sb.Append("，玩家还没点开过");
            }
            // 长期不接显形（v0.6.41）：可接任务挂 ≥2 游戏日还没人看 → 交给导演自行措辞
            if (r.Stage == QuestStage.Available && !r.Seen && r.AppearanceDay >= 0)
            {
                int held = TickToDay(nowTick) - r.AppearanceDay;
                if (held >= 2) sb.Append("，挂了 ").Append(held).Append(" 天没人接");
            }
            if (!string.IsNullOrEmpty(r.LastTransition) && r.LastTransition != "appeared"
                && r.LastTransition != "viewed")
                sb.Append("，最近变化：").Append(TransitionZh(r.LastTransition));
            return sb.ToString();
        }

        private static string FmtTicks(int ticks)
        {
            if (ticks < 0) return "无期限";
            double days = ticks / 60000.0;
            if (days >= 1.0) return days.ToString("0.#", CultureInfo.InvariantCulture) + " 天";
            int hours = ticks / 2500;
            if (hours >= 1) return hours + " 小时";
            int minutes = ticks / 60;
            return Math.Max(1, minutes) + " 分钟";
        }

        private static int AttentionRank(QuestRecord r, int nowTick)
        {
            if (r == null) return 99;
            if (r.IsNew) return 0;
            if (r.IsExpiring) return 1;
            if (r.IsOverdue) return 2;
            if (r.IsViewHot(nowTick)) return 3;
            if (r.Stage == QuestStage.Active) return 4;
            if (r.Stage == QuestStage.Available) return 5;
            if (r.IsExpired) return 6;
            if (r.IsEnded) return 7;
            if (r.Stage == QuestStage.Removed) return 9;
            return 8;
        }

        private static int UiRank(QuestRecord r, int nowTick)
        {
            if (r == null) return 999;
            int rank = AttentionRank(r, nowTick) * 10;
            // 同档内：最近活跃优先；已结束按最近变化倒序。
            int recency = r.LastTransitionTick >= 0 ? r.LastTransitionTick : r.LastSeenTick;
            if (recency > 0) rank -= (int)Math.Min(9, Math.Max(0, (nowTick - recency) / 60000));
            return rank;
        }

        private static void Prune()
        {
            if (Records == null || Records.Count <= MaxRecords) return;
            for (int i = Records.Count - 1; i >= 0 && Records.Count > MaxRecords; i--)
            {
                QuestRecord r = Records[i];
                if (r == null || (!r.IsLive && r.Stage != QuestStage.Unknown))
                    Records.RemoveAt(i);
            }
        }
    }
}
