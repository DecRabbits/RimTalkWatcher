using System;
using System.Collections.Generic;
using System.Text;
using Verse;

namespace RimTalkWatcher
{
    /// <summary>事件流水条目（随存档持久化）。</summary>
    public class JournalEvent : IExposable
    {
        public int Day;        // 游戏日（GenDate.DaysPassed，登记时刻）
        public string Text;    // 事件短句（截断 80 字符）
        public string Topic;   // CommentTopic 名（Battle/Medical/…）
        public string Weight;  // Minor/Normal/Major
        public string Pawns;   // 涉事人名（顿号分隔，可空）
        public string Source;  // incident/letter:xx/message/alert/research/rescue/tend/infected/choice/rewind/load
        public string Category; // 语义类别（EventSemantics.Name：世界事件/警报/玩家/系统——防张冠李戴）
        // ── 双时间（第 14 轮）：现实时间 + 游戏年历。旧存档无这些键 → 缺省 0，前端不显示 ──
        public long RealMs;    // 登记时刻现实时间（Unix 毫秒 UTC；0=旧存档无记录）
        public int Year;       // 游戏年（5500 起；长年 mod 下按对方历法）
        public int Quadrum;    // 原版=季（1-4）；长年 mod 下复用为月（1-12，CalKind 区分语义）
        public int DayOfQuadrum; // 原版=季内日（1-15）；长年 mod 下=月内日
        // ── 历法布局（第 15 轮）：登记时刻的历法 kind（0=原版/1=FullYear/2=B98）。
        // 随条目持久化——跨历法读档时旧条目仍按登记时的历法解读，不被现历法张冠李戴 ──
        public int CalKind;
        // ── 归属 mod（第 19 轮 P3）：来源 def 的 packageId（IncidentDef/LetterDef/ResearchProjectDef
        // 反查），旧存档/无 def 事件为 null。随条目持久化——AI 沉淀断言按它继承归属（ModGate 守门用）──
        public string Mod;

        public void ExposeData()
        {
            Scribe_Values.Look(ref Day, "day", 0);
            Scribe_Values.Look(ref Text, "text", null);
            Scribe_Values.Look(ref Topic, "topic", null);
            Scribe_Values.Look(ref Weight, "weight", null);
            Scribe_Values.Look(ref Pawns, "pawns", null);
            Scribe_Values.Look(ref Source, "source", null);
            Scribe_Values.Look(ref Category, "category", null);
            Scribe_Values.Look(ref RealMs, "realMs", 0L);
            Scribe_Values.Look(ref Year, "year", 0);
            Scribe_Values.Look(ref Quadrum, "quadrum", 0);
            Scribe_Values.Look(ref DayOfQuadrum, "dayOfQuadrum", 0);
            Scribe_Values.Look(ref CalKind, "calKind", 0);
            Scribe_Values.Look(ref Mod, "mod", null);
        }
    }

    /// <summary>
    /// 事件时间线（记忆插件逆向笔记 2.1：原始消息只进时间线，从不直接当长期记忆）。
    /// 导演系统的事实底账——三个消费方：
    ///   ① 每日 AI 结算的素材（ColonyKnowledge：流水 → 断言，证据门控对照本表）；
    ///   ② 网页导演台的时间线视图（Phase B）；
    ///   ③ 断言的证据源（HasEvidence 滑窗命中，防 AI 编造）。
    /// 随存档 Scribe 持久化（读档后流水不断——叙事者才有「过去」可回望）。
    /// 环形上限 + 同文本去重（作业补丁每 tick 重评估防线，同 TopicHeat.StoryDedupTicks）。
    /// </summary>
    public static class EventJournal
    {
        private const int MaxEntries = 400;    // 流水上限（每条 ≤80 字符 ≈ 32KB 内存；消息刷屏型殖民地一天可达百条——240 曾不够）
        private const int MaxTextChars = 80;   // 单条截断
        private const int DedupTicks = 2500;   // 同文本 1 游戏小时内不重复入线

        private static List<JournalEvent> _events = new List<JournalEvent>();
        private static string _lastText = null;
        private static int _lastTick = -999999;

        /// <summary>
        /// 剥掉警报标签自带的聚合计数后缀（「衣衫褴褛 x14」→「衣衫褴褛」）：
        /// RimWorld 部分聚合警报的 Label 自带 " xN"——不剥会让 EventMemory 冷却键随数量变化
        /// 每次都变新键（冷却失效），也让思考流/词条匹配混进数字噪声。
        /// 只剥**末尾**一段（空格 + x + 纯数字），正文里偶然出现的 x 不受影响。
        /// </summary>
        public static string CleanCountSuffix(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            string t = text.TrimEnd();
            int end = t.Length;
            while (end > 0 && t[end - 1] >= '0' && t[end - 1] <= '9') end--; // 从尾部吞数字
            if (end == t.Length) return text;                                // 尾部不是数字 → 无计数
            if (end > 0 && t[end - 1] == 'x') end--;
            else return text;                                                // 数字前不是 x → 保留原文
            if (end > 0 && t[end - 1] == ' ') end--;
            if (end <= 0) return text;
            return t.Substring(0, end);
        }

        /// <summary>登记事件（所有事件入口旁挂；text = 人可读短句；category = 语义类别可空）。</summary>
        public static void Record(string text, EventWeight weight, List<Pawn> pawns, string source)
        {
            Record(text, weight, pawns, source, null, null);
        }

        public static void Record(string text, EventWeight weight, List<Pawn> pawns, string source, string category, Def def = null)
        {
            if (string.IsNullOrEmpty(text)) return;
            string t = text.Length > MaxTextChars ? text.Substring(0, MaxTextChars) + "…" : text;
            if (string.IsNullOrEmpty(category)) category = EventSemantics.Name(EventSemantics.Classify(source, t));

            int now = 0;
            try { now = Find.TickManager != null ? Find.TickManager.TicksGame : 0; } catch { }
            if (t == _lastText && now - _lastTick < DedupTicks) return;
            _lastText = t;
            _lastTick = now;

            JournalEvent e = new JournalEvent();
            try { e.Day = RimWorld.GenDate.DaysPassed; } catch { }
            Stamp(e); // 双时间：现实时刻 + 游戏年历
            e.Text = t;
            e.Topic = TopicHeat.Classify(t).ToString();
            e.Weight = weight.ToString();
            e.Category = category;
            if (def != null) e.Mod = ModGate.PackageIdOfDef(def); // P3 归属：来源 def 所属 mod（旧存档/无 def 事件为 null）
            if (pawns != null && pawns.Count > 0)
            {
                StringBuilder sb = new StringBuilder();
                for (int i = 0; i < pawns.Count; i++)
                {
                    if (pawns[i] == null) continue;
                    if (sb.Length > 0) sb.Append("、");
                    try { sb.Append(pawns[i].LabelShortCap); } catch { }
                }
                if (sb.Length > 0) e.Pawns = sb.ToString();
            }
            e.Source = source;

            _events.Add(e);
            while (_events.Count > MaxEntries) _events.RemoveAt(0);
        }

        /// <summary>双时间戳（第 14 轮）：现实 Unix 毫秒 + 游戏年历。
        /// 第 15 轮起走 CalendarCompat（火树银花核实公式）：没装历法 mod = 原版纯算术
        /// （60000 tick/日、15 日/季、4 季/年，5500 起），与第 14 轮逐 tick 等价、零影响；
        /// 装了 FullYear/B98 则按对方历法记年/月/日（CalKind 随条目持久化，跨历法读档不串）。
        /// 全部 try/catch：加载中途 tick 不可读时缺省 0，前端不显示。</summary>
        private static void Stamp(JournalEvent e)
        {
            try { e.RealMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); } catch { e.RealMs = 0; }
            try
            {
                long ticks = Find.TickManager != null ? Find.TickManager.TicksGame : 0;
                int y, qm, d;
                e.CalKind = CalendarCompat.Stamp(ticks, out y, out qm, out d);
                e.Year = y;
                e.Quadrum = qm;
                e.DayOfQuadrum = d;
            }
            catch { e.Year = 0; e.Quadrum = 0; e.DayOfQuadrum = 0; e.CalKind = 0; }
        }

        /// <summary>
        /// 时间线标记（第 14 轮）：回档点（source="rewind"）/ 加载点（source="load"）。
        /// 读档后由 WorldComp_Watcher 按显著性判定写入；随存档持久化——标记是时间线的一部分，
        /// 下次读档灌回后仍在原位。不走同文去重（两次回档可能同文，但都是真实发生的事件）。
        /// </summary>
        public static void RecordMarker(string text, string source)
        {
            if (string.IsNullOrEmpty(text)) return;
            JournalEvent e = new JournalEvent();
            try { e.Day = RimWorld.GenDate.DaysPassed; } catch { }
            Stamp(e);
            e.Text = text.Length > MaxTextChars ? text.Substring(0, MaxTextChars) + "…" : text;
            e.Topic = "System";
            e.Weight = source == "rewind" ? "Major" : "Normal";
            e.Source = source;
            e.Category = "系统";
            _events.Add(e);
            while (_events.Count > MaxEntries) _events.RemoveAt(0);
        }

        /// <summary>流水涉事人名单（实体注册表懒重建用）：按「、」拆开逐个产出。</summary>
        public static IEnumerable<string> AllPawnNames()
        {
            for (int i = 0; i < _events.Count; i++)
            {
                string p = _events[i].Pawns;
                if (string.IsNullOrEmpty(p)) continue;
                string[] parts = p.Split('、');
                for (int k = 0; k < parts.Length; k++)
                {
                    string t = parts[k].Trim();
                    if (!string.IsNullOrEmpty(t)) yield return t;
                }
            }
        }

        /// <summary>某游戏日的全部流水（每日 AI 结算素材）。无则 null。</summary>
        public static List<JournalEvent> TakeDay(int day)
        {
            if (_events.Count == 0 || day < 0) return null;
            List<JournalEvent> result = null;
            for (int i = 0; i < _events.Count; i++)
            {
                if (_events[i].Day != day) continue;
                if (result == null) result = new List<JournalEvent>();
                result.Add(_events[i]);
            }
            return result;
        }

        /// <summary>最近 N 条（网页导演台时间线，倒序=最新在前）。无则空表。</summary>
        public static List<JournalEvent> Recent(int count)
        {
            List<JournalEvent> result = new List<JournalEvent>();
            for (int i = _events.Count - 1; i >= 0 && result.Count < count; i--)
                result.Add(_events[i]);
            return result;
        }

        public static int Count { get { return _events.Count; } }

        /// <summary>
        /// 证据门控（记忆插件逆向笔记 2.1「证据不足进待审隔离区」的轻量版）：
        /// 断言与当日流水是否有共同内容——归一化后滑窗命中 ≥2 处。
        /// 防 AI 结算编造「流水里没有的事」。
        /// 窗宽按文字系统自适应（对抗性审查发现：2 字窗对英文太弱——"zeus betrayed us"
        /// 靠 "ra"/"ed" 这类英文常见双字母组合就能冒充有据）：CJK 2 字窗（双字组信息量大），
        /// 拉丁 3 字窗（三元组足以杀掉巧合共现）。
        /// </summary>
        public static bool HasEvidence(int day, string assertion)
        {
            List<JournalEvent> evs = TakeDay(day);
            if (evs == null || evs.Count == 0 || string.IsNullOrEmpty(assertion)) return false;

            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < evs.Count; i++)
            {
                sb.Append(evs[i].Text).Append(' ');
                if (!string.IsNullOrEmpty(evs[i].Pawns)) sb.Append(evs[i].Pawns).Append(' ');
            }
            string hay = Normalize(sb.ToString());
            string needle = Normalize(assertion);
            if (hay.Length == 0 || needle.Length < 4) return false; // 断言太短不可信

            int win = ContainsCjk(needle) ? 2 : 3;
            int hits = 0;
            for (int i = 0; i + win <= needle.Length && hits < 2; i++)
                if (hay.Contains(needle.Substring(i, win))) hits++;
            return hits >= 2;
        }

        /// <summary>
        /// 证据事件的 mod 归属（第 21 轮 D2 修复）：断言在当日流水里命中证据的事件带 Mod 盖章
        /// → 返回该 mod packageId，AI 结算沉淀据此继承归属（P3 闭环最后一公里）。
        /// 逐事件滑窗（与 HasEvidence 同窗宽规则），取第一条命中的非空 Mod；
        /// 全无 mod 事件命中 → null（调用方回退 core，不臆测）。每日结算一次，不在热路径。
        /// </summary>
        public static string EvidenceMod(int day, string assertion)
        {
            List<JournalEvent> evs = TakeDay(day);
            if (evs == null || evs.Count == 0 || string.IsNullOrEmpty(assertion)) return null;
            string needle = Normalize(assertion);
            if (needle.Length < 4) return null;
            int win = ContainsCjk(needle) ? 2 : 3;
            for (int i = evs.Count - 1; i >= 0; i--)   // 最新事件优先（同文多源时归属取最近来源）
            {
                JournalEvent e = evs[i];
                if (string.IsNullOrEmpty(e.Mod)) continue;
                string hay = Normalize((e.Text ?? "") + " " + (e.Pawns ?? ""));
                if (hay.Length == 0) continue;
                int hits = 0;
                for (int k = 0; k + win <= needle.Length && hits < 2; k++)
                    if (hay.Contains(needle.Substring(k, win))) hits++;
                if (hits >= 2) return e.Mod;
            }
            return null;
        }

        /// <summary>归一化：只留字母/数字/汉字，小写（滑窗比对的公共预处理）。</summary>
        public static string Normalize(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            StringBuilder sb = new StringBuilder(s.Length);
            foreach (char c in s)
                if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
            return sb.ToString();
        }

        /// <summary>是否含 CJK 统一表意文字（滑窗宽度自适应用）。</summary>
        private static bool ContainsCjk(string s)
        {
            for (int i = 0; i < s.Length; i++)
                if (s[i] >= '\u4e00' && s[i] <= '\u9fff') return true;
            return false;
        }

        /// <summary>新开局/读档前清内存态（读档路径随后由 ExposeData 从存档灌回）。</summary>
        public static void HardReset()
        {
            _events = new List<JournalEvent>();
            _lastText = null;
            _lastTick = -999999;
        }

        /// <summary>随存档持久化（WorldComp_Watcher.ExposeData 调用）。</summary>
        public static void ExposeData()
        {
            // LoadingVars 先清：读另一个无此键的存档时，Scribe 不会动旧引用 → 手动防跨存档串流水
            if (Scribe.mode == LoadSaveMode.LoadingVars) HardReset();
            Scribe_Collections.Look(ref _events, "watcherJournal", LookMode.Deep);
            if (_events == null) _events = new List<JournalEvent>();
        }
    }
}
