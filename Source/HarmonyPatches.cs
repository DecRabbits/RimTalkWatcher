using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;

namespace RimTalkWatcher
{
    /// <summary>
    /// Harmony 补丁：拦截关键游戏事件 → 通知 Watcher。
    /// 全部 Postfix，只读不修改，零风险。
    /// </summary>

    /// <summary>
    /// 信件权重统一入口（v0.6.40 对抗性验收收敛）：EnvLetterRule.IsThreat 是唯一判定来源——
    /// pauseMode 原口径先判（ChoiceLetterGuard），判出威胁再看来源 incident 类别（关联器）。
    /// 三个 ReceiveLetter 补丁共用，杜绝三份内联实现漂移。
    /// </summary>
    internal static class LetterGate
    {
        /// <summary>out isEnv = 环境灾变橙信（非袭击）。返回真实权重（Major=红信插队）。</summary>
        public static EventWeight WeightOf(LetterDef def, out bool isEnv)
        {
            isEnv = false;
            if (def == null) return EventWeight.Normal;
            bool threatClass = ChoiceLetterGuard.IsThreatPause((int)def.pauseMode);
            bool realThreat = threatClass
                && EnvLetterRule.IsThreat((int)def.pauseMode, IncidentCorrelator.CurrentIsThreatCategory);
            isEnv = threatClass && !realThreat;
            return realThreat ? EventWeight.Major : EventWeight.Normal;
        }
    }

    /// <summary>
    /// 信件轻重唯一口径（v0.6.32 定，v0.6.36 起判定收敛到 EnvLetterRule——本类只留色调读取）：
    /// 只有引擎定义的威胁类信件才算红信插队（且来源 incident 是威胁类别，见 EnvLetterRule）。
    /// ★ AnyLetter 是 LetterDef.pauseMode 的默认值（NegativeEvent / NeutralEvent /
    ///   所有 CustomChoiceLetter 和绝大多数 mod 机遇信件都没显式写 pauseMode）——
    ///    旧代码把它当 Major，导致「读了没接的选择信」也走紧急通道，是误判根因。
    /// </summary>
    internal static class LetterWeightUtil
    {
        /// <summary>v0.6.33：引擎颜色档（0-1 float Color → 255 整数）交给纯静态 LetterTone。
        /// 只作语气提示，不参与权重判定——权重口径在 EnvLetterRule（pauseMode + incident 类别）。</summary>
        public static string Tone(LetterDef def)
        {
            if (def == null) return null;
            UnityEngine.Color c = def.color;
            return LetterTone.Of(def.defName, c.r, c.g, c.b);
        }
    }

    /// <summary>
    /// incident→信件调用栈关联器（v0.6.36）：IncidentWorker.TryExecute 的 Prefix 记当前
    /// incident 类别是否威胁类，Finalizer 清除；LetterStack.ReceiveLetter 在其内层同步发生，
    /// 由此精确知道「这封信是哪类 incident 发的」。不在 incident 内 = false → 信件按旧口径处理。
    /// </summary>
    internal static class IncidentCorrelator
    {
        internal static bool CurrentIsThreatCategory;

        internal static void Push(IncidentWorker worker)
        {
            IncidentDef def = worker != null ? worker.def : null;
            CurrentIsThreatCategory = def != null && def.category != null
                && (def.category == IncidentCategoryDefOf.ThreatBig
                    || def.category == IncidentCategoryDefOf.ThreatSmall);
        }

        internal static void Pop() { CurrentIsThreatCategory = false; }
    }

    // ───────── 拦截 Incidents（袭击/虫灾/商队/疾病/信使……） ─────────
    [HarmonyPatch(typeof(IncidentWorker), "TryExecute")]
    public static class Patch_IncidentTryExecute
    {
        // v0.6.36：Prefix 记录当前 incident 类别（ReceiveLetter 在内层同步发生 → 信件可关联到来源事件性质）
        public static void Prefix(IncidentWorker __instance) { IncidentCorrelator.Push(__instance); }
        // Finalizer 保证异常路径也清栈（防下一次信件误关联）
        public static void Finalizer() { IncidentCorrelator.Pop(); }

        public static void Postfix(IncidentWorker __instance, ref bool __result, IncidentParms parms)
        {
            if (!__result) return;
            if (__instance == null || __instance.def == null) return;

            string title = __instance.def.label;
            string desc  = __instance.def.description;

            WatcherEventLog.Add(title);

            // 轻重：ThreatBig（袭击/崩溃等威胁类）→ Major
            EventWeight weight = EventWeight.Normal;
            if (__instance.def.category == IncidentCategoryDefOf.ThreatBig)
                weight = EventWeight.Major;

            WorldComp_Watcher comp = WorldComp_Watcher.Current;
            if (comp != null)
                comp.OnIncident(title, desc, parms, weight, __instance.def);
        }
    }

    // ───────── 拦截 Letter 对象版（4 参重载：ReceiveLetter(Letter letter, string debugInfo, int delayTicks, bool playSound)） ─────────
    // 1.7 适配：原方法参数名为 let（1.6 为 letter），改用 [HarmonyArgument] 按位置注入，双版本通吃。
    [HarmonyPatch(typeof(LetterStack), "ReceiveLetter",
        new Type[] { typeof(Letter), typeof(string), typeof(int), typeof(bool) })]
    public static class Patch_ReceiveLetter
    {
        public static void Postfix([HarmonyArgument(0)] Letter letter)
        {
            if (letter == null) return;

            string label = letter.Label;
            WatcherEventLog.Add(label);

            // 轻重：只有引擎威胁类（MajorThreat/AnyThreat）= Major；AnyLetter 是默认暂停档，
            // 机遇信件/普通通知全用它，不能当威胁（v0.6.32）。
            // v0.6.36：环境灾变的橙信（incident 非威胁类别）降回 Normal——不是袭击
            // 轻重唯一口径在 EnvLetterRule（经 LetterGate 统一入口，三补丁零漂移）
            bool envLetter;
            EventWeight weight = LetterGate.WeightOf(letter.def, out envLetter);

            WorldComp_Watcher comp = WorldComp_Watcher.Current;
            if (comp != null)
                comp.OnLetter(label, letter, weight, LetterWeightUtil.Tone(letter.def), envLetter);
        }
    }

    // ───────── 拦截团队领主解散（LordManager.RemoveLord）——商队/访客「离开」的精确信号 ─────────
    // 第 33 轮：Lord = 每次到访的临时团队实体（LordMaker.MakeNewLord 建，解散即 RemoveLord）。
    // 正常离开/被歼灭/成员全失都走这个收口点 → VisitorSessions 据此闭会话，
    // 同场访问的后续行为（摆摊/付费）不再触发评论。Postfix 只读，零侵入。
    [HarmonyPatch(typeof(Verse.AI.Group.LordManager), "RemoveLord")]
    public static class Patch_LordRemoved
    {
        // ★v0.6.25 修复：1.7 该参数改名 oldLord（原 lord），按名注入 Harmony 绑定失败 →
        // PatchAll 从本类起中断，其后全部补丁类（收信/警报/救援/治疗/字幕对话图标）静默失联，
        // Player.log 报 "Parameter lord not found"。改按位置取参（项目既有纪律）。
        public static void Postfix([HarmonyArgument(0)] Verse.AI.Group.Lord lord)
        {
            VisitorSessions.OnLordRemoved(lord);
        }
    }
    // ───────── 拦截商队/访客信件（10 参重载——蓝色商队/越狱红色信件都走这里） ─────────
    // ReceiveLetter(TaggedString label, TaggedString text, LetterDef def, LookTargets lookTargets,
    //               Faction relatedFaction, Quest quest, List<ThingDef> hyperlinkThingDefs,
    //               String debugInfo, Int32 delayTicks, Boolean playSound)
    // ★修复：Postfix 参数名必须与原方法参数名一致（Harmony 按名注入）——之前写成 textLetterDef
    //   （≠ def）→ 恒 null → 红色信件权重恒 Normal → 不插队被冷却吞掉（越狱无反应的根因）
    // 1.7 适配：1.7 中该参数名回到 textLetterDef，改用 [HarmonyArgument] 按位置注入，双版本通吃。
    [HarmonyPatch(typeof(LetterStack), "ReceiveLetter",
        new Type[] { typeof(TaggedString), typeof(TaggedString), typeof(LetterDef), typeof(LookTargets),
                     typeof(Faction), typeof(Quest), typeof(List<ThingDef>), typeof(string),
                     typeof(int), typeof(bool) })]
    public static class Patch_ReceiveLetterWithFaction
    {
        public static void Postfix([HarmonyArgument(0)] TaggedString label, [HarmonyArgument(1)] TaggedString text,
            [HarmonyArgument(2)] LetterDef def, [HarmonyArgument(4)] Faction relatedFaction)
        {
            if (label == null) return;

            string labelStr = label.ToString();
            WatcherEventLog.Add(labelStr);

            // 轻重唯一口径在 EnvLetterRule（经 LetterGate 统一入口）
            bool envLetter;
            EventWeight weight = LetterGate.WeightOf(def, out envLetter);

            string factionDesc = "";
            if (relatedFaction != null)
            {
                factionDesc += "商队/访客派系：" + relatedFaction.Name;
                if (relatedFaction.def != null)
                {
                    factionDesc += "（" + relatedFaction.def.label + "，"
                        + (relatedFaction.def.humanlikeFaction ? "人类派系" : "非人派系") + "）";
                }
            }

            WorldComp_Watcher comp = WorldComp_Watcher.Current;
            if (comp != null)
                comp.OnLetterWithText(labelStr, text != null ? text.ToString() : "",
                    def != null ? def.defName : "letter",
                    factionDesc, weight, relatedFaction, LetterWeightUtil.Tone(def), envLetter);
        }
    }

    // ───────── 拦截普通文本信件（6 参重载——无派系的日常信件） ─────────
    // ReceiveLetter(TaggedString label, TaggedString text, LetterDef def, String debugInfo,
    //               Int32 delayTicks, Boolean playSound)
    [HarmonyPatch(typeof(LetterStack), "ReceiveLetter",
        new Type[] { typeof(TaggedString), typeof(TaggedString), typeof(LetterDef),
                     typeof(string), typeof(int), typeof(bool) })]
    public static class Patch_ReceiveLetterPlain
    {
        // ★修复：参数名 def（之前 textLetterDef ≠ 原方法名 → 恒 null → 权重恒 Normal）
        // 1.7 适配：改用 [HarmonyArgument] 按位置注入，双版本通吃。
        public static void Postfix([HarmonyArgument(0)] TaggedString label, [HarmonyArgument(1)] TaggedString text,
            [HarmonyArgument(2)] LetterDef def)
        {
            if (label == null) return;

            string labelStr = label.ToString();
            WatcherEventLog.Add(labelStr);

            // 轻重唯一口径在 EnvLetterRule（经 LetterGate 统一入口）
            bool envLetter;
            EventWeight weight = LetterGate.WeightOf(def, out envLetter);

            WorldComp_Watcher comp = WorldComp_Watcher.Current;
            if (comp != null)
                comp.OnLetterWithText(labelStr, text != null ? text.ToString() : "",
                    def != null ? def.defName : "letter", "", weight, null, LetterWeightUtil.Tone(def), envLetter);
        }
    }

    // ───────── 拦截 Messages（底部滚动消息） ─────────
    // ★调查报告（08-23）：Verse.Messages.Message 有 4 个静态重载，之前只 Patch 了 3 参版——
    //   带 LookTargets（事件地点）的 4 参/5 参重载漏拦截（商队抵达提示/任务/仪式/灰白日常大多走带目标的）
    //   →「蓝色/灰白响应弱」根因。现补全全部重载。
    [HarmonyPatch(typeof(Verse.Messages), "Message",
    new Type[] { typeof(string), typeof(MessageTypeDef), typeof(bool) })]
    public static class Patch_MessagesMessage
    {
        public static void Postfix(string text)
        {
            if (string.IsNullOrEmpty(text)) return;

            WatcherEventLog.Add(text);

            WorldComp_Watcher comp = WorldComp_Watcher.Current;
            if (comp != null)
                comp.OnMessage(text);
        }
    }

    // 带 LookTargets + Quest（任务节点等全量通知）
    [HarmonyPatch(typeof(Verse.Messages), "Message",
    new Type[] { typeof(string), typeof(LookTargets), typeof(MessageTypeDef), typeof(Quest), typeof(bool) })]
    public static class Patch_MessagesMessageTargetsQuest
    {
        public static void Postfix(string text)
        {
            if (string.IsNullOrEmpty(text)) return;

            WatcherEventLog.Add(text);

            WorldComp_Watcher comp = WorldComp_Watcher.Current;
            if (comp != null)
                comp.OnMessage(text);
        }
    }

    // 带 LookTargets（无 Quest——商队抵达提示/仪式/灰白日常）
    [HarmonyPatch(typeof(Verse.Messages), "Message",
    new Type[] { typeof(string), typeof(LookTargets), typeof(MessageTypeDef), typeof(bool) })]
    public static class Patch_MessagesMessageTargets
    {
        public static void Postfix(string text)
        {
            if (string.IsNullOrEmpty(text)) return;

            WatcherEventLog.Add(text);

            WorldComp_Watcher comp = WorldComp_Watcher.Current;
            if (comp != null)
                comp.OnMessage(text);
        }
    }

    // ───────── 拦截 Alert 警报系统（食物不足/缺御寒衣物/缺研究项目等常驻警告） ─────────
    [HarmonyPatch(typeof(AlertsReadout), "CheckAddOrRemoveAlert")]
    public static class Patch_CheckAddOrRemoveAlert
    {
        public static void Postfix(Alert alert, bool forceRemove)
        {
            if (alert == null) return;

            // forceRemove=true 或不再激活 → 解除；否则 → 激活
            if (forceRemove || !alert.Active)
                AlertTracker.Remove(alert);
            else
            {
                // P0 修复：去 tick 化——仅当「首次激活」（从无到有，或解除后重新激活）
                // 才进入评论管线；其余 tick 的重复调用不再触发（否则首 tick 被 in-flight
                // 吞掉后 5 分钟同警报全被 SameEventReady 拒，急救/崩溃风险永远没反应）
                if (!AlertTracker.SetActive(alert)) return;

                // 轻重：按警报优先级（字符串比较，避免枚举名版本差异）
                EventWeight weight = EventWeight.Minor;
                string prio = alert.Priority.ToString();
                if (prio == "Critical" || prio == "High")
                    weight = EventWeight.Major;
                else if (prio == "Medium")
                    weight = EventWeight.Normal;

                WorldComp_Watcher comp = WorldComp_Watcher.Current;
                if (comp != null)
                    comp.OnAlert(alert, alert.Label, weight, alert.Priority.ToString());
            }
        }
    }

    // ───────── P1 修复：救援开始（有人着手去救倒地者——友方/中立/殖民者都报） ─────────
    // 1.6 API：WorkGiver 用 JobOnThing(Pawn, Thing, bool)（旧 TryGiveJob 已移除）；
    // Job 类全名 Verse.AI.Job（1.6 从 Verse.Job 移入 Verse.AI 命名空间）。
    // thing = 倒地者（受援者），非 null 的 Job = 救援作业已被安排（有人开始去救）
    // 1.7 适配：原方法第二参名为 t（非 thing），改用 [HarmonyArgument] 按位置注入。
    [HarmonyPatch(typeof(WorkGiver_RescueDowned), "JobOnThing")]
    public static class Patch_RescueStarted
    {
        public static void Postfix(WorkGiver_RescueDowned __instance, Pawn pawn,
            [HarmonyArgument(1)] Thing thing, ref Verse.AI.Job __result)
        {
            if (__result == null) return;
            Pawn downed = thing as Pawn;
            if (downed == null) return;
            WorldComp_Watcher comp = WorldComp_Watcher.Current;
            if (comp != null)
                comp.OnPawnRescue(downed);
        }
    }

    // ───────── P1 修复：救治开始（有人着手治疗伤员） ─────────
    // v0.6.25 主客体修正：__instance.pawn 是 JobDriver 持有者=执行治疗的医生，
    // 病人是 job.targetA.Pawn（Deliveree）。旧代码把医生传成「接受治疗的人」，
    // 叙事者据此脑补「医生也病了」（玩家实测报错：医生去治疗纳米机械感染病人，
    // 她却报道「医生 也倒下了」）。
    [HarmonyPatch(typeof(JobDriver_TendPatient), "Notify_Starting")]
    public static class Patch_TendStarted
    {
        public static void Postfix(JobDriver_TendPatient __instance)
        {
            try
            {
                if (__instance == null || __instance.pawn == null) return;
                Pawn patient = __instance.job != null && __instance.job.targetA != null
                    ? __instance.job.targetA.Pawn : null;
                if (patient == null) return;
                WorldComp_Watcher comp = WorldComp_Watcher.Current;
                if (comp != null)
                    comp.OnPawnTendStarted(patient, __instance.pawn);
            }
            catch { }
        }
    }

    // ───────── D1 修复：免疫病出现（判据=有 Immunizable comp，不再按 defName 猜） ─────────
    // 旧判据 defName.Contains("infect") 只抓得到 WoundInfection（全 DLC 12 个免疫病里的 1 个），
    // 流感/瘟疫/疟疾/昏睡病/婴儿病全漏 → HealthTrend 诊断层半瘫（对抗式验收 D1，覆盖率 8%）。
    // 新判据语义正确：要诊断的就是免疫病。过滤：
    //   ① 读档期不报（PostConstruct 也走 AddDirect——读档重建病症不是新发病）；
    //   ② 引擎标记不可见的阶段不报（ToxicBuildup 初始阶段 becomeVisible=false，玩家面板都看不到）；
    //   ③ 慢性病（老年病/动脉阻塞）不在此报——那是「状态」不是「新闻」，生日/衰老另有事件通道。
    [HarmonyPatch(typeof(HediffSet), "AddDirect")]
    public static class Patch_HediffInfection
    {
        public static void Postfix(HediffSet __instance, Hediff hediff)
        {
            try
            {
                if (hediff == null || hediff.def == null) return;
                if (Scribe.mode != LoadSaveMode.Inactive) return;   // 读档重建 ≠ 新发病
                HediffWithComps hc = hediff as HediffWithComps;
                if (hc == null || hc.TryGetComp<HediffComp_Immunizable>() == null) return;
                if (!hediff.def.isBad || hediff.def.chronic) return;
                if (!hediff.Visible) return;
                if (__instance == null || __instance.pawn == null) return;
                WorldComp_Watcher comp = WorldComp_Watcher.Current;
                if (comp != null)
                    comp.OnPawnInfected(__instance.pawn, hediff);
            }
            catch { }
        }
    }

    // ───────── 拦截研究：玩家开新研究 / 研究完成 ─────────
    [HarmonyPatch(typeof(ResearchManager), "SetCurrentProject")]
    public static class Patch_ResearchSetProject
    {
        public static void Postfix(ResearchProjectDef proj)
        {
            if (proj == null) return;

            WatcherEventLog.Add("研究开始：" + proj.LabelCap);

            WorldComp_Watcher comp = WorldComp_Watcher.Current;
            if (comp != null)
                comp.OnResearch("开始", proj, EventWeight.Minor);
        }
    }

    [HarmonyPatch(typeof(ResearchManager), "FinishProject")]
    public static class Patch_ResearchFinishProject
    {
        // FinishProject(ResearchProjectDef proj, bool doCompletionDialog, Pawn researcher, bool doCompletionLetter)
        public static void Postfix(ResearchProjectDef proj)
        {
            if (proj == null) return;

            WatcherEventLog.Add("研究完成：" + proj.LabelCap);

            WorldComp_Watcher comp = WorldComp_Watcher.Current;
            if (comp != null)
                comp.OnResearch("完成", proj, EventWeight.Normal);
        }
    }

    // ───────── 选择信弹框：去重标记 + 选项文字提取（v0.6.33） ─────────
    // 构造入口（Dialog_NodeTreeWithFactionInfo..ctor）先于 OpenLetter Postfix 触发——
    // 构造入口处理过的标题打标，OpenLetter 兜底入口同帧消费，避免同一弹框双播。
    internal static class ChoiceDialogHandled
    {
        private static string _pendingTitle;
        public static void Mark(string title) { _pendingTitle = title; }
        public static bool Consume(string title)
        {
            if (_pendingTitle == null || title == null || _pendingTitle != title) return false;
            _pendingTitle = null;
            return true;
        }
    }

    internal static class ChoiceDialogOptions
    {
        private static readonly FieldInfo TextField = typeof(DiaOption).GetField("text",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

        /// <summary>选项最多取前 4 个；DiaOption.text 是 protected 字段，反射读。</summary>
        public static string Extract(IEnumerable<DiaOption> choices)
        {
            if (choices == null) return "";
            string options = "";
            int count = 0;
            try
            {
                foreach (DiaOption opt in choices)
                {
                    if (opt == null) continue;
                    string t = TextField != null ? TextField.GetValue(opt) as string : null;
                    if (string.IsNullOrEmpty(t)) continue;
                    if (count > 0) options += " / ";
                    options += t;
                    count++;
                    if (count >= 4) break;
                }
            }
            catch { }
            return options;
        }
    }

    // ───────── 统一入口：选择信弹框构造（override OpenLetter 的信件不再漏抓） ─────────
    // DeathLetter / NewQuestLetter 等 override 了 OpenLetter，旧补丁只挂基类 → 选项漏抓。
    // 所有 ChoiceLetter 弹框最终都 new Dialog_NodeTreeWithFactionInfo；构造函数是统一出口。
    // ★该弹框类也用于任务对话/商队勒索/档案回访——用 ChoiceDialogBridge 反查在列信件，只放行真信件。
    [HarmonyPatch]
    public static class Patch_ChoiceDialogConstruct
    {
        public static MethodBase TargetMethod()
        {
            try
            {
                return AccessTools.Constructor(typeof(Dialog_NodeTreeWithFactionInfo),
                    new Type[] { typeof(DiaNode), typeof(Faction), typeof(bool), typeof(bool), typeof(string) });
            }
            catch { return null; } // 引擎签名变了就跳过本补丁，不影响其余补丁（双版本纪律）
        }

        public static void Postfix([HarmonyArgument(0)] DiaNode nodeRoot,
            [HarmonyArgument(1)] Faction faction, [HarmonyArgument(4)] string title)
        {
            if (nodeRoot == null) return;
            try
            {
                string text = nodeRoot.text != null ? nodeRoot.text.ToString() : "";
                ChoiceLetter matched = null;
                List<Letter> letters = Find.LetterStack.LettersListForReading;
                for (int i = 0; i < letters.Count; i++)
                {
                    ChoiceLetter cl = letters[i] as ChoiceLetter;
                    if (cl == null) continue;
                    string lt = cl.Text != null ? cl.Text.ToString() : "";
                    if (ChoiceDialogBridge.IsLetterDialog(text, title, lt, cl.Label.ToString()))
                    {
                        matched = cl;
                        break;
                    }
                }
                if (matched == null) return; // 非信件弹框（任务对话/商队勒索/档案回访）

                // 展示标题统一用信件 Label——与 OpenLetter 兜底入口同口径，保证去重命中。
                string displayTitle = matched.Label.ToString();
                ChoiceDialogHandled.Mark(displayTitle);
                WatcherEventLog.Add("玩家决策弹框：" + displayTitle);

                WorldComp_Watcher comp = WorldComp_Watcher.Current;
                if (comp != null)
                    comp.OnChoiceLetter(displayTitle, text, ChoiceDialogOptions.Extract(nodeRoot.options), faction);
            }
            catch { }
        }
    }

    // ───────── 兜底：基类 OpenLetter（构造补丁因签名差异失效时仍能抓普通选择信） ─────────
    [HarmonyPatch(typeof(ChoiceLetter), "OpenLetter")]
    public static class Patch_ChoiceLetterOpen
    {
        public static void Postfix(ChoiceLetter __instance)
        {
            if (__instance == null) return;

            string title = __instance.Label.ToString();
            if (ChoiceDialogHandled.Consume(title)) return; // 构造入口已处理同标题弹框

            string text = "";
            if (__instance.Text != null) text = __instance.Text.ToString();
            string options = "";
            try { options = ChoiceDialogOptions.Extract(__instance.Choices); } catch { }

            WatcherEventLog.Add("玩家决策弹框：" + title);

            WorldComp_Watcher comp = WorldComp_Watcher.Current;
            if (comp != null)
                comp.OnChoiceLetter(title, text, options, __instance.relatedFaction);
        }
    }

    // ───────── 拦截玩家点选选项（DiaOption.Activate 是所有对话/弹框选项的统一执行点） ─────────
    // v0.6.33：只认带派系信息的信件弹框（Dialog_NodeTreeWithFactionInfo）——
    // 交易/制作/审讯等普通对话的选项不再误报成「玩家选择」。
    [HarmonyPatch(typeof(DiaOption), "Activate")]
    public static class Patch_DiaOptionActivate
    {
        public static void Postfix(DiaOption __instance)
        {
            if (__instance == null) return;
            if (!(__instance.dialog is Dialog_NodeTreeWithFactionInfo)) return;

            string optionText = "";
            try
            {
                FieldInfo textField = typeof(DiaOption).GetField("text",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (textField != null) optionText = textField.GetValue(__instance) as string;
            }
            catch { }
            if (string.IsNullOrEmpty(optionText)) return;

            WatcherEventLog.Add("玩家选择：" + optionText);

            WorldComp_Watcher comp = WorldComp_Watcher.Current;
            if (comp != null)
                comp.OnPlayerChoice(optionText);
        }
    }

    // ───────── 任务列表：玩家点开具体任务 → 任务簿记账（v0.6.34）─────────
    // 只认「选择发生变化」：PreOpen 会拿旧 selected 再调一次 Select，同任务重复点行也不重复计数。
    // Select(null)（切页签/删除后清空）不记；接受/忽略后引擎再 Select 同一任务也不重复记。
    [HarmonyPatch]
    public static class Patch_QuestSelect
    {
        private static readonly FieldInfo SelectedField =
            AccessTools.Field(typeof(MainTabWindow_Quests), "selected");

        public static MethodBase TargetMethod()
        {
            try
            {
                return AccessTools.Method(typeof(MainTabWindow_Quests), "Select",
                    new Type[] { typeof(Quest) });
            }
            catch { return null; } // 引擎签名变了就跳过本补丁，不影响其余补丁
        }

        public static void Prefix(MainTabWindow_Quests __instance, Quest quest)
        {
            if (__instance == null || quest == null) return;
            try
            {
                Quest previous = SelectedField != null
                    ? SelectedField.GetValue(__instance) as Quest
                    : Traverse.Create(__instance).Field("selected").GetValue<Quest>();
                if (ReferenceEquals(previous, quest)) return;
                QuestLedgerStore.NoteView(quest);
            }
            catch { }
        }
    }

    // ───────── RimTalk 设置变更自动继承（v0.6.36）─────────
    // RimTalk 设置页保存（一键切换 Player2/Google 卡、改 key/模型、云配置轮换）→ LoadedModManager
    // 调 WriteSettings → 这里立即对账继承，不用重进世界。墙钟 5 秒 CheckStale 是兜底
    // （暂停态 Root.Update 照跑）。TargetMethod 弹性解析，RimTalk 缺失则跳过本补丁。
    [HarmonyPatch]
    public static class Patch_RimTalkWriteSettings
    {
        public static MethodBase TargetMethod()
        {
            try
            {
                return AccessTools.Method(GenTypes.GetTypeInAnyAssembly("RimTalk.Settings"), "WriteSettings");
            }
            catch { return null; }
        }

        public static void Postfix()
        {
            RimSettingsReader.Invalidate();
            RimSettingsReader.CheckStale();
        }
    }

    // ───────── 导演台心跳：暂停时 WorldComponentTick 停跑（快照停更+命令积压），
    // Root.Update 在暂停时仍每帧执行——postfix 心跳补上暂停态的命令消费与快照发布。 ─────────
    // TargetMethod 弹性解析：1.6(Unity Mono)/1.7(Waylith) 的 Verse.Root 结构有差异时
    // 返回 null 只跳过本补丁，不影响 PatchAll 其余补丁。
    [HarmonyPatch]
    public static class Patch_RootUpdateDirectorPulse
    {
        public static MethodBase TargetMethod()
        {
            try { return AccessTools.Method(typeof(Verse.Root), "Update"); }
            catch { return null; }
        }

        public static void Postfix()
        {
            // 侧车延迟落盘（与导演台无关也要跑：AI 结算的 Learn 同样走脏标记；
            // 内部一个 bool 判断，未脏时零开销）。放 DirectorPulse 之前——不受 DirectorServer.Running 门控。
            ColonyKnowledge.FlushIfDue();
            // 任务簿暂停态同步（v0.6.34）：游戏暂停时 WorldComponentTick 停跑、tick 节流永假，
            // 这里按墙钟 2 秒补一次，接受/忽略/暂停期结束跃迁也能及时落账。
            QuestLedgerStore.SyncIfDue();
            // AI 配置自动继承（v0.6.36）：墙钟 5 秒对账 RimTalk 当前 API（签名变了才 Refresh），
            // 暂停态下在 RimTalk 设置页一键切 Player2 也能即时跟随。
            RimSettingsReader.CheckStale();
            // 网页设置延迟落盘（未脏时一个 bool 判断零开销；与导演台开关无关也要跑）
            WorldComp_Watcher.FlushSettingsIfDue();
            // 每帧调用；DirectorPulse 内部自带 Running/Game 判空 + 真实时间节流，开销可忽略
            WorldComp_Watcher.DirectorPulse();
        }
    }
}