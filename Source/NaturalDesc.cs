using System;
using RimWorld;
using Verse;

namespace RimTalkWatcher
{
    /// <summary>
    /// 「数值 → 自然语言」描述器（学 RimTalk Describer：演出不给精确量化，给语义感知）。
    /// 原则：计数（人数/开火数）= 观察可精确；量级（财富/食物/温度）= 语义档位。
    /// 财富/食物档位已由 ColonySnapshot（wealthTier/foodTier）提供；这里补温度与作战局面。
    /// </summary>
    public static class NaturalDesc
    {
        /// <summary>温度自然语言（代替精确 °C 数字——「冻得手抖」而不是「-6.4°C」）。</summary>
        public static string Temperature(float celsius)
        {
            if (celsius <= -15f) return "严寒刺骨";
            if (celsius <= -5f) return "冷得发抖";
            if (celsius <= 5f) return "冷飕飕";
            if (celsius <= 18f) return "凉爽";
            if (celsius <= 28f) return "舒适宜人";
            if (celsius <= 36f) return "闷热";
            return "酷热难耐";
        }

        /// <summary>
        /// 作战局面判断（自然语言，不用「火力值 N」）：
        /// 输入双方「正在开火」人数 + 我方倒地/濒危——输出一句话局面。
        /// </summary>
        public static string Situation(int ourFiring, int enemyFiring, int ourDowned, int ourCritical)
        {
            if (ourFiring <= 0 && enemyFiring <= 0)
                return "双方还在拉扯站位，没打成火力对射";

            if (ourFiring <= 0 && enemyFiring > 0)
            {
                if (ourDowned > 0) return "我方被火力压着打，还有人倒下了";
                return "我方被敌方火力压着打";
            }

            if (enemyFiring <= 0 && ourFiring > 0)
                return "敌方的枪声稀疏了，我方在追着打";

            if (ourFiring >= enemyFiring + 2)
                return "我方火力明显占优";
            if (ourFiring > enemyFiring)
                return "我方火力略占上风";
            if (ourFiring == enemyFiring)
                return "双方火力相当，在对射僵持";
            return "我方火力吃紧，被敌人压制得凶";
        }

        /// <summary>被多人瞄准的集火提示（仅当 ≥2 人瞄准同一个我方小人时输出，否则 null——防无意义刷数据）。</summary>
        public static string FocusedOn(int aimedByCount, string colonistName)
        {
            if (aimedByCount < 2) return null;
            return colonistName + " 被 " + aimedByCount + " 名敌人瞄准（火力集火！）";
        }
    }
}