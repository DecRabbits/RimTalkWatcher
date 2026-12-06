using System;
using System.Collections.Generic;
using RimWorld;
using Verse;

namespace RimTalkWatcher
{
    public struct ColonySnapshot
    {
        public int population;
        public int prisoners;
        public int animals;
        public int tamedAnimals;
        public int wildAnimals;
        public int armedPawns;
        public float wealth;
        public float foodDays;
        public string season;
        public int hour;
        public float temperature;
        public List<string> recentEvents;
        /// <summary>有故事性的关键小人（最多 3 个），供 RimContextReader 使用。</summary>
        public List<Pawn> keyPawns;
        /// <summary>经济档位（P2 修复：演出不精确量化——财富用程度描述）。</summary>
        public string wealthTier;
        /// <summary>
        /// 可吃天数。**优先取引擎口径**（食物警报激活时，含囚犯、按实际营养需求算）；
        /// 警报未激活时退回估算 = 营养总量 ÷ 人口 ÷ 1.8。来源见 foodDaysFromEngine。
        /// </summary>
        public float foodDaysReal;
        /// <summary>foodDaysReal 是否来自引擎（true=与玩家警报面板一致；false=本地估算）。</summary>
        public bool foodDaysFromEngine;
        /// <summary>食物档位（P2 修复：按真实天数分档）。</summary>
        public string foodTier;

        public static ColonySnapshot Collect()
        {
            ColonySnapshot snap = new ColonySnapshot();
            Map map = Find.CurrentMap;
            if (map == null) return snap;

            snap.population = map.mapPawns.ColonistCount;
            snap.prisoners = map.mapPawns.PrisonersOfColonyCount;

            // 区分驯服动物 vs 野生动物
            int tamed = 0, wild = 0;
            foreach (Pawn pawn in map.mapPawns.AllPawns)
            {
                if (pawn.RaceProps.Animal)
                {
                    if (pawn.Faction != null && pawn.Faction == Faction.OfPlayer)
                        tamed++;
                    else
                        wild++;
                }
            }
            snap.tamedAnimals = tamed;
            snap.wildAnimals = wild;
            snap.animals = tamed + wild;

            int armed = 0;
            foreach (Pawn pawn in map.mapPawns.FreeColonists)
            {
                if (pawn.equipment != null && pawn.equipment.Primary != null)
                    armed++;
            }
            snap.armedPawns = armed;

            snap.wealth = map.wealthWatcher.WealthTotal;
            snap.foodDays = map.resourceCounter.TotalHumanEdibleNutrition
                          + map.resourceCounter.TotalHumanBabyEdibleNutrition;
            snap.season = GenLocalDate.Season(map).ToString();
            snap.hour = GenLocalDate.HourInteger(map);
            snap.temperature = map.mapTemperature.OutdoorTemp;
            snap.recentEvents = WatcherEventLog.Recent(5);

            // P2 修复：财富/食物档位化（演出不精确量化）
            snap.wealthTier = WealthTierOf(snap.wealth);

            // 可吃天数：**优先白嫖引擎口径**（v0.6.16）。
            // 原自算式 营养总量 ÷ ColonistCount ÷ 1.8 有两处与引擎不符：
            //   ① ColonistCount 不含囚犯，而引擎警报明确按「殖民者和囚犯」算 → 有囚犯时高估；
            //   ② 1.8 是拍的系数，引擎按实际食物类型与营养需求算。
            // 后果是玩家看警报说「撑 3 天」而 AI 说「够吃 5 天」——直接失信。
            // 故食物警报激活时改用引擎文案里的天数（EngineFacts 已解析，含语言容错）。
            // 警报未激活（不缺货）时引擎不算此值，退回原估算——此时误差无害（都是「够吃」档）。
            float engineDays = EngineFacts.FoodDaysFromAlert();
            if (engineDays >= 0f)
            {
                snap.foodDaysReal = engineDays;
                snap.foodDaysFromEngine = true;
            }
            else
            {
                float popEst = snap.population > 1 ? (float)snap.population : 1f;
                snap.foodDaysReal = snap.foodDays / popEst / 1.8f;
                snap.foodDaysFromEngine = false;
            }
            snap.foodTier = FoodTierOf(snap.foodDaysReal);

            // ── 筛选有故事性的关键 pawn（最多 3 个，供 RimContextReader 使用） ──
            List<Pawn> keyPawns = new List<Pawn>();
            List<Pawn> colonists = map.mapPawns.FreeColonists;
            if (colonists.Count > 0)
            {
                Pawn lowestMood = null, highestMood = null;
                float minMood = 999f, maxMood = -999f;
                foreach (Pawn pawn in colonists)
                {
                    Need_Mood mood = (pawn.needs != null) ? pawn.needs.mood : null;
                    if (mood == null) continue;
                    float level = mood.CurLevelPercentage;
                    if (level < minMood) { minMood = level; lowestMood = pawn; }
                    if (level > maxMood) { maxMood = level; highestMood = pawn; }
                }
                if (lowestMood != null) keyPawns.Add(lowestMood);
                if (highestMood != null && highestMood != lowestMood) keyPawns.Add(highestMood);

                // 第三优先：有恋爱关系的人（配偶或恋人）
                for (int i = 0; i < colonists.Count && keyPawns.Count < 3; i++)
                {
                    Pawn p = colonists[i];
                    if (keyPawns.Contains(p)) continue;
                    Pawn_RelationsTracker rel = p.relations;
                    if (rel != null && (rel.GetFirstDirectRelationPawn(PawnRelationDefOf.Spouse) != null
                        || rel.GetFirstDirectRelationPawn(PawnRelationDefOf.Lover) != null))
                    {
                        keyPawns.Add(p);
                        break;
                    }
                }
                // 还没满又还有人：加第一个不在列表的
                for (int i = 0; i < colonists.Count && keyPawns.Count < 3; i++)
                {
                    Pawn p = colonists[i];
                    if (!keyPawns.Contains(p))
                        keyPawns.Add(p);
                }
            }
            snap.keyPawns = keyPawns;

            return snap;
        }

        /// <summary>财富档位：<2万拮据 / 2~10万温饱 / 10~50万小康 / >50万富庶。</summary>
        private static string WealthTierOf(float wealth)
        {
            if (wealth < 20000f) return "拮据";
            if (wealth < 100000f) return "温饱";
            if (wealth < 500000f) return "小康";
            return "富庶";
        }

        /// <summary>食物档位（按真实可吃天数）：<1天危机 / <3天紧张 / <7天够用 / ≥7天充足。</summary>
        private static string FoodTierOf(float days)
        {
            if (days < 1f) return "危机（快要断粮）";
            if (days < 3f) return "紧张";
            if (days < 7f) return "够用";
            return "充足";
        }
    }

    public static class WatcherEventLog
    {
        private static List<string> _log = new List<string>();
        private const int MaxEvents = 20;

        public static void Add(string title)
        {
            if (string.IsNullOrEmpty(title)) return;
            _log.Add(title);
            if (_log.Count > MaxEvents)
                _log.RemoveAt(0);
        }

        public static List<string> Recent(int count)
        {
            if (_log.Count == 0) return new List<string>();
            int take = Math.Min(count, _log.Count);
            return _log.GetRange(_log.Count - take, take);
        }
    }
}
