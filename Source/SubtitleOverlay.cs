using System.Collections.Generic;
using UnityEngine;
using Verse;

namespace RimTalkWatcher
{
    /// <summary>
    /// 使命召唤式字幕（displayMode = 4）：
    /// 屏幕底部居中的深色半透明字幕条，叙事者名青色 / 玩家「你」橙色 + 正文白色，
    /// 按内容自动定宽，停留若干秒后淡出，同屏最多 3 条（新在下、旧往上堆）。
    /// 本体纯显示零交互；v0.6.25 起配套 SubtitleChat（对话输入条）与字幕寿命钟
    /// （输入框聚焦期间冻结，「被输入框硬控的句子坚持到退出输入框」）。
    /// 性能开销：每帧最多 3 条的文本测量 + 纯色填充（测量结果已惰性缓存）。
    ///
    /// 多地图安全：条目存静态共享队列（不挂在组件实例上）。
    /// 投递方只进队列；实际绘制由「当前地图」的组件实例执行（1.7 引擎只对
    /// Find.CurrentMap 的组件调 MapComponentOnGUI）。旧版用静态 Current 指向
    /// 最后创建的地图，存档含多张地图（引力船/撤离造新图）时投递与绘制
    /// 实例错位 → 字幕永远画不出来（v0.4.2 修复）。
    ///
    /// 时间基准：realtimeSinceStartup（现实时间）。寿命/淡出不依赖游戏 tick——
    /// 暂停或 RimTalk 主线程阻塞导致 tick 停滞时字幕依然按墙钟正常显示消失。
    /// </summary>
    public class SubtitleOverlay : MapComponent
    {
        // ── 静态共享队列（所有地图组件实例共用） ──
        private class SubtitleEntry
        {
            public string speaker;
            public string text;
            public bool isPlayer;        // 玩家自己发的（「你」）——名字用橙色，与叙事者青色区分
            public float bornRealTime;   // 出生时刻（Time.realtimeSinceStartup）
            public float lifeSeconds;    // 总寿命（按文本长度伸缩）

            // 性能专项：布局惰性缓存。文本出生后不变，但字号可能被设置改（字幕寿命 ≤10 秒，
            // 改字号后存量条目布局过 10 秒自然刷新，可接受）——缓存后每帧零文本测量（原每帧
            // 最多 3 条 × CalcSize×2 + CalcHeight×1，Unity 文本测量内部走 GUIContent 分配）。
            public bool measured;
            public float prefixW, textW, barW, barH;
        }

        private static readonly List<SubtitleEntry> _queue = new List<SubtitleEntry>();

        // ── v0.6.25 字幕模式对话（SubtitleChat）配套状态 ──
        // 字幕寿命钟：默认跟墙钟走；对话输入框持有 GUI 焦点期间冻结不前进
        // ——「被输入框硬控的句子坚持到退出输入框」。
        private static float _clockNow = 0f;
        // 显式冻结标志：不能用「钟落后墙钟 >0.25s」反推——帧卡顿/测试跳帧时会把
        // 已经恢复的钟再次当成刚解焦，重复后移出生时间（字幕变成永生）。
        private static bool _clockFrozen = false;
        // 本帧字幕条屏幕矩形（悬停唤出检测用；每帧重填，零持久分配）
        private static readonly List<Rect> _barRects = new List<Rect>();

        /// <summary>当前有效时钟（冻结时=冻结点，否则=墙钟）。字幕老化/淡出统一取这里。</summary>
        internal static float EffectiveNow
        {
            get { return _clockNow > 0f ? _clockNow : Time.realtimeSinceStartup; }
        }

        /// <summary>本帧字幕条屏幕矩形列表（SubtitleChat 悬停检测只读）。</summary>
        internal static List<Rect> BarRects
        {
            get { return _barRects; }
        }

        /// <summary>当前未淡出完毕的字幕条数（SubtitleChat「无字幕时长时间无操作自动退出」用）。</summary>
        internal static int SubtitleCount
        {
            get { return _queue.Count; }
        }

        // ── 外观常量（对照 CoD MW 字幕截图取色） ──
        private const int MaxShown = 3;                  // 同屏最多 3 条
        private const int MaxQueued = 8;                 // 队列硬上限（防无图时无限堆积）
        private const float BaseLifeSec = 4f;            // 基础停留 4 秒
        private const float PerCharSec = 0.1f;           // 每字符 +0.1 秒
        private const float MaxLifeSec = 10f;            // 上限 10 秒
        private const float FadeInSec = 0.2f;            // 淡入 0.2 秒
        private const float FadeOutSec = 0.5f;           // 淡出 0.5 秒
        private const float BarPadX = 14f;               // 字幕条左右内边距
        private const float BarPadY = 8f;                // 字幕条上下内边距
        private const float DefaultBottomMargin = 96f;   // 设置缺失时的兜底距底边（实际值来自设置 subtitleBottomMargin）
        private const float SelectedPawnExtraMargin = 100f; // 选中小人时左下角角色卡占据底部，字幕自动再抬高的量
        internal const float EntryGap = 8f;              // 多条之间的间隙（SubtitleChat 输入条贴字幕堆栈下方也用它）

        private static readonly Color SpeakerColor = new Color(0.36f, 0.83f, 1f);  // 叙事者：青色
        private static readonly Color PlayerSpeakerColor = new Color(1f, 0.65f, 0.22f); // 玩家「你」：橙色
        private static readonly Color TextColor = new Color(1f, 1f, 1f, 0.92f);    // 白色
        private static readonly Color BarColor = new Color(0.05f, 0.05f, 0.07f);   // 近黑

        public SubtitleOverlay(Map map) : base(map)
        {
        }

        /// <summary>
        /// 投递一条字幕（NarratorDisplay → ShowAsSubtitle 调用）。
        /// 静态方法，与地图组件实例无关；由当前地图实例负责绘制。
        /// </summary>
        public static void AddSubtitle(string speaker, string text, bool isPlayer = false)
        {
            if (string.IsNullOrEmpty(text)) return;
            float realNow = Time.realtimeSinceStartup;
            // 冻结期（输入框聚焦）投递的新字幕：出生点挂在冻结钟上并跳过淡入——
            // 玩家打字时她在说话也要立刻看得见，且这条同样被「硬控」不老化。
            // 判定用显式冻结标志（不靠时间差猜，防帧卡顿误判）。
            float born = realNow;
            if (_clockFrozen)
                born = _clockNow - (FadeInSec + 0.02f);
            _queue.Add(new SubtitleEntry
            {
                speaker = speaker ?? "",
                text = text,
                isPlayer = isPlayer,
                bornRealTime = born,
                lifeSeconds = Mathf.Clamp(BaseLifeSec + text.Length * PerCharSec,
                    BaseLifeSec, MaxLifeSec)
            });
            PruneExpired();
            while (_queue.Count > MaxQueued)
                _queue.RemoveAt(0);
        }

        private static void PruneExpired()
        {
            float now = EffectiveNow;
            _queue.RemoveAll(e => now - e.bornRealTime > e.lifeSeconds + FadeOutSec);
        }

        public override void MapComponentOnGUI()
        {
            RimTalkWatcherSettings settings = RimTalkWatcherMod.Instance != null
                ? RimTalkWatcherMod.Instance.Settings : null;
            if (settings == null || settings.displayMode != 4) return;
            if (Find.CurrentMap == null) return;
            if (Verse.Current.ProgramState != ProgramState.Playing) return;

            // ── 字幕寿命钟更新（v0.6.25 / v0.6.27 修正）：输入框聚焦期间冻结 ──
            // 常规帧钟随墙钟走；聚焦帧不推进 → age 停住 → 字幕「硬控」不淡出。
            bool inputFocused = GUI.GetNameOfFocusedControl() == SubtitleChat.InputControlName;
            if (!inputFocused)
            {
                float realNow = Time.realtimeSinceStartup;
                // 刚解焦：冻结钟与墙钟之间的一整段打字时间，队列里的字幕一条都没老过——
                // 直接把钟跳回墙钟会让它们的 age 瞬间加上这段时长（尤其玩家刚发的「你」，
                // 出生点挂在冻结点），表现就是「发出去的字幕秒没」。整队出生时间只后移一次，
                // 从冻结时的年龄接着走；冻结期新投递的字幕因此保持刚出生的新鲜度。
                if (_clockFrozen)
                {
                    float shift = realNow - _clockNow;
                    if (shift > 0f)
                        for (int i = 0; i < _queue.Count; i++)
                            _queue[i].bornRealTime += shift;
                    _clockFrozen = false;
                }
                _clockNow = realNow;
            }
            else
            {
                // 首帧就持有输入框焦点：从这一刻起开始冻结（否则钟恒为 0，冻结根本不生效）
                if (_clockNow <= 0f) _clockNow = Time.realtimeSinceStartup;
                _clockFrozen = true;
            }

            PruneExpired();

            float fontScale = (settings.overlayFontSize > 0) ? settings.overlayFontSize / 15f : 1f;

            Text.Anchor = TextAnchor.UpperLeft;
            GameFont gameFont = GameFont.Small;
            int originalFontSize = Text.fontStyles[(int)gameFont].fontSize;
            try
            {
                Text.Font = gameFont;
                Text.fontStyles[(int)gameFont].fontSize =
                    Mathf.RoundToInt(15f * fontScale);

                // 字幕堆栈底线（SubtitleChat 输入条贴着它下方摆放；队列空也要算，供常开挡用）
                float maxBarW = Verse.UI.screenWidth * 0.6f;
                // 距底边距：设置值 + 选中小人自动抬高（左下角色卡高度随技能排数变化，
                // 精确取卡高需反射私有布局，性价比低；固定 +100px 配合设置滑条即可覆盖一/两排技能）。
                // 选中小人检测（版本分支）：1.7 Selector.AnyPawnSelected；1.6 Selector.FirstSelectedPawn
#if GAME_17
                bool pawnSelected = Find.Selector != null && Find.Selector.AnyPawnSelected;
#else
                bool pawnSelected = Find.Selector != null && Find.Selector.FirstSelectedPawn != null;
#endif
                float bottomMargin = (settings.subtitleBottomMargin > 0f)
                    ? settings.subtitleBottomMargin : DefaultBottomMargin;
                if (pawnSelected)
                    bottomMargin += SelectedPawnExtraMargin;
                float subtitleBaseY = Verse.UI.screenHeight - bottomMargin;
                float now = EffectiveNow;

                _barRects.Clear();
                if (_queue.Count > 0)
                {
                    // 只画最后 MaxShown 条，新在下、旧往上堆
                    int start = Mathf.Max(0, _queue.Count - MaxShown);
                    float baseY = subtitleBaseY;
                    for (int i = _queue.Count - 1; i >= start; i--)
                    {
                        SubtitleEntry e = _queue[i];
                        float age = now - e.bornRealTime;

                        // 淡入/淡出系数（age 钳 ≥0，防任何时间回跳导致 fade 为负）
                        float fade = 1f;
                        if (age < 0f) age = 0f;
                        if (age < FadeInSec)
                            fade = age / FadeInSec;
                        else if (age > e.lifeSeconds)
                            fade = Mathf.Clamp01(1f - (age - e.lifeSeconds) / FadeOutSec);
                        if (fade <= 0.01f) continue;

                        // ── 布局：名称左列 + 正文右列（同 WatcherOverlay 的防裁行策略）──
                        // 测量结果惰性缓存（文本不变 → 只测一次，其余帧直接用）
                        string prefix = string.IsNullOrEmpty(e.speaker) ? "" : e.speaker + ": ";
                        float contentW = maxBarW - BarPadX * 2f;
                        float prefixW, textW, barW, barH;
                        if (!e.measured)
                        {
                            float pw = 0f;
                            if (prefix.Length > 0)
                            {
                                pw = Text.CalcSize(prefix).x;
                                if (pw > contentW * 0.4f) pw = contentW * 0.4f;
                            }
                            prefixW = pw;
                            textW = contentW - prefixW;
                            float lh = Text.CalcHeight(e.text, textW);
                            if (lh < 20f) lh = 20f;

                            barW = prefixW + textW + BarPadX * 2f;
                            // 宽度按实际内容收缩：单行时贴合文本，避免短句撑满大条
                            Vector2 textSize = Text.CalcSize(e.text);
                            float naturalW = prefixW + textSize.x + BarPadX * 2f;
                            if (naturalW < barW && textSize.y <= lh + 1f)
                                barW = naturalW;
                            barH = lh + BarPadY * 2f;

                            e.prefixW = prefixW; e.textW = textW; e.barW = barW; e.barH = barH;
                            e.measured = true;
                        }
                        else
                        {
                            prefixW = e.prefixW; textW = e.textW; barW = e.barW; barH = e.barH;
                        }

                        float barX = (Verse.UI.screenWidth - barW) * 0.5f;
                        float barY = baseY - barH;
                        baseY = barY - EntryGap;

                        // 记录屏幕矩形（SubtitleChat mode 2 悬停唤出检测用）
                        _barRects.Add(new Rect(barX, barY, barW, barH));

                        // ── 绘制：底条 + 名称（叙事者青 / 玩家橙）+ 正文（白） ──
                        Color bar = BarColor; bar.a = 0.62f * fade;
                        Widgets.DrawBoxSolid(new Rect(barX, barY, barW, barH), bar);

                        Rect nameRect = new Rect(barX + BarPadX, barY + BarPadY,
                            prefixW, barH - BarPadY * 2f);
                        if (prefixW > 0f)
                        {
                            Color sc = e.isPlayer ? PlayerSpeakerColor : SpeakerColor; sc.a = fade;
                            GUI.color = sc;
                            Widgets.Label(nameRect, prefix);
                        }

                        Rect textRect = new Rect(barX + BarPadX + prefixW, barY + BarPadY,
                            textW, barH - BarPadY * 2f);
                        Color tc = TextColor; tc.a = fade;
                        GUI.color = tc;
                        Widgets.Label(textRect, e.text);
                    }
                }

            // ── 字幕模式对话输入条（0 关 / 1 常开 / 2 悬停字幕唤出）──
            SubtitleChat.DrawChatBar(settings, subtitleBaseY);
        }
        finally
        {
            Text.fontStyles[(int)gameFont].fontSize = originalFontSize;
            GUI.color = Color.white;
            Text.Anchor = TextAnchor.UpperLeft;
        }
        }
    }
}
