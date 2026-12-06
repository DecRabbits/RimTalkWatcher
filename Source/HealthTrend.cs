using System;
using System.Collections.Generic;
using System.Text;
using RimWorld;
using Verse;

namespace RimTalkWatcher
{
    /// <summary>
    /// 免疫趋势诊断层（用户定调 2026-11-27：「免疫增速和进度算个趋势呗，就当诊断了」；
    /// 第四轮升级：「修，然后下线自行计算，导演系统拿的到就拿」→ **纯白嫖架构**）。
    ///
    /// ══ 架构原则（本轮定调，别再改回去）══
    /// **只说引擎给得出的结论，拿不到就沉默。** 自算推算全部下线：
    ///   - 已删：致死倒计时自算除法 (lethal−sev)/perDay（引擎没有免疫病致死倒计时，不猜）；
    ///   - 已删：相对余量危险度分档（依赖两个自算倒计时，皮之不存）；
    ///   - 已删：XML 裸基准×stat 自算免疫增速（漏引擎硬编码 ±20% 抖动，D2 定罪）。
    /// 保留的每一项都有引擎出处（1.7 真编译 + IL 双重核实，见 Tools/ApiProbe / ApiReflect）：
    ///   ① 趋势 = HediffComp_Immunizable.SeverityChangePerDay() 的**符号**（引擎净变化率，
    ///      含免疫/治疗/并发症全部修正）。**绝不做竞速除法**——会把免疫修正算两遍。
    ///   ② 免疫进度 = comp.Immunity（引擎 0~1）。
    ///   ③ 致死判定 = Hediff.IsCurrentlyLifeThreatening（引擎已考虑阶段/部位/基因）。
    ///   ④ 免疫剩余天数 = (1−进度) / EngineFacts.ImmunityGainPerDay——速率是引擎含抖动的
    ///      真实值（ImmunityChangePerTick×60000），这里只做一次单位换算除法，原料全引擎。
    ///   ⑤ 失血死亡倒计时 = EngineFacts.TicksUntilBloodDeath（HealthUtility 引擎结论，
    ///      健康面板「死于 X」同源）+ GenDate.ToStringTicksToPeriod 官方本地化。
    ///
    /// ══ 措辞纪律 ══
    /// 判断固化在代码（可单测可对账），AI 只润色语气；不给 AI 裸速率让它做除法（数值幻觉风险）。
    /// 危及生命 + 恶化 → 「病情危急，要立刻治疗」；危及生命 + 好转 → 「还在危险期，但在好转」。
    /// 引擎说能自愈的（免疫先到）不再自算对比——**没有引擎结论就不下「能扛过去」的判断**。
    ///
    /// ══ 性能纪律 ══
    /// 按需调用（医疗主题事件触发时），**不进 Tick、不进每帧**；
    /// 优先只查 TopicHeat 记名人，冷主题一次读都不做；
    /// 任何异常 → 返回 null，调用方跳过注入（fail-open，绝不抛断评论）。
    /// </summary>
    public static class HealthTrend
    {
        /// <summary>病情走向三档。措辞对齐引擎官方语气（加重/稳定/缓解）。</summary>
        public enum Trend { Unknown = 0, Worsening = 1, Holding = 2, Improving = 3 }

        /// <summary>一个人的诊断结论（纯数据，措辞在 BuildLine 里做）。全部字段引擎出处见类注释。</summary>
        public class Diagnosis
        {
            public Pawn Pawn;
            public string PawnName;
            public string DiseaseLabel;   // 病症名（引擎 LabelCap，官方译名）
            public Trend Trend;
            public float SeverityPerDay;  // 引擎净变化率（正=恶化）——只用于挑病排序，不进措辞
            public float Immunity;        // 0~1（引擎）
            public bool LifeThreatening;  // 引擎判定：当前是否危及生命
            public bool FullyImmune;
            public float DaysToImmune;    // (1−进度)/引擎真实增速；不可推算 = -1
            public int BloodDeathTicks;   // 引擎失血死亡倒计时；不流血/失败 = -1
        }

        // 严重度变化率小于此值视为僵持（约 0.01/日 = 100 天才动 1 点，叙事上等于没动）
        private const float HoldEpsilon = 0.01f;

        // 一次最多诊断几个人（预算硬上限；TopicHeat.Pawns 本身最多 4）
        private const int MaxPawns = 2;

        /// <summary>
        /// 给单个小人做免疫病诊断。没有免疫类病症/取数失败 → null。
        /// 只挑「最值得关注」的一个病：优先危及生命的，其次恶化最快的。
        /// </summary>
        public static Diagnosis Diagnose(Pawn p)
        {
            try
            {
                if (p == null || p.Dead || p.Destroyed || p.health == null
                    || p.health.hediffSet == null) return null;

                List<Hediff> hediffs = p.health.hediffSet.hediffs;
                if (hediffs == null) return null;

                Diagnosis best = null;
                float bestScore = float.MinValue;

                for (int i = 0; i < hediffs.Count; i++)
                {
                    Hediff h = hediffs[i];
                    if (h == null || h.def == null) continue;
                    HediffWithComps hc = h as HediffWithComps;
                    if (hc == null) continue;
                    HediffComp_Immunizable comp = hc.TryGetComp<HediffComp_Immunizable>();
                    if (comp == null) continue;

                    Diagnosis d = ReadOne(p, h, comp);
                    if (d == null) continue;

                    // 排序：危及生命优先，然后恶化速率大的优先
                    float score = (d.LifeThreatening ? 1000f : 0f) + d.SeverityPerDay;
                    if (score > bestScore) { bestScore = score; best = d; }
                }
                if (best != null)
                {
                    // 失血倒计时是**人级**结论（全部位流血汇总），与挑中的病无关——
                    // 引擎直接给（A 级白嫖），拿到就带上，拿不到沉默。
                    best.BloodDeathTicks = EngineFacts.TicksUntilBloodDeath(p);
                }
                return best;
            }
            catch { return null; }
        }

        /// <summary>读单个 hediff 的引擎原料。全部 API 已真编译 + IL 核实。</summary>
        private static Diagnosis ReadOne(Pawn p, Hediff h, HediffComp_Immunizable comp)
        {
            try
            {
                float perDay = comp.SeverityChangePerDay();   // 引擎算好的净变化率
                float imm = comp.Immunity;
                bool lethal = h.IsCurrentlyLifeThreatening;   // 引擎判定，不自己比阈值
                bool full = comp.FullyImmune;

                Diagnosis d = new Diagnosis();
                d.Pawn = p;
                d.PawnName = p.LabelShort ?? p.Name.ToStringShort;
                d.DiseaseLabel = h.LabelCap;
                d.SeverityPerDay = perDay;
                d.Immunity = imm;
                d.LifeThreatening = lethal;
                d.FullyImmune = full;
                d.Trend = ClassifyTrend(perDay, full);
                d.DaysToImmune = EstimateDaysToImmune(p, h, imm);
                d.BloodDeathTicks = -1;   // Diagnose 统一补（人级）
                return d;
            }
            catch { return null; }
        }

        // ══════════ 以下为纯逻辑，可离线单测（Tools/TrendTest）══════════

        /// <summary>
        /// 趋势分档（纯函数）。已完全免疫一律算好转（即便严重度还在消退途中）。
        /// perDay 是引擎净变化率：正=恶化，负=好转。
        /// 注意（D3 知情）：引擎 SeverityChangePerDay 是二值切换（免疫满前恒恶化速率），
        /// 所以实际只有两态跳变——渐进感靠免疫进度百分比补，不改判据。
        /// </summary>
        internal static Trend ClassifyTrend(float perDay, bool fullyImmune)
        {
            if (fullyImmune) return Trend.Improving;
            if (float.IsNaN(perDay) || float.IsInfinity(perDay)) return Trend.Unknown;
            if (perDay > HoldEpsilon) return Trend.Worsening;
            if (perDay < -HoldEpsilon) return Trend.Improving;
            return Trend.Holding;
        }

        /// <summary>
        /// 照引擎真实增速到完全免疫还有几天（纯函数，唯一保留的除法=单位换算）。
        /// gainPerDay 必须是 EngineFacts.ImmunityGainPerDay 的**含抖动真实值**，
        /// 不是 XML 裸基准（D2 定罪：漏 ±20% 抖动会让结论翻盘）。
        /// </summary>
        internal static float DaysToImmuneFrom(float immunity, float gainPerDay)
        {
            if (float.IsNaN(gainPerDay) || float.IsInfinity(gainPerDay)) return -1f;
            if (gainPerDay <= 0f) return -1f;               // 不涨免疫（老年病/中毒等）
            if (immunity >= 1f) return 0f;
            if (immunity < 0f) return -1f;
            return (1f - immunity) / gainPerDay;
        }

        // ══════════ 取数包装（引擎侧，失败一律 -1）══════════

        private static float EstimateDaysToImmune(Pawn p, Hediff h, float imm)
        {
            try
            {
                // D2 修复：白嫖引擎含 ±20% 抖动的真实增速（不再 XML×stat 自算）
                float gain = EngineFacts.ImmunityGainPerDay(p, h);
                if (gain <= 0f) return -1f;
                return DaysToImmuneFrom(imm, gain);
            }
            catch { return -1f; }
        }

        // ══════════ 措辞组装（导演系统包装，不给 AI 裸数值）══════════

        /// <summary>
        /// 把诊断包装成一句人话。**只说引擎给得出的**：
        /// 趋势（引擎符号）+ 免疫进度（引擎）+ 危急程度（引擎 IsCurrentlyLifeThreatening）
        /// + 免疫剩余（引擎速率换算）+ 失血倒计时（引擎结论，官方本地化）。
        /// 返回 null = 没什么可说的（不注入，省 token）。
        /// </summary>
        internal static string BuildLine(Diagnosis d)
        {
            if (d == null || string.IsNullOrEmpty(d.PawnName)
                || string.IsNullOrEmpty(d.DiseaseLabel)) return null;
            if (d.Trend == Trend.Unknown) return null;

            StringBuilder sb = new StringBuilder();
            sb.Append(d.PawnName).Append("的").Append(d.DiseaseLabel);

            switch (d.Trend)
            {
                case Trend.Worsening: sb.Append("还在加重"); break;
                case Trend.Holding: sb.Append("暂时稳住了"); break;
                case Trend.Improving: sb.Append("正在好转"); break;
            }

            // 免疫进度：只在有意义的区间提（0 和 1 都不必说）
            if (!d.FullyImmune && d.Immunity > 0.05f && d.Immunity < 0.95f)
                sb.Append("，免疫力攒到").Append((int)Math.Round(d.Immunity * 100f)).Append("%");
            else if (d.FullyImmune)
                sb.Append("，免疫已经建立");

            // 危急程度：引擎说危及生命才谈「危急」——不自己推算来不来得及（自算已下线）
            if (d.LifeThreatening)
            {
                if (d.Trend == Trend.Worsening) sb.Append("；病情危急，要立刻治疗");
                else if (d.Trend == Trend.Improving) sb.Append("；还在危险期，但在好转");
                else sb.Append("；病情危急，别拖着");
            }

            // 失血倒计时：引擎直接给的结论（健康面板同源），拿到才说
            if (d.BloodDeathTicks >= 0)
            {
                string span = PeriodText(d.BloodDeathTicks);
                if (!string.IsNullOrEmpty(span)) sb.Append("；照这个失血速度，").Append(span).Append("内会有生命危险");
            }

            return sb.Append("。").ToString();
        }

        /// <summary>
        /// tick→人可读时间段。**引擎官方格式化**（GenDate.ToStringTicksToPeriod，含本地化），
        /// 不自己拼「X天X小时」。离线单测无游戏程序集时由抽取脚本替换成桩。
        /// </summary>
        internal static string PeriodText(int ticks)
        {
            try
            {
                if (ticks < 0) return null;
                return GenDate.ToStringTicksToPeriod(ticks, true, false, true, false);
            }
            catch { return null; }
        }

        /// <summary>
        /// 医疗主题的诊断块（注入入口）。**按需调用，不进 Tick**。
        /// pawns 为 null 时不取数（冷主题零成本）；最多诊断 MaxPawns 人。
        /// 返回 null = 无可注入内容。
        /// </summary>
        public static string DiagnosisBlock(List<Pawn> pawns)
        {
            try
            {
                if (pawns == null || pawns.Count == 0) return null;
                StringBuilder sb = null;
                int shown = 0;
                for (int i = 0; i < pawns.Count && shown < MaxPawns; i++)
                {
                    Diagnosis d = Diagnose(pawns[i]);
                    if (d == null) continue;
                    string line = BuildLine(d);
                    if (string.IsNullOrEmpty(line)) continue;
                    if (sb == null) sb = new StringBuilder("病情诊断：");
                    else sb.Append(' ');
                    sb.Append(line);
                    shown++;
                }
                return sb != null ? sb.ToString() : null;
            }
            catch { return null; }
        }

        /// <summary>
        /// 单小人版（环境评论定向瞥人用）。失败/无病症返回 null。
        /// </summary>
        public static string DiagnosisLine(Pawn p)
        {
            try
            {
                Diagnosis d = Diagnose(p);
                if (d == null) return null;
                string line = BuildLine(d);
                return string.IsNullOrEmpty(line) ? null : "病情诊断：" + line;
            }
            catch { return null; }
        }
    }
}