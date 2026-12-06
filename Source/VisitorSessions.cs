using System;
using System.Collections.Generic;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI.Group;

namespace RimTalkWatcher
{
    /// <summary>
    /// 来访商队/访客会话跟踪（第 33 轮，v0.6.22）——治「同一支商队的前后行为被反复复述」。
    ///
    /// 根因：一支商队到访 = 抵达信 + 决策弹框 + 「商队正走向市场」+「占用摊位」+「支付摊位费」…
    /// 每条消息文本都是新冷却键（"消息:"+全文），同类冷却形同虚设；合并窗口是 10 秒级，
    /// 商队行为流是分钟级——窗口反复重开，每波都攒出新评论（实测一次到访 3 条独立评论）。
    ///
    /// 引擎事实（ApiReflect 反射 + IL 取证，1.7）：
    ///   · 来访商队不是 Caravan 实体（Caravan.uniqueId/name 只属于世界地图行军商队）；
    ///     IncidentWorker_TraderCaravanArrival 用 LordMaker.MakeNewLord(faction) 建 Lord →
    ///     SpawnPawns → SendLetter。「批发贸易商」是 Pawn.TraderKind 的 label（职务名），不区分批次。
    ///   · Lord = 每次到访的临时团队实体（Lord.loadID 每次新值），LordManager.RemoveLord
    ///     是团队解散（正常离开/被歼灭/成员全失）的唯一收口点 → 精确的「离开」信号。
    ///   · Letter.relatedFaction 是公共字段（ChoiceLetter 继承）；10 参 ReceiveLetter 带 Faction。
    ///   · 「中途有人倒地住院」不影响本方案：住院散兵早已不在 Lord 里，RemoveLord 照常触发；
    ///     也不依赖在场人数判离开（该判据被用户否决——住院者挂原派系留在我方地图，人数恒&gt;0）。
    ///
    /// 设计：session 键 = faction.loadID（同派系背靠背两支队合并为一场——语义上可接受，
    /// 叙事者口径本就是「又是他们」；mod 的一次性商队派系天然每访唯一，粒度自动精确）。
    ///   · 首个带派系的事件（信件/弹框/incident）开 session → 照常评论（首条知会）；
    ///   · session 在场期内，同派系的后续事件（含无派系但文本命中派系名的 Messages）
    ///     → 只进时间线/常识/兴趣（事实底账不允许有洞），不再触发评论；
    ///   · RemoveLord postfix 闭 session；兜底 3 游戏日过期（防漏收 RemoveLord 后永久静音）；
    ///   · 威胁类（Major 且敌对派系）永不抑制——商队在场时同派系翻脸袭击必须照常开口。
    /// 成本：每条事件一次字典查 + 少量文本 Contains；无轮询、无热路径反射。
    /// </summary>
    public static class VisitorSessions
    {
        private class Session
        {
            public string FactionName;   // 开 session 时的派系名（消息文本比对用）
            public int OpenedTick;       // 开启时刻（过期兜底用）
        }

        // key = Faction.loadID（存档级稳定唯一）
        private static readonly Dictionary<int, Session> _open = new Dictionary<int, Session>();

        // 兜底过期：3 游戏日（原版访客/商队停留远短于此；防 RemoveLord 信号被 mod 绕过导致永久静音）
        private const int SessionExpireTicks = 3 * 60000;
        // 派系名匹配下限（防「人」这种超短名连坐所有文本）
        private const int MinNameMatchChars = 2;

        /// <summary>
        /// 带派系对象的事件入口（10 参信件 / 决策弹框 / incident）。
        /// 返回 true = 允许进入评论管线（首次到访或本事件不该被跟踪）；
        /// false = 同场访问的后续行为，抑制评论（时间线照记）。
        /// text = 事件标题/正文（离开声明识别用，可空）。
        /// </summary>
        public static bool Touch(Faction faction, EventWeight weight, string text)
        {
            if (faction == null || faction.IsPlayer) return true;
            // 敌对派系不跟踪（袭击/红信永远放行——本机制只管「来访做生意的」）
            try
            {
                Faction pf = Faction.OfPlayer;
                if (pf != null && faction.HostileTo(pf)) return true;
            }
            catch { return true; }
            // 威胁级 Major 永不抑制（商队在场期间同派系翻脸开袭 = 必须开口）
            if (weight == EventWeight.Major) return true;

            int id = faction.loadID;
            // 离开声明（「已经离开/leaving」）：闭会话 + 放行——她要对告别说话，
            // 且这条消息常先于 RemoveLord 到达，不能当「场内噪声」吞掉
            if (IsDepartureText(text))
            {
                _open.Remove(id);
                return true;
            }

            int now = CurrentTick();
            Session s;
            if (_open.TryGetValue(id, out s))
            {
                if (now - s.OpenedTick <= SessionExpireTicks) return false;   // 在场期内：抑制
                s.FactionName = SafeName(faction);                             // 过期重开
                s.OpenedTick = now;
                return true;
            }
            _open[id] = new Session { FactionName = SafeName(faction), OpenedTick = now };
            return true;
        }

        /// <summary>
        /// 无派系对象的入口（Messages 底部滚动消息——「商队正走向市场」「支付了摊位费」等）。
        /// 文本命中任一在场 session 的派系名 → 抑制评论；否则放行。
        /// 命中派系名的同时是离开声明 → 闭该会话并放行（道别是新闻不是噪声）。
        /// </summary>
        public static bool TouchByText(string text, EventWeight weight)
        {
            if (string.IsNullOrEmpty(text) || _open.Count == 0) return true;
            int now = CurrentTick();
            bool departure = IsDepartureText(text);
            List<int> close = null;
            foreach (KeyValuePair<int, Session> kv in _open)
            {
                Session s = kv.Value;
                if (now - s.OpenedTick > SessionExpireTicks) continue;
                if (s.FactionName == null || s.FactionName.Length < MinNameMatchChars) continue;
                if (text.IndexOf(s.FactionName, StringComparison.Ordinal) < 0) continue;
                if (departure)
                {
                    if (close == null) close = new List<int>();
                    close.Add(kv.Key);
                    continue;                                   // 离开 = 放行 + 待闭
                }
                return false;                                   // 场内行为：抑制
            }
            if (close != null)
                for (int i = 0; i < close.Count; i++) _open.Remove(close[i]);
            return true;
        }

        /// <summary>Lord 解散（Harmony：LordManager.RemoveLord postfix）——闭对应派系 session。</summary>
        public static void OnLordRemoved(Lord lord)
        {
            if (lord == null) return;
            try
            {
                Faction f = lord.faction;
                if (f != null) _open.Remove(f.loadID);
            }
            catch { }
        }

        /// <summary>读档/新开局清会话（跨存档残留无意义；重进图后引擎 Lord 状态自会重新给出信号）。</summary>
        public static void HardReset()
        {
            _open.Clear();
        }

        /// <summary>在场会话数（快照诊断用；先懒清过期项，读数才准）。</summary>
        public static int OpenCount
        {
            get { PurgeExpired(); return _open.Count; }
        }

        /// <summary>懒清：过期会话移除（Touch/TouchByText 命中路径顺带清 + OpenCount 读时清；无轮询）。</summary>
        private static void PurgeExpired()
        {
            if (_open.Count == 0) return;
            int now = CurrentTick();
            List<int> dead = null;
            foreach (KeyValuePair<int, Session> kv in _open)
                if (now - kv.Value.OpenedTick > SessionExpireTicks)
                {
                    if (dead == null) dead = new List<int>();
                    dead.Add(kv.Key);
                }
            if (dead != null)
                for (int i = 0; i < dead.Count; i++) _open.Remove(dead[i]);
        }

        private static int CurrentTick()
        {
            try { return Find.TickManager != null ? Find.TickManager.TicksGame : 0; } catch { return 0; }
        }

        /// <summary>
        /// 离开声明识别（宽松关键词，中英）。原版贸易商队抵达走信件、离开多走底部消息
        /// （如「绮罗隐居乡的商队已经离开」/「... has left」）；本判据让告别消息既放行、
        /// 又闭会话（道别是新闻不是场内噪声）。命中失败也无妨——RemoveLord 是权威收口点，
        /// 本判据只是「消息先到、Lord 后散」这段窗口的提前闭合并补评论。
        /// </summary>
        private static bool IsDepartureText(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            if (text.IndexOf("离开", StringComparison.Ordinal) >= 0
                || text.IndexOf("走了", StringComparison.Ordinal) >= 0
                || text.IndexOf("告辞", StringComparison.Ordinal) >= 0) return true;
            string low = text.ToLowerInvariant();
            return TopicHeat.LatinHit(low, "left") || TopicHeat.LatinHit(low, "leaving")
                || TopicHeat.LatinHit(low, "depart");
        }

        private static string SafeName(Faction f)
        {
            try { return f.Name; } catch { return null; }
        }
    }
}
