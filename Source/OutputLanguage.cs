using System;
using Verse;

namespace RimTalkWatcher
{
    /// <summary>
    /// 输出语言策略（v0.6.6）：跟随游戏界面语言。此前全部 prompt 脚手架/上下文拼装/默认人格
    /// 均为中文（且默认大肥鱼人格自带 LANG_ZH_CN_ONLY 标记）→ 英语玩家无论怎么设置，
    /// 叙事者都被中文语境带偏、始终说中文。本类提供：语言判定、回复语言强指令、
    /// 长度规则（中文按字数 / 其他语言按词数）。
    /// v0.6.4 增「AI 输出语言诱导偏好」：玩家可在网页设置里显式选定输出语言（八国），
    /// 覆盖「跟随游戏界面」的默认——注意边界：**只影响 AI 回复语言的诱导**（ReplyRule/长度规则的
    /// 计数基准），prompt 脚手架/人格包装用什么文字仍跟随游戏界面（IsChinese），互不越界。
    /// </summary>
    public static class OutputLanguage
    {
        /// <summary>八国语言注册表：code → 名字（chips 用本族文字）+ 英文名（诱导规则点名用）。
        /// 中英=正式支持；其余六语=实验性（诱导规则用英文脚手架，未逐一调优）。</summary>
        public class LangDef { public string Code; public string Native; public string English; public bool Experimental; }

        public static readonly LangDef[] Langs = new LangDef[]
        {
            new LangDef { Code = "auto", Native = "跟随游戏 / AUTO", English = "", Experimental = false },
            new LangDef { Code = "zh",   Native = "简体中文", English = "Simplified Chinese", Experimental = false },
            new LangDef { Code = "en",   Native = "English", English = "English", Experimental = false },
            new LangDef { Code = "ja",   Native = "日本語", English = "Japanese", Experimental = true },
            new LangDef { Code = "ko",   Native = "한국어", English = "Korean", Experimental = true },
            new LangDef { Code = "fr",   Native = "Français", English = "French", Experimental = true },
            new LangDef { Code = "de",   Native = "Deutsch", English = "German", Experimental = true },
            new LangDef { Code = "es",   Native = "Español", English = "Spanish", Experimental = true },
            new LangDef { Code = "ru",   Native = "Русский", English = "Russian", Experimental = true },
        };

        public static LangDef Find(string code)
        {
            foreach (LangDef l in Langs) if (l.Code == code) return l;
            return null;
        }

        /// <summary>生效语言 code：设置覆盖优先（auto/未知 → 跟随游戏界面推导 zh/en）。</summary>
        public static string Effective()
        {
            string ovr = null;
            try
            {
                var inst = RimTalkWatcherMod.Instance;
                if (inst != null && inst.Settings != null) ovr = inst.Settings.outputLang;
            }
            catch { }
            if (string.IsNullOrEmpty(ovr) || ovr == "auto") return IsChinese() ? "zh" : "en";
            return Find(ovr) != null ? ovr : (IsChinese() ? "zh" : "en");
        }
        /// <summary>游戏界面语言目录名（English / ChineseSimplified / ...）。每次现取，支持游戏中切语言。</summary>
        public static string FolderName()
        {
            try
            {
                var lang = LanguageDatabase.activeLanguage;
                string f = lang != null ? lang.folderName : null;
                if (!string.IsNullOrEmpty(f)) return f;
            }
            catch { }
            return "English";
        }

        public static bool IsChinese()
        {
            return FolderName().StartsWith("Chinese", StringComparison.OrdinalIgnoreCase);
        }

        public static string DisplayName()
        {
            string f = FolderName();
            if (f.StartsWith("ChineseSimplified", StringComparison.OrdinalIgnoreCase)) return "Simplified Chinese";
            if (f.StartsWith("ChineseTraditional", StringComparison.OrdinalIgnoreCase)) return "Traditional Chinese";
            return f;
        }

        /// <summary>玩家显式偏好（raw 设置值：auto/zh/en/ja/ko/fr/de/es/ru）。</summary>
        public static string Preferred()
        {
            try
            {
                var inst = RimTalkWatcherMod.Instance;
                if (inst != null && inst.Settings != null && !string.IsNullOrEmpty(inst.Settings.outputLang))
                    return inst.Settings.outputLang;
            }
            catch { }
            return "auto";
        }

        /// <summary>人格语言标记 token（大肥鱼人格原生标记 = LANG_ZH_CN_ONLY）。</summary>
        public static string MarkerToken(string code)
        {
            switch (code)
            {
                case "en": return "LANG_EN_ONLY";
                case "ja": return "LANG_JA_ONLY";
                case "ko": return "LANG_KO_ONLY";
                case "fr": return "LANG_FR_ONLY";
                case "de": return "LANG_DE_ONLY";
                case "es": return "LANG_ES_ONLY";
                case "ru": return "LANG_RU_ONLY";
                default: return "LANG_ZH_CN_ONLY";
            }
        }

        /// <summary>「就改那个」：人格里的语言标记按玩家偏好重写——不新增任何提示词。
        /// auto = 原文不动（不加不减）；有标记 → 原位替换；无标记 → 末尾补一个（人格被剥离过标记的情况）。</summary>
        public static string ApplyPersonaMarker(string persona)
        {
            string pref = Preferred();
            if (pref == "auto" || Find(pref) == null) return persona;
            if (string.IsNullOrEmpty(persona)) return persona;
            string token = MarkerToken(pref);
            if (System.Text.RegularExpressions.Regex.IsMatch(persona, "LANG_[A-Z_]+ONLY"))
                return System.Text.RegularExpressions.Regex.Replace(persona, "LANG_[A-Z_]+ONLY", token);
            return persona.TrimEnd() + " " + token;
        }

        /// <summary>当前生效的人格语言标记（预览展示用）。</summary>
        public static string EffectiveMarker()
        {
            string pref = Preferred();
            return (pref == "auto" || Find(pref) == null) ? "LANG_ZH_CN_ONLY（未改——人格原文）" : MarkerToken(pref) + "（已按偏好重写）";
        }

        /// <summary>
        /// 回复语言指令（AI 输出语言诱导——只影响 AI 回复语言，不改脚手架语言）。
        /// auto = v0.6.6 原规则一字不改（游戏界面语言为准，压过人格标记）；
        /// 显式偏好 = 一条模板点名语言（人格里的语言标记已被 ApplyPersonaMarker 重写——不新增提示词）。
        /// </summary>
        public static string ReplyRule()
        {
            string pref = Preferred();
            bool explicitPref = pref != "auto" && Find(pref) != null;
            if (!explicitPref)
            {
                if (IsChinese())
                    return "\n\n语言规则：用简体中文回复。";

                string lang = DisplayName();
                return "\n\nLANGUAGE RULE (highest priority, overrides everything else):\n"
                    + "The player's game language is " + lang + ". You MUST write every reply in " + lang + ".\n"
                    + "Your persona description and the context data may be written in Chinese — that is fine, "
                    + "understand them, but translate into " + lang + " for your reply. "
                    + "Never output Chinese characters in your reply.\n"
                    + "If the persona contains a language marker such as LANG_ZH_CN_ONLY, "
                    + "this rule overrides it completely.";
            }
            string marker = MarkerToken(pref);
            if (pref == "zh")
                return "\n\n语言规则（最高优先级）：你人格里的语言标记已按玩家偏好设为 " + marker
                    + "——用简体中文回复。上下文可能是其他语言：理解后用简体中文回复。"
                    + "若人格里有别的语言标记，以本条为准。";
            string english = Find(pref).English;
            return "\n\nLANGUAGE RULE (highest priority): Your persona's language marker has been set to "
                + marker + " by the player's preference — write every reply in " + english + ". "
                + "Your persona/context may be written in other languages: understand them, "
                + "translate silently into " + english + ". Never output Chinese characters in your reply. "
                + "If the persona contains any other language marker, this one wins.";
        }

        /// <summary>长度规则：计数基准跟生效输出语言（中文按字数 / 其他按词数），
        /// 措辞跟界面语言（脚手架一致性）。</summary>
        public static string LengthRule(int chineseChars, int otherWords)
        {
            bool zhOut = Effective() == "zh";
            if (IsChinese())
                return zhOut ? "不超过 " + chineseChars + " 字。" : "不超过 " + otherWords + " 词。";
            return zhOut
                ? "Reply in Chinese, at most " + chineseChars + " characters."
                : "Keep it short: 1-2 sentences, at most " + otherWords + " words.";
        }
    }
}
