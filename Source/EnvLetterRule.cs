namespace RimTalkWatcher
{
    /// <summary>
    /// 环境信件判定（v0.6.36，纯静态可离线断言）：
    /// 「寒潮来袭」曾被当成「寒潮+袭击」——根因是寒潮/热浪/闪电风暴/有毒尘埃/火山冬天等
    /// 环境灾变的信件借用了引擎 ThreatSmall 橙信档（pauseMode=AnyThreat → 旧口径判 Major 红信
    /// 插队，叙事者按遇袭紧张处理）。
    ///
    /// 引擎事实：**IncidentDef.category 才是事件性质的权威**——
    ///   ThreatBig/ThreatSmall 类 incident（袭击/虫灾/狂暴动物/飞船残骸…）的信件 = 真威胁；
    ///   非威胁类 incident（Misc 等：寒潮/热浪/日蚀/太阳耀斑/流星/资源舱…）借 ThreatSmall
    ///   只是「闪屏+急促音效」的演出档，提醒玩家观看，不是袭击。
    /// 规则：信件仍先按 pauseMode 走既有口径（铁律不回退）；只有「pauseMode 判出威胁」且
    /// 「产生它的 incident 类别不是威胁类」时才降回 Normal——即修正 false-Major，不改其余。
    /// 负责送入 incident 类别的是 IncidentCorrelator（TryExecute 调用栈内层同步发生，相关性精确；
    /// 不在 incident 执行内的信件按威胁类处理 = 完全保持旧行为）。
    /// </summary>
    public static class EnvLetterRule
    {
        /// <summary>letterPauseMode=信件暂停档数值；incidentIsThreatCategory=产生信件的 incident 是否威胁类别（不在 incident 内=按 true 处理）。</summary>
        public static bool IsThreat(int letterPauseMode, bool incidentIsThreatCategory)
        {
            if (!ChoiceLetterGuard.IsThreatPause(letterPauseMode)) return false; // 原口径：非威胁档不升级
            return incidentIsThreatCategory;                                     // 新口径：非威胁类 incident 的橙信是演出档
        }

        /// <summary>环境事件说明句（注入上下文，给 AI 与网页看——防「寒潮=袭击」误读）。</summary>
        public static string Context
        {
            get { return "事件性质：环境/天气类事件（引擎橙信 ThreatSmall 只是提醒观看的演出档——不是袭击，不用组织防御）"; }
        }
    }
}
