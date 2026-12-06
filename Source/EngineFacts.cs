using System;
using System.Collections.Generic;
using System.Text;
using RimWorld;
using Verse;

namespace RimTalkWatcher
{
    /// <summary>
    /// 白嫖层：只取**引擎已经算好的结论**，绝不自己重算。
    ///
    /// 为什么要有这一层（用户定调 2026-11-27）：
    ///   ① 省性能——引擎的结果多带缓存，自己遍历全图物品/建筑要贵两个量级；
    ///   ② 更重要：**避免与玩家面板数字不一致**。玩家看警报说「还能撑 3 天」，
    ///      AI 说「够吃 5 天」→ 直接失信。宁可少说，不能说得不一样。
    ///
    /// 收录纪律（本层每个方法都过了 1.7 真编译验证，见 Tools/ApiProbe）：
    ///   - 只封装编译通过且语义确定的引擎 API；
    ///   - 猜名字一律不写（本轮已剔除 DaysWorthOfFoodCalculator 的 Map 重载——
    ///     反射确认它只有 Caravan/贸易版，地图食物天数只能走 Alert_LowFood 文案）；
    ///   - 任何异常 → 返回 null/-1，调用方退回原有路径（fail-open，绝不抛断评论）。
    ///
    /// 性能：全部按需调用（事件触发时），不进 Tick、不进每帧。
    /// </summary>
    public static class EngineFacts
    {
        // ═══ ① 免疫：实际生效增速（含医疗床/药品质量/房间清洁度加成）═══
        // 比从 XML 读的 immunityPerDaySick 裸基准更有价值——那是「这病什么性质」，
        // 这是「这人现在好得快不快」。两者配合，不互相替代。
        /// <summary>某小人当前的免疫增速倍率（引擎 StatDef，已含床/药/房间加成）。失败返回 -1。</summary>
        public static float ImmunityGainSpeed(Pawn p)
        {
            try
            {
                if (p == null || p.Dead || p.health == null) return -1f;
                return p.GetStatValue(StatDefOf.ImmunityGainSpeed);
            }
            catch { return -1f; }
        }

        /// <summary>某小人对某病的当前免疫进度 0~1。无记录/失败返回 -1。</summary>
        public static float ImmunityOf(Pawn p, HediffDef def)
        {
            try
            {
                if (p == null || def == null || p.health == null || p.health.immunity == null) return -1f;
                if (!p.health.immunity.ImmunityRecordExists(def)) return -1f;
                return p.health.immunity.GetImmunity(def);
            }
            catch { return -1f; }
        }

        // ═══ ①b 免疫真实增速（D2 修复：白嫖引擎含抖动的值，不再 XML 裸基准×stat 自算）═══
        // IL 铁证（ImmunityRecord.ImmunityChangePerTick，1.7）：
        //   每tick增量 = immunityPerDaySick × GetStatValue(ImmunityGainSpeed)
        //                × Mathf.Lerp(0.8, 1.2, Rand.Value) / 60000
        //   ±20% 抖动是引擎硬编码（XML 无配置项），种子 = loadID + persistentRandomValue
        //   → 每个病人的抖动固定。自算漏掉它 → 倒计时偏差 +25%/−16.7%，
        //   足以让危险度结论翻盘（对抗式验收 D2）。直接调引擎方法 = 零误差。
        // 参数语义（IL 确证）：sick=true 走 immunityPerDaySick（患病中增速）；
        //   diseaseInstance 非 null 才启用抖动种子；非血肉种族直接返回 0。
        /// <summary>
        /// 某小人患某病的**真实每日免疫增速**（含床/药/房间加成 + 引擎 ±20% 抖动）。
        /// 无免疫记录/非血肉/失败返回 -1。这是「原料级」白嫖：引擎给速率，天数换算在调用方。
        /// </summary>
        public static float ImmunityGainPerDay(Pawn p, Hediff disease)
        {
            try
            {
                if (p == null || disease == null || disease.def == null) return -1f;
                if (p.health == null || p.health.immunity == null) return -1f;
                ImmunityRecord rec = p.health.immunity.GetImmunityRecord(disease.def);
                if (rec == null) return -1f;
                float perTick = rec.ImmunityChangePerTick(p, true, disease);
                if (float.IsNaN(perTick) || float.IsInfinity(perTick)) return -1f;
                return perTick * 60000f;   // tick→日，纯单位换算
            }
            catch { return -1f; }
        }

        // ═══ ①c 失血死亡倒计时（A 级白嫖：引擎直接给结论，本轮最大发现）═══
        // IL 铁证（HealthUtility.TicksUntilDeathDueToBloodLoss，1.7）：
        //   BleedRateTotal <= 0.0001 → 返回 int.MaxValue（哨兵：不流血/无失血）
        //   否则 (1 − BloodLoss严重度) / BleedRateTotal × 60000，conv.i4 截断
        // 这是健康面板「死于 X」的同源数据——玩家看得到什么，我们就说什么。
        /// <summary>
        /// 照当前流血速度还有多少 tick 失血而死。不流血/失败返回 -1（哨兵已归一）。
        /// 纯引擎结论，零自算。调用方用 GenDate.ToStringTicksToPeriod 换人话（官方本地化）。
        /// </summary>
        public static int TicksUntilBloodDeath(Pawn p)
        {
            try
            {
                if (p == null || p.Dead || p.health == null || p.health.hediffSet == null) return -1;
                int ticks = HealthUtility.TicksUntilDeathDueToBloodLoss(p);
                if (ticks == int.MaxValue || ticks < 0) return -1;   // 引擎哨兵归一
                return ticks;
            }
            catch { return -1; }
        }

        // ═══ ② 电力：电网级汇总（引擎已聚合，免遍历所有电池/发电建筑）═══
        /// <summary>全图电网总储电（Wd）。无电网/失败返回 -1。</summary>
        public static float StoredEnergy(Map map)
        {
            try
            {
                if (map == null || map.powerNetManager == null) return -1f;
                List<PowerNet> nets = map.powerNetManager.AllNetsListForReading;
                if (nets == null || nets.Count == 0) return -1f;
                float sum = 0f;
                for (int i = 0; i < nets.Count; i++)
                    if (nets[i] != null) sum += nets[i].CurrentStoredEnergy();
                return sum;
            }
            catch { return -1f; }
        }

        /// <summary>全图电网净发电率（W，正=盈余负=亏空）。无电网/失败返回 0。</summary>
        public static float EnergyGainRate(Map map)
        {
            try
            {
                if (map == null || map.powerNetManager == null) return 0f;
                List<PowerNet> nets = map.powerNetManager.AllNetsListForReading;
                if (nets == null) return 0f;
                float sum = 0f;
                for (int i = 0; i < nets.Count; i++)
                    if (nets[i] != null) sum += nets[i].CurrentEnergyGainRate();
                return sum;
            }
            catch { return 0f; }
        }

        // ═══ ③ 腐败：引擎按当前温度算好的剩余 tick ═══
        /// <summary>
        /// 物件在当前温度下还有多少 tick 腐坏。不可腐坏/失败返回 -1。
        /// 这是**线性量**：调用方若要缓存，应存「到期绝对 tick = now + 本值」，
        /// 读时用 到期tick - now 现推 —— 天然免过期（见 plan-dynamic-dims.md A 类）。
        /// </summary>
        public static int TicksUntilRot(Thing t)
        {
            try
            {
                if (t == null || t.Destroyed) return -1;
                CompRottable c = t.TryGetComp<CompRottable>();
                if (c == null) return -1;
                return c.TicksUntilRotAtCurrentTemp;
            }
            catch { return -1; }
        }

        // ═══ ④ 通电状态（瞬变量：必须事件驱动失效，不能靠 TTL）═══
        /// <summary>该物件是否通电。非用电物件/失败返回 false。</summary>
        public static bool IsPowered(Thing t)
        {
            try
            {
                if (t == null || t.Destroyed) return false;
                CompPowerTrader c = t.TryGetComp<CompPowerTrader>();
                return c != null && c.PowerOn;
            }
            catch { return false; }
        }

        // ═══ ⑤ 引擎拼好的成品文案（最高价值：结论 + 点名 + 处置建议）═══
        /// <summary>
        /// 物件检查面板正文（选中物件时右侧那段，引擎自己拼的）。失败返回 null。
        /// 含耐久/腐败/燃料/通电等现成结论——不必逐字段自己拼。
        /// </summary>
        public static string InspectText(Thing t)
        {
            try
            {
                if (t == null || t.Destroyed) return null;
                string s = t.GetInspectString();
                return string.IsNullOrEmpty(s) ? null : s.Replace("\r", "").Trim();
            }
            catch { return null; }
        }

        /// <summary>
        /// 警报悬停正文（鼠标放上去那段）。**这是白嫖层的核心**：
        /// 引擎在里面已经给出算好的数值 + 涉事人点名 + 官方处置建议。
        /// 例：Alert_LowFood → 「储存的食物可维持的天数: X」（引擎口径，含囚犯）。
        /// 失败返回 null。注意：AlertTracker.BuildDetail 已在用此接口并按实例缓存，
        /// 本方法供其他调用方复用，不要绕过 AlertTracker 的缓存重复调。
        /// </summary>
        public static string AlertExplanation(Alert a)
        {
            try
            {
                if (a == null) return null;
                string s = a.GetExplanation().Resolve();
                return string.IsNullOrEmpty(s) ? null : s.Replace("\r", "").Trim();
            }
            catch { return null; }
        }

        // ═══ ⑥ 从食物警报文案里提取引擎算好的「可维持天数」═══
        // 为什么不自己算： ColonySnapshot 原来用 营养总量 ÷ ColonistCount ÷ 1.8，
        // 而引擎口径含**囚犯**且按实际营养需求算 → 有囚犯时我们会高估天数，
        // 导致 AI 说的天数与玩家警报面板不一致。
        //
        // 反射确认：RimWorld.Planet.DaysWorthOfFoodCalculator 只有 Caravan/贸易重载，
        // **没有 Map 版**，所以地图食物天数的唯一引擎来源就是本警报文案。
        /// <summary>
        /// 从 Alert_LowFood 的悬停文案中提取「可维持天数」。
        /// 取不到（警报未激活/文案改版/解析失败）返回 -1 —— 调用方应退回原有估算。
        /// 只在食物警报激活时有值，这是引擎的设计（不缺货就不算）。
        /// </summary>
        public static float FoodDaysFromAlert()
        {
            try
            {
                List<Alert> active = AlertTracker.ActiveAlerts;
                if (active == null) return -1f;
                for (int i = 0; i < active.Count; i++)
                {
                    Alert a = active[i];
                    if (a == null || !(a is Alert_LowFood)) continue;
                    string expl = AlertExplanation(a);
                    if (string.IsNullOrEmpty(expl)) continue;
                    return ParseDaysFromLowFood(expl);
                }
                return -1f;
            }
            catch { return -1f; }
        }

        /// <summary>
        /// 解析食物警报文案里的天数。语言无关策略：找「天数标签行」后紧跟的数字。
        /// 简中：「储存的食物可维持的天数: 3.2」；英文：「Days worth of food in storage: 3.2」。
        /// 解析失败返回 -1（fail-open，绝不猜）。
        /// </summary>
        internal static float ParseDaysFromLowFood(string expl)
        {
            if (string.IsNullOrEmpty(expl)) return -1f;
            // 逐行找含「天数 / Days worth」标签的行，取该行最后一个数字
            string[] lines = expl.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string ln = lines[i];
                if (string.IsNullOrEmpty(ln)) continue;
                bool hit = ln.IndexOf("天数", StringComparison.Ordinal) >= 0
                        || ln.IndexOf("Days worth", StringComparison.OrdinalIgnoreCase) >= 0;
                if (!hit) continue;
                int colon = ln.LastIndexOf(':');
                if (colon < 0) colon = ln.LastIndexOf('：');
                string tail = colon >= 0 ? ln.Substring(colon + 1) : ln;
                float v = LastNumberIn(tail);
                if (v >= 0f) return v;
            }
            return -1f;
        }

        /// <summary>取字符串里最后一个数字（支持小数）。无数字返回 -1。</summary>
        private static float LastNumberIn(string s)
        {
            if (string.IsNullOrEmpty(s)) return -1f;
            float best = -1f;
            int i = 0;
            while (i < s.Length)
            {
                if (!char.IsDigit(s[i])) { i++; continue; }
                int start = i;
                while (i < s.Length && (char.IsDigit(s[i]) || s[i] == '.')) i++;
                string num = s.Substring(start, i - start);
                float v;
                if (float.TryParse(num, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out v) && v >= 0f)
                    best = v;
            }
            return best;
        }
    }
}
