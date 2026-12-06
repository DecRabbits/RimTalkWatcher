using System;

namespace RimTalkWatcher
{
    /// <summary>
    /// 待决信件护栏（v0.6.32）：把「收到的信 / 打开的选择弹框 / 玩家刚点的选项」
    /// 与「引擎真正触发的袭击」分开。
    ///
    /// 根因：RimWorld 的 LetterDef.pauseMode 默认是 AnyLetter（连 NegativeEvent /
    /// NeutralEvent / 所有 CustomChoiceLetter 都是），旧代码把 AnyLetter 当 Major 威胁 →
    /// 机遇信件直接走红信插队；再叠加「决策弹框」无条件 Major + 正文里「等待袭击 /
    /// 攻打别人」被主题分类当成 Battle，AI 就把它讲成「敌人要打过来了，快组织防御」。
    /// 但玩家可能只是读了信、甚至点了挂起——袭击只是接受选项之后的**假设后果**。
    ///
    /// 纪律：
    ///   ① 事实照记（时间线/常识/兴趣不受影响），只改「怎么说」；
    ///   ② 用短标记显式表明待决，不靠关键词猜——「袭击」出现在选项里不等于袭击发生；
    ///   ③ 标记只影响主题/取材/prompt 纪律，不修改游戏对象、不拦玩家操作；
    ///   ④ 纯静态、无 Verse 依赖 → 可离线断言。
    /// </summary>
    public static class ChoiceLetterGuard
    {
        /// <summary>事件标题/上下文里的短标记（带方括号防自然语言误命中）。</summary>
        public const string Marker = "【待决信件】";

        /// <summary>注入 prompt 的纪律行（只在待决事件一次性注入，核心区永不被预算砍掉）。</summary>
        public const string Discipline = Marker +
            "语义类别：待决信件——这是玩家刚收到或刚打开的选择信件；信里/选项里的袭击、攻打、进攻"
            + "只是接受之后才可能发生的假设，玩家目前可能只是读了信或挂起，还没接受。"
            + "不要说「敌人来了 / 正在逼近 / 快组织防御」，也不要用战斗播报口吻；"
            + "可以聊要不要接、代价与风险。只有引擎真的触发袭击事件，才能按正在交战来讲。";

        /// <summary>引擎 AutomaticPauseMode 的数值（Never/MajorThreat/AnyThreat/AnyLetter）。
        /// 故意用 int 而非 Verse 枚举：让权重口径能脱离引擎离线断言。</summary>
        public const int PauseMajorThreat = 1;
        public const int PauseAnyThreat = 2;

        /// <summary>只有引擎威胁档算红信；AnyLetter(3)=默认档，机遇信件/普通通知都属它。</summary>
        public static bool IsThreatPause(int pauseMode)
        {
            return pauseMode == PauseMajorThreat || pauseMode == PauseAnyThreat;
        }

        /// <summary>标题、描述或上下文任一处带标记即视为待决信件。</summary>
        public static bool IsPending(string text)
        {
            return !string.IsNullOrEmpty(text)
                && text.IndexOf(Marker, StringComparison.Ordinal) >= 0;
        }

        /// <summary>参数拼接的小工具（避免调用点反复写 + 号；只用于分类/取材查询）。</summary>
        public static bool IsPending(string a, string b, string c)
        {
            return IsPending(a) || IsPending(b) || IsPending(c);
        }
    }
}
