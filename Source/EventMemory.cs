using System;
using System.Collections.Generic;
using UnityEngine;
using Verse;

namespace RimTalkWatcher
{
    /// <summary>事件轻重分级。</summary>
    public enum EventWeight
    {
        Minor,   // 琐碎消息/研究开始
        Normal,  // 一般信件/研究完成
        Major    // 袭击/威胁信件/红色警报
    }

    /// <summary>
    /// 事件记忆：轻重分级 + 随机冷却（仿 RimTalk TryMarkAsSpoken）。
    /// 已提过且在冷却内的事件 → 不作为新话题；最近的大事件 → 回望池供偶尔提及。
    /// </summary>
    public static class EventMemory
    {
        private class MemoryEntry
        {
            public EventWeight Weight;
            public int LastMentionedTick;
            public int CooldownTicks;
        }

        private static readonly Dictionary<string, MemoryEntry> Entries = new Dictionary<string, MemoryEntry>();

        // 内存专项：Entries 的 key 含消息全文，长会话只增不减 = 无界增长。
        // 超过上限时清理「早已出冷却」的条目（冷却最短 1 天 = 60000 ticks，多留 1 天缓冲）。
        private const int MaxEntries = 200;
        private const int EntryRetentionTicks = 2 * 60000;

        /// <summary>登记事件（入口调用）：记录/更新轻重 + 冷却（随机区间，仿 TryMarkAsSpoken 1~2.5 天）。</summary>
        public static void Register(string key, EventWeight weight)
        {
            if (string.IsNullOrEmpty(key)) return;

            if (Entries.Count >= MaxEntries) PurgeExpired();

            int cd;
            switch (weight)
            {
                case EventWeight.Major:
                    cd = UnityEngine.Random.Range(60000, 150000); // 1~2.5 天
                    break;
                case EventWeight.Normal:
                    cd = UnityEngine.Random.Range(120000, 180000); // 2~3 天
                    break;
                default:
                    cd = UnityEngine.Random.Range(180000, 300000); // 3~5 天
                    break;
            }

            MemoryEntry existing;
            if (Entries.TryGetValue(key, out existing))
            {
                existing.Weight = weight;
                existing.CooldownTicks = cd;
                existing.LastMentionedTick = Find.TickManager.TicksGame;
            }
            else
            {
                MemoryEntry entry = new MemoryEntry();
                entry.Weight = weight;
                entry.CooldownTicks = cd;
                entry.LastMentionedTick = Find.TickManager.TicksGame;
                Entries[key] = entry;
            }
        }

        /// <summary>清理早已出冷却的条目（防长会话下 Entries 无界增长——key 含消息全文）。</summary>
        private static void PurgeExpired()
        {
            int now = Find.TickManager.TicksGame;
            List<string> dead = null;
            foreach (KeyValuePair<string, MemoryEntry> kvp in Entries)
            {
                if (now - kvp.Value.LastMentionedTick > kvp.Value.CooldownTicks + EntryRetentionTicks)
                {
                    if (dead == null) dead = new List<string>();
                    dead.Add(kvp.Key);
                }
            }
            if (dead != null)
                for (int i = 0; i < dead.Count; i++) Entries.Remove(dead[i]);
        }

        /// <summary>该事件是否在冷却内（= 最近已提过，不应作为新话题）。</summary>
        public static bool IsOnCooldown(string key)
        {
            if (string.IsNullOrEmpty(key)) return false;
            MemoryEntry entry;
            if (!Entries.TryGetValue(key, out entry)) return false;
            return Find.TickManager.TicksGame - entry.LastMentionedTick < entry.CooldownTicks;
        }

        // BuildEventsText 已删（导演系统接管：ContextDirector 内联做冷却过滤+当前事件剔除+跨主题限额）

        /// <summary>回望池：最近发生的重大事件（冷却已过的供偶尔回望，≤2 条）。无则 null。</summary>
        public static string BuildRecallText()
        {
            List<KeyValuePair<string, MemoryEntry>> majors = new List<KeyValuePair<string, MemoryEntry>>();
            foreach (KeyValuePair<string, MemoryEntry> kvp in Entries)
            {
                if (kvp.Value.Weight == EventWeight.Major && !IsOnCooldown(kvp.Key))
                    majors.Add(kvp);
            }
            if (majors.Count == 0) return null;

            // 按最近提及排序（List.Sort，数量小开销可忽略）
            majors.Sort(delegate(KeyValuePair<string, MemoryEntry> a, KeyValuePair<string, MemoryEntry> b)
            {
                return b.Value.LastMentionedTick.CompareTo(a.Value.LastMentionedTick);
            });

            string result = "  旧事回望（可偶尔提及，不要反复）：";
            int shown = 0;
            for (int i = 0; i < majors.Count && shown < 2; i++)
            {
                if (shown > 0) result += "、";
                result += majors[i].Key;
                shown++;
            }
            return result;
        }
    }
}