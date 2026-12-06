using System;
using RimWorld;
using Verse;
using RimTalk.API;

namespace RimTalkWatcher
{
    /// <summary>
    /// RimTalk Prompt 层对接（按需变量，零干扰——见 OUTLINE 11.5 论证）：
    /// 注册的是「仅当模板出现 {{变量}} 时才求值」的环境变量，
    /// 不注入任何本体对话段、不改写任何现有上下文段。
    /// 玩家可在 RimTalk 模板/预设中写 {{watcher_colony}} / {{watcher_recent_events}} 使用。
    /// </summary>
    [StaticConstructorOnStartup]
    public static class RimTalkPromptHooks
    {
        private const string ModId = "rimtalkwatcher";

        static RimTalkPromptHooks()
        {
            try
            {
                RimTalkPromptAPI.RegisterEnvironmentVariable(
                    "watcher_colony", ModId,
                    map => ColonySummary(),
                    "RimTalkWatcher：殖民地态势（人口/囚犯/动物/武装/财富/食物/季节/温度）");
                RimTalkPromptAPI.RegisterEnvironmentVariable(
                    "watcher_recent_events", ModId,
                    map => RecentEventsSummary(),
                    "RimTalkWatcher：最近事件列表（最多 5 条）");
            }
            catch (Exception ex)
            {
                Log.Warning("[RimTalkWatcher] 环境变量注册失败（RimTalk 版本不提供 API？）: " + ex.Message);
            }
        }

        private static string ColonySummary()
        {
            try
            {
                var snap = ColonySnapshot.Collect();
                // P2 修复：经济/食物档位化（演出不精确量化——不再报财富整数与「营养总量当天数」的假天数）
                return "人口 " + snap.population + "，囚犯 " + snap.prisoners
                    + "，动物 " + snap.animals + "，武装小人 " + snap.armedPawns
                    + "，经济处于" + snap.wealthTier
                    + "，食物储备" + snap.foodTier
                    + "，季节 " + snap.season + "，时刻 " + snap.hour + " 时"
                    + "，温度 " + NaturalDesc.Temperature(snap.temperature);
            }
            catch { return "未知"; }
        }

        private static string RecentEventsSummary()
        {
            try
            {
                var list = WatcherEventLog.Recent(5);
                if (list == null || list.Count == 0) return "无";
                return string.Join("、", list.ToArray());
            }
            catch { return "无"; }
        }

        /// <summary>供将来卸载时清理（变量/hook 按 modId 移除）。</summary>
        public static void UnregisterAll()
        {
            try { RimTalkPromptAPI.UnregisterAllHooks(ModId); }
            catch { }
        }
    }
}