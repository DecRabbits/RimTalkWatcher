using System;

namespace RimTalkWatcher
{
    /// <summary>作物死亡消息的处理决定。</summary>
    public enum PlantDeathAction
    {
        /// <summary>窗口内首条：正常走完整管线（时间线 + 知会）。</summary>
        Pass = 0,
        /// <summary>窗口内重复：整条管线静默跳过（不进时间线、不记热度、不通知）。</summary>
        Suppress = 1,
        /// <summary>窗口刚翻篇且上批有静默条目：本条放行，并把累计数补进正文。</summary>
        Aggregate = 2
    }

    /// <summary>
    /// 作物死亡刷屏闸（v0.6.35，纯静态可离线断言）。
    ///
    /// 问题：寒流/毒雾/污染期间，引擎对每批冻死作物发底部消息（引擎自身 MessagesRepeatAvoider
    /// 每 240 秒放一条，一批几十株就是每小时十几条）。旧管线每条都走 Register→Memorize→
    /// EnqueueMerged → 时间线刷屏 + 叙事者一条接一条唠叨。
    ///
    /// 规则：同一死亡原因的消息 1 游戏日为一窗——窗内首条放行，后续静默吞掉只计数；
    /// 窗口翻篇后遇到下一条时放行，并把「本批已累计 N 株」补进正文（聚合播报，不丢信息）。
    /// 只匹配「植物死亡」文案（中英双语），普通小人死亡/物品变质不碰。
    /// </summary>
    public static class PlantDeathGate
    {
        /// <summary>一个窗口 = 1 游戏日（60000 tick）。</summary>
        public const int WindowTicks = 60000;

        internal static int _windowEndTick = -1;
        internal static int _suppressed;
        internal static int _lastBatchCount;

        public static int SuppressedInLastBatch { get { return _lastBatchCount; } }

        public static void HardReset()
        {
            _windowEndTick = -1;
            _suppressed = 0;
            _lastBatchCount = 0;
        }

        /// <summary>
        /// 纯文本判定是否「植物死亡」消息。只认引擎植物死亡文案的固定短语（双语）：
        /// 冻死 / 枯萎病 / 中毒而死亡 / 污染而死亡 / 腐烂死亡 / 光照暴露死亡。
        /// </summary>
        public static bool IsPlantDeath(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;

            // 中文（官翻与常见翻译包措辞）
            if (Has(text, "冻死")) return true;                  // 「{0}冻死了」/「冻死」
            if (Has(text, "枯萎病")) return true;                // 「{0}因枯萎病而死亡」
            if (Has(text, "因中毒而死亡")) return true;           // 「{0}因中毒而死亡」
            if (Has(text, "污染而死亡")) return true;             // 「{0}因为污染而死亡」「缺乏污染而死亡」
            if (Has(text, "腐烂死亡")) return true;               // 「{0}已腐烂死亡」（未收获/光照）
            if (Has(text, "枯萎腐烂")) return true;               // 「{0}因受污染的地形而枯萎腐烂了」
            if (Has(text, "温度过低") && Has(text, "死亡")) return true; // 「由于温度过低，{0}已死亡」

            // 英文原版
            if (Has(text, "died because of cold")) return true;
            if (Has(text, "died because of blight")) return true;
            if (Has(text, "died because of poison")) return true;
            if (Has(text, "died from rotting")) return true;
            if (Has(text, "died due to being exposed to light")) return true;
            return false;
        }

        /// <summary>给一条消息过闸，返回该走哪条路。非植物死亡消息恒 Pass。</summary>
        public static PlantDeathAction Decide(string text, int nowTick)
        {
            if (!IsPlantDeath(text)) return PlantDeathAction.Pass;
            if (_windowEndTick < 0 || nowTick >= _windowEndTick)
            {
                _lastBatchCount = _suppressed;   // 上批被吞的条数（Aggregate 时补进正文）
                _suppressed = 0;
                _windowEndTick = nowTick + WindowTicks;
                return _lastBatchCount > 0 ? PlantDeathAction.Aggregate : PlantDeathAction.Pass;
            }
            _suppressed++;
            return PlantDeathAction.Suppress;
        }

        private static bool Has(string text, string token)
        {
            return !string.IsNullOrEmpty(token) && text.IndexOf(token, StringComparison.Ordinal) >= 0;
        }
    }
}
