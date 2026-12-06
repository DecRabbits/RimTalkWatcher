using System;

namespace RimTalkWatcher
{
    /// <summary>
    /// 伤病/待办警报的「自适应脱敏」（v0.6.30 双层，v0.6.31 起长期基线随存档持久化）。
    ///
    /// 问题：引擎 126 个警报里 35 个是 High/Critical——NeedDoctor / ColonistNeedsTend /
    /// NeedWarden / LowFood / NeedWarmClothes / MinorBreakRisk 都是**常态化待办**，
    /// 旧代码按优先级把 High 一律判 Major：+3 兴趣、绕过软冷却和每日警报上限。
    /// 人口/囚犯一多，治疗与患病事件按「不同人不同键」逐条放行，in-flight 队列
    /// 在每次请求完成后立刻补发 → 兴趣钉满、连珠播报（用户说的「心跳紧绷 + 爆豆子」）。
    ///
    /// 纪律（不可回退）：
    ///   ① 只压「怎么说得频繁」，不压事实——EventJournal / ColonyKnowledge 在门控之前照记；
    ///   ② 硬紧急（Critical、死亡/倒地/急救/火灾/袭击、红信 Major）完全不脱敏；
    ///   ③ 容错随人口与囚犯数上调：大殖民地出现更多伤病是常态，容差本就该更大；
    ///   ④ 两层时间尺度：短期压力半步/事件 + 半日回落，管突发；
    ///      长期基线按游戏月（15 日 Quadrum）学习本存档的常态伤病频率，慢升慢降，
    ///      与短期取较大值——常态高压存档不会每半天反复起伏；
    ///   ⑤ 长期基线随存档持久化（新世界从零学起），短期事件表读档即清。
    ///
    /// 纯 tick 状态机，不引用 Verse/Unity → 可离线断言。全部调用在主线程。
    /// </summary>
    public static class StressDesensitizer
    {
        /// <summary>近期伤病/待办事件统计窗（1 游戏日）。</summary>
        public const int WindowTicks = 60000;

        /// <summary>长期学习窗：RimWorld 一个 Quadrum = 15 游戏日（玩家口中的「游戏月」）。</summary>
        public const int MonthTicks = 15 * WindowTicks;

        /// <summary>月均伤病达到容差的几倍算「这个存档常态高压」。</summary>
        public const float ChronicFullAt = 2f;

        /// <summary>同键去重窗（作业补丁可能同一事件重复上报）。</summary>
        private const int DedupTicks = 1500;

        private const int RingCap = 256;        // 覆盖整月高频事件（15 日 × 容错上限 10 = 150，留余量）
        private const int MinTolerance = 3;
        private const int MaxTolerance = 10;
        private const int FallTicks = 30000;    // 短期断流后约半天平滑归零（不是闸门式开关）

        /// <summary>满压力时常规伤病只保留 25% 兴趣分（+2 → +0.5）。</summary>
        public const float MaxInterestCut = 0.75f;

        /// <summary>满压力时常规伤病同类冷却拉到 2.5 倍。</summary>
        public const float MaxCooldownBonus = 1.5f;

        /// <summary>超过此压力，常规伤病必须与普通评论一样过软冷却闸门。</summary>
        public const float SoftGateAt = 0.3f;

        private static readonly string[] UrgentWords = {
            "死亡", "倒地", "垂死", "病危", "危急", "急救", "生命威胁", "火灾", "着火", "袭击"
        };

        /// <summary>硬紧急判定：红信 Major、Critical 优先级、或明确生命威胁标签才走紧急通道。
        /// 引擎 NeedDoctor / ColonistNeedsTend / NeedWarden / LowFood 都是 High 待办，不算紧急。</summary>
        public static bool IsHardUrgent(bool rawMajor, string priority, string label)
        {
            if (!rawMajor) return false;
            if (string.Equals(priority, "Critical", StringComparison.OrdinalIgnoreCase)) return true;
            if (string.IsNullOrEmpty(label)) return false;
            for (int i = 0; i < UrgentWords.Length; i++)
                if (label.IndexOf(UrgentWords[i], StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        private struct Mark
        {
            public int Tick;
            public string Key;
        }

        private static readonly Mark[] _marks = new Mark[RingCap];
        private static int _head;
        private static int _count;
        private static float _pressure;
        private static float _baseline;         // 本月学习到的常态压力，随存档持久化
        private static int _lastSyncTick = int.MinValue;

        /// <summary>
        /// 每个统计窗能容忍多少条常规伤病/待办事件才不算「反常密集」。
        /// 基础 3 + 人口每 5 人 1 条 + 囚犯每 2 人 1 条（封顶 10）。
        /// </summary>
        public static int Tolerance(int population, int prisoners)
        {
            int t = 3;
            if (population > 0) t += (population + 4) / 5;
            if (prisoners > 0) t += (prisoners + 1) / 2;
            if (t < MinTolerance) t = MinTolerance;
            if (t > MaxTolerance) t = MaxTolerance;
            return t;
        }

        /// <summary>登记一条常规伤病/待办事件（调用方已做过自身去重；这里再按 key 短期去重）。</summary>
        public static void NoteRoutine(int now, string key, int population, int prisoners)
        {
            if (string.IsNullOrEmpty(key)) return;
            Sync(now, population, prisoners);

            for (int i = 0; i < _count; i++)
                if (_marks[i].Key == key && now - _marks[i].Tick < DedupTicks) return;

            _marks[_head] = new Mark { Tick = now, Key = key };
            _head = (_head + 1) % RingCap;
            if (_count < RingCap) _count++;

            // 上升半步/事件：一条不立刻闭嘴，密集连发才快速起压。
            float target = Target(now, population, prisoners);
            _pressure += (target - _pressure) * 0.5f;
            if (_pressure < 0f) _pressure = 0f;
            if (_pressure > 1f) _pressure = 1f;
        }

        /// <summary>生效压力 0~1 = max(短期突发压力, 本月学习基线)。先按时间平滑再返回。</summary>
        public static float Pressure(int now, int population, int prisoners)
        {
            Sync(now, population, prisoners);
            return _pressure > _baseline ? _pressure : _baseline;
        }

        /// <summary>只看短期突发压力（网页诊断区分「近期 / 本月学习」用）。</summary>
        public static float ShortPressure(int now, int population, int prisoners)
        {
            Sync(now, population, prisoners);
            return _pressure;
        }

        /// <summary>本月学习基线 0~1（纯读取，不推进时间）。随存档持久化。</summary>
        public static float Baseline()
        {
            return _baseline;
        }

        /// <summary>读档恢复基线；越界钳到 0~1。</summary>
        public static void SetBaseline(float value)
        {
            _baseline = value < 0f ? 0f : (value > 1f ? 1f : value);
        }

        /// <summary>兴趣分系数：硬紧急恒 1；常规伤病在压力下最低降到 25%。</summary>
        public static float InterestScale(int now, int population, int prisoners, bool routine)
        {
            return routine ? 1f - MaxInterestCut * Pressure(now, population, prisoners) : 1f;
        }

        /// <summary>主题热度系数（与兴趣同一口径，防医疗方向热度钉死焦点）。</summary>
        public static float HeatScale(int now, int population, int prisoners, bool routine)
        {
            return InterestScale(now, population, prisoners, routine);
        }

        /// <summary>同类冷却倍率：满压力 2.5×，硬紧急恒 1。</summary>
        public static float CooldownFactor(int now, int population, int prisoners, bool routine)
        {
            return routine ? 1f + MaxCooldownBonus * Pressure(now, population, prisoners) : 1f;
        }

        /// <summary>高压时常规伤病也要过全局软冷却（不再紧急插队连珠）。</summary>
        public static bool SoftGate(int now, int population, int prisoners, bool routine)
        {
            return routine && Pressure(now, population, prisoners) >= SoftGateAt;
        }

        /// <summary>读档/tick 回拨：只清短期事件表与压力，保留本月学习基线（基线由存档灌回）。</summary>
        public static void Reset()
        {
            for (int i = 0; i < RingCap; i++) _marks[i] = new Mark();
            _head = 0;
            _count = 0;
            _pressure = 0f;
            _lastSyncTick = int.MinValue;
        }

        /// <summary>新世界从零学起；组件构造时调用（读档随后由 ExposeData 灌回基线）。</summary>
        public static void ResetAll()
        {
            Reset();
            _baseline = 0f;
        }

        private static void Sync(int now, int population, int prisoners)
        {
            if (_lastSyncTick == int.MinValue) { _lastSyncTick = now; return; }
            int dt = now - _lastSyncTick;
            if (dt < 0) { Reset(); _lastSyncTick = now; return; } // 读档回拨自愈
            _lastSyncTick = now;
            if (dt == 0) return;

            // 过期条目出「整月」窗：短期压力只数 1 日内的条目，长期学习数整月（一条表两用）
            int write = 0;
            for (int i = 0; i < _count; i++)
                if (now - _marks[i].Tick <= MonthTicks) _marks[write++] = _marks[i];
            for (int i = write; i < _count; i++) _marks[i] = new Mark();
            _count = write;
            _head = _count % RingCap;

            // 短期：突发密集半步升、断流半天回落
            float target = Target(now, population, prisoners);
            float step = dt / (float)FallTicks;
            if (step > 1f) step = 1f;
            _pressure += (target - _pressure) * step;
            if (_pressure < 0f) _pressure = 0f;
            if (_pressure > 1f) _pressure = 1f;

            // 长期：按整月伤病频率慢学本存档的「常态压力」。EMA 的时间常数 = 一个 Quadrum，
            // 与调用频率无关；单月突发因频率远低于容错不会污染基线。
            float chronic = ChronicTarget(now, population, prisoners);
            float learn = 1f - (float)Math.Exp(-(double)dt / (double)MonthTicks);
            if (learn > 1f) learn = 1f;
            _baseline += (chronic - _baseline) * learn;
            if (_baseline < 0f) _baseline = 0f;
            if (_baseline > 1f) _baseline = 1f;
        }

        /// <summary>整月伤病频率归一到 0~1：月均 1× 容错 = 0，≥ ChronicFullAt× 容错 = 1。</summary>
        private static float ChronicTarget(int now, int population, int prisoners)
        {
            int monthCount = 0;
            for (int i = 0; i < _count; i++)
                if (now - _marks[i].Tick <= MonthTicks) monthCount++;

            float days = MonthTicks / (float)WindowTicks;
            float expected = days * Math.Max(1f, Tolerance(population, prisoners));
            float load = monthCount / expected;
            if (load <= 1f) return 0f;
            float p = (load - 1f) / Math.Max(0.1f, ChronicFullAt - 1f);
            return p > 1f ? 1f : p;
        }

        private static float Target(int now, int population, int prisoners)
        {
            int recent = 0;
            for (int i = 0; i < _count; i++)
                if (now - _marks[i].Tick <= WindowTicks) recent++;

            int tol = Tolerance(population, prisoners);
            float over = recent - tol;
            if (over <= 0f) return 0f;
            float p = over / Math.Max(2f, tol * 0.8f);
            return p > 1f ? 1f : p;
        }
    }
}
