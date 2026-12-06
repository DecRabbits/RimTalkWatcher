using System;
using RimWorld;
using Verse;

namespace RimTalkWatcher
{
    public static class NarratorHelper
    {
        public static string GetDisplayName(int mode, string customName, string fallback)
        {
            // 只有 mode 0（自动识别）用游戏叙事者的名字；mode 1/2/3 一律自定义名/回退名。
            // mode 3（默认大肥鱼·全自动·无游戏内叙事者）天然不读 Find.Storyteller。
            if (mode == 0)
            {
                try { if (Find.Storyteller != null && Find.Storyteller.def != null) return Find.Storyteller.def.label; }
                catch { }
                return fallback;
            }
            if (!string.IsNullOrEmpty(customName)) return customName;
            return fallback;
        }

        /// <summary>
        /// 游戏叙事者简介（mode 0 自动读取当人格）——StorytellerDef.description 是游戏自带的
        /// 叙事者人格文本（如 Cassandra「稳步提升难度」/Randy「完全随机」），自动读取即「以叙事者
        /// 简介为角色」，无需玩家填。读不到时回退到硬编码中文简介。
        /// </summary>
        public static string GetNarratorPersona()
        {
            try
            {
                if (Find.Storyteller != null && Find.Storyteller.def != null)
                {
                    string label = Find.Storyteller.def.label;
                    string desc = Find.Storyteller.def.description;
                    if (!string.IsNullOrEmpty(desc))
                    {
                        // v0.6.6：包装语跟随游戏语言（label/desc 本身是游戏翻译）
                        return OutputLanguage.IsChinese()
                            ? "我是游戏叙事者 " + label + "。「" + desc + "」"
                            : "I am the game's storyteller " + label + ". \"" + desc + "\"";
                    }
                    return GetAutoIntro();
                }
            }
            catch { }
            return GetAutoIntro();
        }

        public static string GetAutoIntro()
        {
            try
            {
                if (Find.Storyteller != null && Find.Storyteller.def != null)
                {
                    string defName = Find.Storyteller.def.defName;
                    string label = Find.Storyteller.def.label;
                    switch (defName)
                    {
                        case "CassandraClassic":
                            return OutputLanguage.IsChinese()
                                ? "我是 " + label + "，经典叙事者。稳步提升难度。"
                                : "I am " + label + ", the classic storyteller. Steadily raising the stakes.";
                        case "RandyRandom":
                            return OutputLanguage.IsChinese()
                                ? "我是 " + label + "，随机的化身。什么都有可能发生。"
                                : "I am " + label + ", randomness incarnate. Anything can happen.";
                        case "PhoebeChill":
                            return OutputLanguage.IsChinese()
                                ? "我是 " + label + "，温和叙事者。偶尔来点小插曲。"
                                : "I am " + label + ", the gentle storyteller. Occasional light twists.";
                        default:
                            return OutputLanguage.IsChinese() ? "我是 " + label + "。" : "I am " + label + ".";
                    }
                }
            }
            catch { }
            return OutputLanguage.IsChinese() ? "我是观察者。" : "I am an observer.";
        }

        public static string BuildSystemPrompt(int mode, string customName, string customPersonality, string narratorIntro)
        {
            // 空名回退（运行时翻译已就绪；旧版本把未翻译 key 存进配置的情况已被 Mod 构造清洗为空）
            if (string.IsNullOrEmpty(customName))
                customName = "RimTalkWatcher.Settings.DefaultName".Translate();

            // 注意力守则（全局视角优先，小人仅作点缀）——正面引导，避免矫正过火
            // P2 修复：不再引导「财富、食物储备」数字（财富计数不准、营养总量非天数），
            // 改为「用程度评论经济与储备」；追加数据纪律——演出永远不复述精确数字
            string attentionRule = "\n\n你主要从殖民地整体视角观察与评论：经济与储备（用程度描述，"
                + "不要报精确数字）、季节、事件本身、建设与研究进度。\n"
                + "小人个体只在有值得一提的事时（受伤、极端心情、重大成就、关系变化）才谈论，"
                + "并且不必每次都提小人。\n"
                + "\n警报语义（重要）：「内部警报」来自殖民地管理面板，是自家事务的待办提醒"
                + "（物资短缺、设备待修、衣物破旧、健康问题等内部状态），"
                + "不是殖民地外发生的事件——不得解读为外来者、乞丐、商队或袭击抵达；"
                + "警报条数多只说明待办事项多，不说明危险临近。"
                + "警报只是背景待办，很少值得专门评论。\n"
                + "\n数据纪律（重要）：附带的殖民地状态与事件数字只是你的信息来源，"
                + "你的演出永远不要复述其中的精确数字（银币数、天数、百分比、人数）。"
                + "要用程度与具象说法表达：经济（拮据/温饱/小康/富庶）、"
                + "食物（危机/紧张/够用/充足）、战斗规模（小股/中等/大举）、"
                + "人数（几个/十几个/几十个）。保持叙事者口吻，你不是播报员。\n";

            // 人格设定（每个模式不同来源，但注入方式统一）：
            // 调用方一律经 WorldComp.EffectivePersonality 取「生效人格」——
            // showCustomPersonality 未勾选时传空串（自定义人格/大肥鱼默认人格都不参与）。
            // mode 0 = 自动识别=单纯游戏叙事者：空串 → GetNarratorPersona（叙事者简介）；
            // mode 1/2/3 = 空串 → 回退「有个人味道的观察者」（mode 2/3 未勾选时网页显示 🐋 大肥鱼接管中，
            //          语义=默认人格即大肥鱼；勾选后玩家文本替代）。
            // mode 3（默认大肥鱼·全自动·无游戏内叙事者）与 mode 2 同构，但绝不读 Find.Storyteller——
            // 名字/人格/频道都与游戏叙事者无关（GetDisplayName/BuildChannels 同纪律）。
            string personalityBlock = "";
            string personaSource = "";
            if (mode == 0)
            {
                if (!string.IsNullOrEmpty(customPersonality))
                    personaSource = customPersonality;
                else
                    personaSource = GetNarratorPersona();
            }
            else
            {
                if (!string.IsNullOrEmpty(customPersonality))
                    personaSource = customPersonality;
                else
                    personaSource = "有个人味道的观察者——性格鲜明、有自己的口吻";
            }

            if (!string.IsNullOrEmpty(personaSource))
            {
                // v0.6.6（验收条件2）：非中文语言时系统层剥离伪系统级标记——
                // 弱本地模型（Local/LM Studio）会把 LANG_ZH_CN_ONLY / 【PERSONA_LOAD】当系统指令
                if (!OutputLanguage.IsChinese())
                    personaSource = personaSource
                        .Replace("LANG_ZH_CN_ONLY", "")
                        .Replace("【PERSONA_LOAD】", "")
                        .Trim();

                // v0.6.4：AI 输出语言诱导 = 改人格里的语言标记（auto 时原文不动，不加不减）
                personaSource = OutputLanguage.ApplyPersonaMarker(personaSource);

                personalityBlock = "你的人格设定：「" + personaSource + "」\n"
                    + "这是你的核心性格。你的每一句话都必须体现这个性格——"
                    + "语气、用词、看待事情的角度都要透出它，鲜明、有个人味道，"
                    + "不要说千人一面的官腔套话。\n";
            }

            // 角色扮演强化（解决「入戏不深」）：不是中立的旁观播报员，而是「以角色身份开口说话」
            string roleplayRule = "\n\n你不是一个中立的播报员。你要真正以「自己」的身份开口说话："
                + "带着你的人格设定里的口吻、用词和态度去看待殖民地发生的事，"
                + "像「你这个人」在说话，而不是在转述数据。"
                + "评论要有你的性格味道，像活人在说话。\n"
                + TtsStyleRule();

            // v0.6.6：长度规则语言感知；回复语言指令（ReplyRule）不在本函数追加——
            // 因为 WorldComp 各调用点会在返回值后继续追加中文场景段（meta/battle/ambient/reweave），
            // 在这里追加会被顶到非末位。统一由调用点在最终 prompt 末尾追加
            // （dialogue 路径由 BuildDialogueSystem 末尾追加）。
            switch (mode)
            {
                case 0:
                    // 不拼 narratorIntro：personaSource（GetNarratorPersona）已含「我是游戏叙事者 X」的自我介绍
                    return personalityBlock + roleplayRule
                        + "你正在旁观一个 RimWorld 殖民地。用一到两句话评论发生的的事。保持简洁，"
                        + OutputLanguage.LengthRule(60, 40)
                        + attentionRule;
                case 1:
                    return "你的名字是 " + customName + "。\n" + personalityBlock + roleplayRule
                        + "你是这个角色——你和屏幕前的玩家一样，是隔着屏幕观察这个殖民地的人，"
                        + "不是殖民地里的角色，不参与、不干预，只评论。\n"
                        + "用一到两句话评论发生的的事。保持简洁，" + OutputLanguage.LengthRule(60, 40)
                        + attentionRule;
                case 2:
                case 3:
                    // mode 3 = 默认大肥鱼·全自动·无游戏内叙事者：与完全自定义同构
                    // （名字 + 人格块 + 角色扮演），人格源走默认大肥鱼/玩家改写，不碰游戏叙事者。
                    // 此前 default 分支会让 mode≥3 退化成无人格的「RimWorld 观察者」——逻辑 BUG，已修。
                    return "你的名字是 " + customName + "。\n" + personalityBlock + roleplayRule
                        + "你是这个角色——你和屏幕前的玩家一样，是隔着屏幕观察这个殖民地的人，"
                        + "不是殖民地里的角色，不参与、不干预，只评论。\n"
                        + "用一到两句话评论发生的的事。保持简洁，" + OutputLanguage.LengthRule(60, 40)
                        + attentionRule;
                default:
                    // 兜底（理论上不可达：mode 已被 0-3 夹紧）——仍带人格块，不再裸退化成播报员
                    return "你的名字是 " + customName + "。\n" + personalityBlock + roleplayRule
                        + "你正在旁观一个 RimWorld 殖民地。用一句话评论当前事件。保持简洁，"
                        + OutputLanguage.LengthRule(60, 40)
                        + attentionRule;
            }
        }

        /// <summary>
        /// 朗读纪律（仅在 TTS 开启时注入）：情绪交给语气词和标点（朗读器能自然演出），
        /// 禁止念不出来的内容（*动作*、emoji、颜文字、括号动作）。
        /// </summary>
        static string TtsStyleRule()
        {
            try
            {
                if (RimTalkWatcherMod.Instance == null || RimTalkWatcherMod.Instance.Settings == null
                    || !RimTalkWatcherMod.Instance.Settings.enableTts)
                    return "";
            }
            catch { return ""; }

            // v0.6.6：语言感知——英文玩家用英文变体（含英文特有的断句/标点示例）
            if (!OutputLanguage.IsChinese())
                return TtsStyleRuleEnglish();

            return "\n\n你的评论会被语音朗读出来。写作纪律：\n"
                + "1. 像发微信语音那样说话：短句、碎句，可以省略主语，一句话别超过 15 个字。\n"
                + "2. 节奏要有快有慢：用破折号「——」表示接话，用省略号「……」表示迟疑，"
                + "偶尔自问自答（「完了吧？还没完。」）。均匀的长句读出来会像机器人念稿。\n"
                + "3. 情绪用标点密度表达：惊讶「？！？」，无语「……行吧」，开心「太好了！」。\n"
                + "4. 严禁输出 *星号动作*、括号动作描写、emoji、颜文字、英文缩写梗——这些念不出来。";
        }

        /// <summary>朗读纪律（英文玩家变体）：同样的纪律，英文表达。</summary>
        static string TtsStyleRuleEnglish()
        {
            return "\n\nYour comments will be read aloud by text-to-speech. Writing rules:\n"
                + "1. Speak like a voice message: short fragments, drop the subject, no sentence over ~12 words.\n"
                + "2. Vary the rhythm: use dashes (--) for pick-ups and ellipses (...) for hesitation; "
                + "occasional self-Q&A (\"Right? Not done yet.\"). Long uniform sentences sound like a robot.\n"
                + "3. Show emotion through punctuation density: surprise \"?!?\", deadpan \"...okay\", happy \"Great!\".\n"
                + "4. NEVER output *asterisk actions*, parenthetical action descriptions, emojis, kaomoji, "
                + "or unpronounceable internet slang — the voice can't read them.";
        }

        /// <summary>对话（方案 B）：频道人格 + 玩家身份引导。不硬编码叙事者名。</summary>
        public static string BuildDialogueSystem(string channelName, string channelPersonality, string playerName, string playerIdentityDesc)
        {
            string identity = string.IsNullOrEmpty(playerIdentityDesc) ? "殖民地管理者" : playerIdentityDesc;
            string basePersonality = string.IsNullOrEmpty(channelPersonality) ? "你是一个 RimWorld 观察者。" : channelPersonality;
            basePersonality = OutputLanguage.ApplyPersonaMarker(basePersonality); // 语言诱导=改人格里的语言标记
            return basePersonality
                + "\n\n现在你正在与玩家（" + playerName + "）对话。你不是中立的播报员——"
                + "以你自己的人格口吻直接回答对方，像活人在聊天，不要转述数据。"
                + "玩家身份：" + identity + "。\n" + OutputLanguage.LengthRule(80, 60) + "\n"
                + "数据纪律：不要复述附带数据里的精确数字（银币数/天数/百分比），"
                + "用程度说法（拮据/温饱/小康/富庶、紧张/充足、小股/大举）。"
                + TtsStyleRule()
                + OutputLanguage.ReplyRule();  // v0.6.6：对话同样锁回复语言
        }
    }
}