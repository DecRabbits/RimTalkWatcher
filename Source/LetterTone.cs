using System;

namespace RimTalkWatcher
{
    /// <summary>
    /// 信件色调识别（v0.6.33）：把引擎 LetterDef 的颜色档（玩家看到的红/黄/蓝/灰）
    /// 翻成给 AI 的**语气提示**，不是威胁判据。
    ///
    /// 纪律：
    ///   ① 威胁权重唯一口径仍是 LetterDef.pauseMode（ChoiceLetterGuard.IsThreatPause），
    ///      颜色档只作语气/类别提示，绝不参与插队判定——避免「黄信=红信」式误判；
    ///   ② defName 精确匹配优先（Core 与常见 mod 选择信件），RGB 兜底只认引擎核心色阶，
    ///      拿不到就返回 null 保持沉默（纯白嫖：不猜、不编）；
    ///   ③ 纯静态、无 Verse/UnityEngine 依赖 → 可脱离引擎离线断言。
    /// </summary>
    public static class LetterTone
    {
        // Core LetterDefs 色值（0-255，见 StandardLetters.xml / CustomChoiceLetters.xml）
        private const int ThreatBigR = 204, ThreatBigG = 115, ThreatBigB = 115;
        private const int ThreatSmallR = 204, ThreatSmallG = 155, ThreatSmallB = 125;
        private const int NegativeR = 204, NegativeG = 196, NegativeB = 135;
        private const int NeutralR = 175, NeutralG = 176, NeutralB = 185;
        private const int PositiveR = 120, PositiveG = 176, PositiveB = 216;
        private const int ChoiceR = 95, ChoiceG = 151, ChoiceB = 191;

        public const string Red = "红色·重大威胁";
        public const string Orange = "橙色·威胁";
        public const string Yellow = "黄色·不利";
        public const string Gray = "灰色·中性";
        public const string Blue = "蓝色·正面";
        public const string Choice = "蓝色·选择信";

        /// <summary>引擎 Color 分量是 0-1 浮点；判定容差 12/255 防 mod 微调色值漏匹配。</summary>
        private const int Tol = 12;

        /// <summary>先按 defName 精确匹配，再按 RGB 近似匹配核心色阶；都不认返回 null。</summary>
        public static string Of(string defName, float r, float g, float b)
        {
            if (!string.IsNullOrEmpty(defName))
            {
                switch (defName)
                {
                    case "ThreatBig": return Red;
                    case "ThreatSmall": return Orange;
                    case "NegativeEvent": return Yellow;
                    case "NeutralEvent": return Gray;
                    case "PositiveEvent": return Blue;
                    // CustomChoiceLetterBase 的六个子 def（RansomDemand/ChoosePawn/AcceptVisitors/
                    // AcceptJoiner/BetrayVisitors/GameEnded）——全是蓝色选择信 = 机遇/待决。
                    case "RansomDemand":
                    case "ChoosePawn":
                    case "AcceptVisitors":
                    case "AcceptJoiner":
                    case "BetrayVisitors":
                    case "GameEnded": return Choice;
                }
            }

            int ri = (int)Math.Round(r * 255f);
            int gi = (int)Math.Round(g * 255f);
            int bi = (int)Math.Round(b * 255f);
            if (Near(ri, gi, bi, ChoiceR, ChoiceG, ChoiceB)) return Choice;
            if (Near(ri, gi, bi, PositiveR, PositiveG, PositiveB)) return Blue;
            if (Near(ri, gi, bi, ThreatBigR, ThreatBigG, ThreatBigB)) return Red;
            if (Near(ri, gi, bi, ThreatSmallR, ThreatSmallG, ThreatSmallB)) return Orange;
            if (Near(ri, gi, bi, NegativeR, NegativeG, NegativeB)) return Yellow;
            if (Near(ri, gi, bi, NeutralR, NeutralG, NeutralB)) return Gray;
            return null;
        }

        /// <summary>注入 context 的短句；tone 为空时不注入（沉默）。</summary>
        public static string AsContext(string tone)
        {
            if (tone == null) return null;
            return "信件色调：" + tone + "（引擎分类，仅表语气；是否紧急以引擎暂停档为准）";
        }

        private static bool Near(int r, int g, int b, int tr, int tg, int tb)
        {
            return Math.Abs(r - tr) <= Tol && Math.Abs(g - tg) <= Tol && Math.Abs(b - tb) <= Tol;
        }
    }
}
