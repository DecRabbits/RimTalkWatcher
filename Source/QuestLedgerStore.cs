using System;
using System.Collections.Generic;
using RimWorld;
using Verse;

namespace RimTalkWatcher
{
    /// <summary>
    /// QuestRecord 的存档序列化。纯静态账本本体在 QuestLedger.cs，
    /// 这里单独放 Verse 依赖，保证离线断言工程可以只编译纯逻辑。
    /// </summary>
    public partial class QuestRecord : IExposable
    {
        public void ExposeData()
        {
            Scribe_Values.Look(ref Id, "id", 0);
            Scribe_Values.Look(ref Name, "name", null);
            Scribe_Values.Look(ref DefName, "def", null);
            Scribe_Values.Look(ref AppearanceTick, "appTick", -1);
            Scribe_Values.Look(ref AppearanceDay, "appDay", -1);
            Scribe_Values.Look(ref AcceptanceTick, "accTick", -1);
            Scribe_Values.Look(ref AcceptanceDay, "accDay", -1);
            Scribe_Values.Look(ref AcceptanceExpireTick, "expTick", -1);
            Scribe_Values.Look(ref CleanupTick, "cleanTick", -1);
            Scribe_Values.Look(ref CleanupDay, "cleanDay", -1);
            Scribe_Values.Look(ref ParentId, "parent", 0);
            Scribe_Values.Look(ref InitiallyAccepted, "initAcc", false);
            Scribe_Values.Look(ref Dismissed, "dismissed", false);
            Scribe_Values.Look(ref HiddenInUI, "hiddenUI", false);
            Scribe_Values.Look(ref Hidden, "hidden", false);
            Scribe_Values.Look(ref Stage, "stage", QuestStage.Unknown);
            Scribe_Values.Look(ref Seen, "seen", false);
            Scribe_Values.Look(ref FirstSeenTick, "fsTick", -1);
            Scribe_Values.Look(ref FirstSeenDay, "fsDay", -1);
            Scribe_Values.Look(ref LastSeenTick, "lsTick", -1);
            Scribe_Values.Look(ref LastSeenDay, "lsDay", -1);
            Scribe_Values.Look(ref ViewCount, "views", 0);
            Scribe_Values.Look(ref FirstViewTick, "fvTick", -1);
            Scribe_Values.Look(ref FirstViewDay, "fvDay", -1);
            Scribe_Values.Look(ref LastViewTick, "lvTick", -1);
            Scribe_Values.Look(ref LastViewDay, "lvDay", -1);
            Scribe_Collections.Look(ref RecentViews, "recentViews", LookMode.Value);
            Scribe_Values.Look(ref HasDeadline, "hasDeadline", false);
            Scribe_Values.Look(ref DeadlineTicks, "deadlineTicks", -1);
            Scribe_Values.Look(ref LastTransition, "lastTrans", null);
            Scribe_Values.Look(ref LastTransitionTick, "lastTransTick", -1);
            Scribe_Values.Look(ref LastTransitionDay, "lastTransDay", -1);
            Scribe_Values.Look(ref MentionDay, "menDay", -1);
            Scribe_Values.Look(ref Removed, "removed", false);

            if (RecentViews == null) RecentViews = new List<int>();
            if (Name == null) Name = "";
            if (DefName == null) DefName = "";
            if (LastTransition == null) LastTransition = "";
        }
    }

    /// <summary>
    /// 任务账本的引擎侧接线：存档持久化 + 低频同步 + Select 查看记账。
    /// 所有引擎访问都包 try/catch，账本失败不影响游戏。
    /// </summary>
    internal static class QuestLedgerStore
    {
        private static bool _warned;
        private static int _lastRealSyncMs = int.MinValue;

        /// <summary>
        /// 真实时间节流同步（Patch_RootUpdateDirectorPulse 调用）：游戏暂停时 WorldComponentTick
        /// 停跑、TicksGame 不前进，tick 节流条件永假——接受/忽略后账本会冻结到恢复运行。
        /// 这里按墙钟每 2 秒补一次，让暂停态下网页任务簿与导演上下文仍然跟上。
        /// </summary>
        public static void SyncIfDue()
        {
            int nowMs = Environment.TickCount;
            if (_lastRealSyncMs != int.MinValue && nowMs - _lastRealSyncMs < 2000) return;
            _lastRealSyncMs = nowMs;
            try
            {
                if (Find.TickManager == null) return;
                int day = 0;
                try { day = GenDate.DaysPassed; } catch { }
                Sync(Find.TickManager.TicksGame, day);
            }
            catch { }
        }

        public static void ExposeData()
        {
            if (Scribe.mode == LoadSaveMode.LoadingVars) QuestLedger.HardReset();
            Scribe_Collections.Look(ref QuestLedger.Records, "watcherQuests", LookMode.Deep);
            if (Scribe.mode == LoadSaveMode.LoadingVars) QuestLedger.OnLoaded();
        }

        /// <summary>低频把 QuestManager 的现存任务并进账本（WorldComponentTick 调用）。
        /// 对抗性验收优化（v0.6.40）：复用 QuestFacts/HashSet 实例——长存档 allQuests 可达数百条，
        /// 旧实现每 2 秒全量分配一次（GC 压力）。Ingest 只读 facts 不持有引用 → 复用安全。</summary>
        private static readonly HashSet<int> _syncSeen = new HashSet<int>();
        private static readonly QuestFacts _syncFacts = new QuestFacts();

        public static void Sync(int nowTick, int day)
        {
            try
            {
                if (Find.QuestManager == null) return;
                List<Quest> quests = Find.QuestManager.QuestsListForReading;
                if (quests == null) return;

                _syncSeen.Clear();
                for (int i = 0; i < quests.Count; i++)
                {
                    Quest q = quests[i];
                    if (q == null) continue;
                    _syncSeen.Add(q.id);
                    QuestRecord r = QuestLedger.Ingest(BuildFacts(q, day, _syncFacts), nowTick, day);
                    // v0.6.41：本帧发生跃迁 → 任务簿自动归档进常识库（过期未接/完成/失败/任务链）
                    if (r != null && r.LastTransitionTick == nowTick) ArchiveQuestTransition(r, day);
                }
                QuestLedger.MarkMissing(nowTick, day, _syncSeen);
            }
            catch (Exception ex)
            {
                if (!_warned)
                {
                    _warned = true;
                    Log.Warning("[RimTalkWatcher] 任务簿同步失败（后续静默）：" + ex.Message);
                }
            }
        }

        /// <summary>玩家在任务列表点开某任务——由 MainTabWindow_Quests.Select 的 Prefix 调用。</summary>
        public static void NoteView(Quest quest)
        {
            try
            {
                if (quest == null) return;
                int tick = Find.TickManager != null ? Find.TickManager.TicksGame : 0;
                int day = 0;
                try { day = GenDate.DaysPassed; } catch { }
                QuestLedger.Ingest(BuildFacts(quest, day), tick, day);
                QuestLedger.NoteView(quest.id, tick, day);
            }
            catch { }
        }

        public static QuestFacts BuildFacts(Quest q, int day, QuestFacts f = null)
        {
            if (f == null) f = new QuestFacts();
            f.Id = q.id;
            f.Name = q.name;
            f.DefName = q.root != null ? q.root.defName : null;
            f.AppearanceTick = q.appearanceTick;
            f.AppearanceDay = DayAt(q.appearanceTick);
            f.AcceptanceTick = q.acceptanceTick;
            f.AcceptanceDay = DayAt(q.acceptanceTick);
            f.AcceptanceExpireTick = q.acceptanceExpireTick;
            f.CleanupTick = q.cleanupTick;
            f.CleanupDay = DayAt(q.cleanupTick);
            f.ParentId = q.parent != null ? q.parent.id : 0;
            f.InitiallyAccepted = q.initiallyAccepted;
            f.Dismissed = q.dismissed;
            f.HiddenInUI = q.hiddenInUI;
            f.Hidden = q.hidden;
            f.EngineState = (int)q.State;

            // 可接任务的期限是 acceptanceExpireTick；进行中任务看 QuestPart_Delay。
            // 只认 isBad != false 且 expiryInfoPart 非空的延迟——与引擎 UI 的到期口径一致。
            if (q.State == QuestState.NotYetAccepted && q.acceptanceExpireTick >= 0)
            {
                f.HasDeadline = true;
                f.DeadlineTicks = q.TicksUntilExpiry;
            }
            else if (q.State == QuestState.Ongoing)
            {
                int ticksLeft;
                if (TryGetBadDelay(q, out ticksLeft))
                {
                    f.HasDeadline = true;
                    f.DeadlineTicks = ticksLeft;
                }
            }
            return f;
        }

        private static bool TryGetBadDelay(Quest q, out int ticksLeft)
        {
            ticksLeft = -1;
            if (q == null || q.PartsListForReading == null) return false;
            List<QuestPart> parts = q.PartsListForReading;
            for (int i = 0; i < parts.Count; i++)
            {
                QuestPart_Delay delay = parts[i] as QuestPart_Delay;
                if (delay == null) continue;
                if (delay.State != QuestPartState.Enabled) continue;
                if (!delay.isBad) continue;
                if (string.IsNullOrEmpty(delay.expiryInfoPart)) continue;
                ticksLeft = delay.TicksLeft;
                return true;
            }
            return false;
        }

        private static int DayAt(int tick)
        {
            if (tick < 0) return -1;
            try { return GenDate.DaysPassedAt(tick); }
            catch { return -1; }
        }

        // ═══ 任务簿 → 常识库自动归档（v0.6.41）═══
        // 只记引擎事实（出现日/接取日/结束日/父任务），模板化断言 origin="任务簿"——
        // 不走相似度聚类（只精确去重），KDecay.Scar 的完成/失败留成殖民地故事线。
        // 防唐突：SoftEcho 档 = 注入措辞是「轻轻呼应」不是「查档案复述」（召回层既有纪律）。
        private static void ArchiveQuestTransition(QuestRecord r, int day)
        {
            try
            {
                string code = r.LastTransition;
                string name = string.IsNullOrEmpty(r.Name) ? ("任务#" + r.Id) : r.Name;
                switch (code)
                {
                    case "expired":
                    {
                        int held = day - Math.Max(0, r.AppearanceDay);
                        string text = held >= 3
                            ? "「" + name + "」挂了 " + held + " 天没人接，D" + day + " 过期"
                            : "「" + name + "」到期没接（D" + Math.Max(0, r.AppearanceDay) + " 出现，D" + day + " 过期）";
                        ColonyKnowledge.Learn(text, KPolicy.SoftEcho, KDecay.Normal, EventWeight.Minor,
                            "任务簿", null, "任务", name);
                        break;
                    }
                    case "completed":
                        ColonyKnowledge.Learn(
                            "「" + name + "」完成" + (r.AcceptanceDay >= 0 ? "（D" + r.AcceptanceDay + " 接）" : "")
                            + "，D" + day + " 结",
                            KPolicy.Direct, KDecay.Scar, EventWeight.Normal, "任务簿", null, "任务", name);
                        break;
                    case "failed":
                        ColonyKnowledge.Learn("「" + name + "」失败，D" + day + " 结",
                            KPolicy.Direct, KDecay.Scar, EventWeight.Normal, "任务簿", null, "任务", name);
                        break;
                    case "appeared":
                        // 首尾相接（任务链）：引擎 Quest.parent 指向上一环 → 记下谱系
                        if (r.ParentId > 0)
                        {
                            QuestRecord parent = QuestLedger.Get(r.ParentId);
                            if (parent != null && !string.IsNullOrEmpty(parent.Name))
                                ColonyKnowledge.Learn("「" + name + "」是「" + parent.Name + "」的后续环节",
                                    KPolicy.SoftEcho, KDecay.Normal, EventWeight.Minor, "任务簿", null, "任务", name);
                        }
                        break;
                }
            }
            catch { }
        }
    }
}
