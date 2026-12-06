using System;
using System.Reflection;

namespace RimTalkWatcher
{
    /// <summary>
    /// 历法兼容层（第 15 轮）——时间线双时间对「长年 mod」的防御性适配。
    /// 事实与公式全部沿用隔壁项目火树银花 CalendarCompat.cs 的核实成果
    /// （2026-11-19 对抗性审查 + 2026-11-24 FullYear 扩展，反编译 + float32 数值模拟双重核实）：
    ///
    /// ① 365 Days Per Year / FullYear（工坊 3833111687）：Harmony 前缀**直接替换返回值**，
    ///    GenDate.DayOfYear 恒返回真实日历日 0..Days-1；年长 60..500，**存档内锁定**
    ///    （SetLocked → YearMath.Configure）。月表 BuildStarts(12,days) 均分取整
    ///    ((i*days+6)/12)，1 月起月序；365 天年 12 月只有 30 天。
    /// ② [B98] Seasons &amp; Holidays（工坊 3839662349）：Harmony 前缀**改写 absTicks 参数**
    ///    （无返回值 postfix），GenDate.DayOfYear 恒 0..59——真实日历日必须由
    ///    YearPercent*Days 派生（floor(pos+0.0001f) 再夹取，与对方 YearClock 同式）。
    ///    365 天年用真实月长（3 月起月序）；120/180 均分。
    /// ③ 两者并存：返回值替换型最终胜出 → 按 FullYear 解读（本层不重复告警，对方已警告）。
    /// ④ 一个日历日恒 = 60000 真实 tick，与年长无关（被拉长的是「年」不是「日」）——
    ///    所以本 mod 一切 tick 常量（冷却/结算/回档判定 6000tick）都不需要缩放。
    ///
    /// 首要纪律（用户定调）：**不玩这一套的默认游戏年玩家零影响**——
    /// 两条反射链都解析失败（=没装历法 mod）时走原版纯算术（60 天/4 季/15 日），
    /// 与第 14 轮实现逐 tick 等价；探测节流 2500 tick，热路径只读缓存字段。
    /// 本文件不依赖 Verse/Harmony/RimWorld 程序集（纯反射 + 调用方喂 tick），
    /// ConsoleHarness 可直接链接复用（单一事实源纪律）。
    /// </summary>
    internal static class CalendarCompat
    {
        internal const int VanillaDays = 60;
        internal const int StartingYear = 5500; // GenDate.DefaultStartingYear（1.6/1.7 同值）

        // 历法布局：0=原版 60 天四季；1=FullYear（1 月起均分取整月表）；2=B98（3 月起真实月表）
        internal const int KindVanilla = 0;
        internal const int KindFullYear = 1;
        internal const int KindB98 = 2;

        // B98 365 天年真实月长（3 月起月序，与对方 Months.At 同序）：3,4,...,12,1,2
        private static readonly int[] B98MonthLen = { 31, 30, 31, 30, 31, 31, 30, 31, 30, 31, 31, 28 };
        private static readonly int[] B98MonthNum = { 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 1, 2 };
        private static readonly int[] B98KnownLengths = { 120, 180, 365 };

        // ── 探测缓存（热路径只读这些字段）──
        private static int _days = VanillaDays;
        private static int _kind = KindVanilla;
        private static long _nextProbeTick = long.MinValue;

        // 反射链（只解析一次；mod 程序集不会中途卸载，设置实例换了也照读）
        private static bool _fullYearResolved;
        private static FieldInfo _fyReady;   // FullYear.FullYearMod.Ready (static bool)
        private static FieldInfo _fyDays;    // FullYear.YearMath.Days (static int)
        private static bool _b98Resolved;
        private static FieldInfo _b98Settings; // SeasonsHolidays.SHMod.S (static 设置实例)
        private static FieldInfo _b98YearDays; // 设置实例.yearDays (int)

        /// <summary>当前年长（缓存；未探测过=原版 60）。快照 cal 块用。</summary>
        internal static int Days { get { return _days; } }
        /// <summary>当前历法布局（0/1/2）。快照 cal 块用。</summary>
        internal static int Kind { get { return _kind; } }

        /// <summary>低频预热（DirectorPulse 0.5s 节流搭车）：喂当前 TicksGame 触发探测，
        /// 让快照 cal 块与事件 Stamp 同读一份缓存——暂停时 tick 停、事件不登记，
        /// 没有这条路径 cal 块会停在旧历法（设置页改年长后网页不跟）。
        /// 探测内部 2500 tick 节流，这里的调用本身零成本（两次字段比较）。</summary>
        internal static void Warm(long ticks)
        {
            if (ticks < _nextProbeTick - 2500) _nextProbeTick = long.MinValue;
            if (ticks >= _nextProbeTick)
            {
                _nextProbeTick = ticks + 2500;
                Probe();
            }
        }

        /// <summary>
        /// 换存档/开新档/回主菜单时重置（WorldComp 构造 + ExposeData LoadingVars 调用）。
        /// TicksGame 归零后旧 _nextProbeTick 会让缓存停滞一整个旧存档时长（FTAS 审查发现的真实缺陷）；
        /// 这里重置 + Stamp 内 tick 回拨自愈双保险，不依赖挂钩顺序。
        /// </summary>
        internal static void ResetForNewGame()
        {
            _days = VanillaDays;
            _kind = KindVanilla;
            _nextProbeTick = long.MinValue;
            // 反射链不重置：只解析一次，之后照读现值。
        }

        /// <summary>
        /// 游戏年历 Stamp（调用方喂 TicksGame；经度 0=星球历，与 GenDate.DaysPassed 同基准）。
        /// 返回布局 kind；out 年/季或月/季内日或月内日（全部 1 起；原版=第 14 轮纯算术，逐 tick 等价——
        /// 原版年从 1 起算保持旧存档条目语义；长年 mod 按对方历法 5500 起，与游戏内日历面板一致）。
        /// 探测节流 2500 tick（≈1 游戏小时）：设置页改年长最迟一小时生效，期间判定同读缓存不撕裂。
        /// </summary>
        internal static int Stamp(long ticks, out int year, out int qOrMonth, out int dayIn)
        {
            // tick 回拨自愈：换存档/回档后 now 比上次探测戳还小 → 立刻重探（不依赖 Reset 挂钩）
            if (ticks < _nextProbeTick - 2500) _nextProbeTick = long.MinValue;
            if (ticks >= _nextProbeTick)
            {
                _nextProbeTick = ticks + 2500;
                Probe();
            }

            if (_kind == KindVanilla)
            {
                // 原版：60000 tick/日、15 日/季、4 季/年（与第 14 轮实现完全一致，零回归）
                int day = (int)(ticks / 60000L);
                year = day / 60 + 1;
                qOrMonth = (day % 60) / 15 + 1;
                dayIn = day % 15 + 1;
                return KindVanilla;
            }

            long ticksPerYear = (long)_days * 60000L;
            if (_kind == KindFullYear)
            {
                // FullYear 同式（YearMath.Year/DayOfYear/MonthIndex/DayOfMonth，整数公式无浮点）：
                // 年 = 5500 + floor(ticks/TicksPerYear)；doy = (ticks % TicksPerYear)/60000
                year = StartingYear + (int)(ticks / ticksPerYear);
                int doy = (int)((ticks % ticksPerYear) / 60000L);
                int m = 0;
                while (m < 11 && JanMonthStart(m + 1, _days) <= doy) m++;
                qOrMonth = m + 1;
                dayIn = doy - JanMonthStart(m, _days) + 1;
                return KindFullYear;
            }

            // B98：GenDate 日被缩放到 0..59，真实日历日必须从年进度派生（事实 A）。
            // 年 = 5500 + floor(ticks/3600000)（被拉长的是年，Year 读缩放时钟）；
            // 年进度 = (ticks % 3600000)/3600000（float32，与对方 YearPercent 同精度），
            // doy = floor(pos*days + 0.0001f) 夹取（与对方 YearClock.DayOfYear 完全同式）。
            year = StartingYear + (int)(ticks / 3600000L);
            float pos = (float)(ticks % 3600000L) / 3600000f * _days;
            int doy2 = (int)Math.Floor(pos + 0.0001f);
            if (doy2 < 0) doy2 = 0;
            if (doy2 >= _days) doy2 = _days - 1;
            B98FromDoy(doy2, _days, out qOrMonth, out dayIn);
            return KindB98;
        }

        /// <summary>FullYear 月首 doy：(i*days+6)/12（与 YearMath.BuildStarts 完全同式，i=12 恰=days）。</summary>
        private static int JanMonthStart(int monthIndex, int days)
        {
            return (monthIndex * days + 6) / 12;
        }

        /// <summary>B98 doy → 月/日：365 用真实月长（3 月起），120/180 均分。</summary>
        private static void B98FromDoy(int doy, int days, out int month, out int day)
        {
            if (days == 365)
            {
                int rem = doy;
                for (int i = 0; i < 12; i++)
                {
                    if (rem < B98MonthLen[i]) { month = B98MonthNum[i]; day = rem + 1; return; }
                    rem -= B98MonthLen[i];
                }
                month = 2; day = 28; return;
            }
            int perMonth = days / 12;
            int m = doy / perMonth;
            if (m > 11) m = 11;
            month = B98MonthNum[m];
            day = doy % perMonth + 1;
        }

        // ── 探测（低频；两条反射链都失败 → 原版 60，绝不抛进游戏循环）──

        private static void Probe()
        {
            ResolveReaders();

            // ① FullYear 优先（返回值替换型补丁在两种补丁顺序下都最终决定 GenDate 语义）
            if (_fyReady != null && _fyDays != null)
            {
                try
                {
                    if ((bool)_fyReady.GetValue(null))
                    {
                        int d = (int)_fyDays.GetValue(null);
                        // 对方 Configure 恒 clamp 60..500；越界只可能是字段语义变化，宁可回落原版
                        if (d >= 60 && d <= 500)
                        {
                            _days = d;
                            _kind = d == VanillaDays ? KindVanilla : KindFullYear;
                            return;
                        }
                    }
                }
                catch { }
            }

            // ② B98（白名单年长；60=原版语义不算长年）
            if (_b98Settings != null && _b98YearDays != null)
            {
                try
                {
                    object s = _b98Settings.GetValue(null);
                    if (s != null)
                    {
                        int d = (int)_b98YearDays.GetValue(s);
                        for (int i = 0; i < B98KnownLengths.Length; i++)
                        {
                            if (B98KnownLengths[i] == d)
                            {
                                _days = d;
                                _kind = KindB98;
                                return;
                            }
                        }
                    }
                }
                catch { }
            }

            _days = VanillaDays;
            _kind = KindVanilla;
        }

        private static void ResolveReaders()
        {
            if (!_fullYearResolved)
            {
                _fullYearResolved = true;
                try
                {
                    Type modType = Type.GetType("FullYear.FullYearMod, FullYear");
                    if (modType == null) modType = FindType("FullYear.FullYearMod");
                    Type mathType = Type.GetType("FullYear.YearMath, FullYear");
                    if (mathType == null) mathType = FindType("FullYear.YearMath");
                    FieldInfo ready = modType != null ? modType.GetField("Ready", BindingFlags.Public | BindingFlags.Static) : null;
                    FieldInfo days = mathType != null ? mathType.GetField("Days", BindingFlags.Public | BindingFlags.Static) : null;
                    if (ready != null && ready.FieldType == typeof(bool) && days != null && days.FieldType == typeof(int))
                    {
                        _fyReady = ready;
                        _fyDays = days;
                    }
                }
                catch { _fyReady = null; _fyDays = null; }
            }
            if (!_b98Resolved)
            {
                _b98Resolved = true;
                try
                {
                    Type modType = Type.GetType("SeasonsHolidays.SHMod, SeasonsHolidays");
                    if (modType == null) modType = FindType("SeasonsHolidays.SHMod");
                    FieldInfo sf = modType != null ? modType.GetField("S", BindingFlags.Public | BindingFlags.Static) : null;
                    if (sf != null)
                    {
                        FieldInfo yd = sf.FieldType.GetField("yearDays", BindingFlags.Public | BindingFlags.Instance);
                        if (yd != null && yd.FieldType == typeof(int))
                        {
                            _b98Settings = sf;
                            _b98YearDays = yd;
                        }
                    }
                }
                catch { _b98Settings = null; _b98YearDays = null; }
            }
        }

        /// <summary>遍历已加载程序集找类型（Type.GetType 跨程序集失败时的兜底；只在首次解析跑一次）。</summary>
        private static Type FindType(string fullName)
        {
            try
            {
                Assembly[] asms = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < asms.Length; i++)
                {
                    Type t = asms[i].GetType(fullName, false);
                    if (t != null) return t;
                }
            }
            catch { }
            return null;
        }
    }
}
