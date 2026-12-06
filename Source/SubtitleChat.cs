using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimTalkWatcher
{
    /// <summary>
    /// 字幕模式（displayMode=4）对话输入（v0.6.25）：
    /// 玩家在电影字幕模式下不再需要切回悬浮窗才能「反驳」——
    /// 右下角系统按钮排（美观度/自动家区那一排，GlobalControlsUtility.DoPlaySettings 的
    /// WidgetRow）新增一枚气泡图标，点击三挡轮换：
    ///   0 关（默认）——纯字幕，零输入 UI；
    ///   1 常开——字幕下方固定显示一条对话输入条（频道 + 输入框 + 发送）；
    ///   2 悬停唤出——鼠标悬停在字幕条上时才浮现输入条，点进输入框后即使鼠标移开也
    ///     保持显示，直到焦点离开（点别处/发送后移开鼠标）。
    /// 发送的玩家发言以「你」为说话人走字幕显示，AI 回复经 NarratorDisplay 正常路由回字幕。
    ///
    /// 「硬控」语义：输入框持有 GUI 焦点期间，字幕寿命钟冻结（见 SubtitleOverlay._clockNow），
    /// 已有字幕不老化不淡出，退出输入框后恢复计时。
    ///
    /// 版本安全：DoPlaySettings 自 1.0 起签名未变（WidgetRow, bool, ref float）；
    /// 参数按位置取（[HarmonyArgument]），避免 1.6/1.7 参数名差异（项目既有纪律）。
    /// 性能：关挡（mode=0）时每帧只多一次设置字段读 + 三次比较，无绘制无分配；
    /// 输入条绘制路径与悬浮窗对话行同量级（一次 TextField + 两枚按钮）。
    /// </summary>
    public static class SubtitleChat
    {
        /// <summary>输入框控件名（SubtitleOverlay 冻结钟与焦点判断共用）。</summary>
        public const string InputControlName = "RimTalkWatcherSubtitleChatInput";

        private const float BarHeight = 30f;
        private const float BarWidth = 420f;
        private const float ChannelBtnW = 84f;
        private const float SendBtnW = 52f;

        // 上帧输入条屏幕矩形（mode 2 的「鼠标还在输入条上就别收」判断用）
        private static Rect _chatBarRect;
        // 频道下拉展开时的列表矩形（点空白判定要排除它，否则选频道会顺带失焦）
        private static Rect _openListRect = Rect.zero;
        private static string _dialogueInput = "";
        private static bool _channelsOpen = false;

        // 焦点/活动追踪（v0.6.25 交互返工：点空白解焦 + 无操作自动退档）
        private static bool _wasFocused = false;
        private static float _defocusRealTime = -1f;       // 失焦时刻（mode 1 退档计时起点）
        private static float _lastActivityRealTime = -1f;  // 最近一次键入/聚焦
        private const float DefocusRevertSec = 12f;        // 失焦后无操作保持多久再退回灰档
        private const float BlankExitRevertSec = 3f;       // 点空白退出输入的：3 秒就离开（用户定调）
        private const float IdleRevertSec = 45f;           // 持焦但没打字且屏幕无字幕：多久自动退出
        private static bool _blankExit = false;            // 本次失焦是否由「点空白」引起（3 秒快退用）

        // ══════════════════════════════════════════════
        //  右下角图标：三挡轮换（Harmony postfix，PatchAll 自动注册）
        // ══════════════════════════════════════════════

        [HarmonyPatch(typeof(GlobalControlsUtility), "DoPlaySettings")]
        public static class Patch_SubtitleChatToggle
        {
            // 按位置取参（项目纪律：不用参数名，防 1.6/1.7 差异）；curBaseY 不需要——
            // 图标画进 rowVisibility 本身，超宽由 WidgetRow 自动向上折行。
            public static void Postfix([HarmonyArgument(0)] WidgetRow rowVisibility,
                [HarmonyArgument(1)] bool worldView)
            {
                try
                {
                    if (worldView) return; // 世界视图的那排播放设置不放图标
                    if (RimTalkWatcherMod.Instance == null) return;
                    RimTalkWatcherSettings s = RimTalkWatcherMod.Instance.Settings;
                    // 图标只跟字幕模式走（不设 enableDialogue 门——它就是字幕对话的开关，
                    // 若被悬浮窗的对话开关门控，没勾那个设置时玩家永远找不到图标和输入条）
                    if (s == null || s.displayMode != 4) return;
                    if (Find.CurrentMap == null) return;
                    if (Verse.Current.ProgramState != ProgramState.Playing) return;

                    int mode = Mathf.Clamp(s.subtitleInputMode, 0, 2);

                    // 三挡三贴图（用户定调）：0 灰白 / 1 原彩 / 2 原彩+金边，
                    // 状态一眼可辨，不需要额外的底色高亮。
                    Texture2D tex = ContentFinder<Texture2D>.Get(
                        "SubtitleChat_" + mode, false);
                    string tip = ModeTip(mode);

                    // 28px（略大于原版 24，贴纸形象更可辨；row 超宽自动向上折行）
                    bool clicked = (tex != null)
                        ? rowVisibility.ButtonIcon(tex, tip, null, null, null, true, 28f)
                        : rowVisibility.ButtonText("话", tip);

                    if (clicked)
                    {
                        s.subtitleInputMode = (mode + 1) % 3;
                        s.Write();
                        // 手动换挡清掉自动退档计时，别让旧计时把新挡位秒退
                        _defocusRealTime = -1f;
                        _lastActivityRealTime = -1f;
                        _blankExit = false;
                        if (s.subtitleInputMode == 0)
                        {
                            _channelsOpen = false;
                            _chatBarRect = Rect.zero;
                            _openListRect = Rect.zero;
                            UI.UnfocusCurrentControl();
                        }
                    }
                }
                catch { }
            }
        }

        private static string ModeTip(int mode)
        {
            switch (mode)
            {
                case 1: return "RimTalkWatcher.SubtitleChat.Mode.Always".Translate();
                case 2: return "RimTalkWatcher.SubtitleChat.Mode.Hover".Translate();
                default: return "RimTalkWatcher.SubtitleChat.Mode.Off".Translate();
            }
        }

        // ══════════════════════════════════════════════
        //  输入条绘制（由 SubtitleOverlay.MapComponentOnGUI 调用，屏幕坐标）
        // ══════════════════════════════════════════════

        public static void DrawChatBar(RimTalkWatcherSettings settings, float subtitleBaseY)
        {
            // 注意：这里不再检查 enableDialogue——右下角图标的三挡轮换本身就是
            // 字幕模式对话的显式开关（悬浮窗的输入行才归 enableDialogue 管）。
            // v0.6.25 首版把两个开关绑在一起，玩家没勾悬浮窗那个就永远找不到输入框。
            int mode = Mathf.Clamp(settings.subtitleInputMode, 0, 2);
            if (mode == 0)
            {
                _chatBarRect = Rect.zero;
                _openListRect = Rect.zero;
                return;
            }

            float now = Time.realtimeSinceStartup;
            bool focused = GUI.GetNameOfFocusedControl() == InputControlName;

            // 焦点变化追踪：刚拿到焦点=活动、清退档计时；刚失焦（点空白/发送/ESC）=
            // 开始 mode 1 的「过会自动退档」计时
            if (focused && !_wasFocused)
            {
                _lastActivityRealTime = now;
                _defocusRealTime = -1f;
                _blankExit = false;
            }
            else if (!focused && _wasFocused)
            {
                _defocusRealTime = now;
            }
            _wasFocused = focused;

            // 持焦期间的键入算活动（刷新自动退档计时）
            if (focused && Event.current.type == EventType.KeyDown)
                _lastActivityRealTime = now;

            // mode 2 可见性：悬停字幕 / 输入框持焦 / 鼠标还在输入条上（否则从字幕挪向
            // 输入条的半路上条会收走，永远点不进去）——「智能保持」，不自动退档
            if (mode == 2)
            {
                Vector2 mp = Event.current.mousePosition;
                bool visible = focused || (_chatBarRect.width > 0f && _chatBarRect.Contains(mp));
                if (!visible)
                {
                    List<Rect> bars = SubtitleOverlay.BarRects;
                    for (int i = 0; i < bars.Count; i++)
                    {
                        if (bars[i].Contains(mp)) { visible = true; break; }
                    }
                }
                if (!visible)
                {
                    _chatBarRect = Rect.zero;
                    return;
                }
            }
            else
            {
                // mode 1 自动退档（用户定调）：
                // ① 持焦但 IdleRevertSec 内没打字且屏幕无字幕 → 解焦退回灰档；
                // ② 已失焦且鼠标不在条上，DefocusRevertSec 后退回灰档。
                bool hoverBar = _chatBarRect.width > 0f
                    && _chatBarRect.Contains(Event.current.mousePosition);
                if (focused)
                {
                    if (_lastActivityRealTime < 0f) _lastActivityRealTime = now;
                    if (now - _lastActivityRealTime > IdleRevertSec
                        && SubtitleOverlay.SubtitleCount == 0)
                    {
                        UI.UnfocusCurrentControl();
                        RevertToOff(settings);
                        return;
                    }
                }
                else if (_defocusRealTime > 0f && !hoverBar)
                {
                    // 点空白退出的 3 秒就走；其他失焦路径给 12 秒
                    float threshold = _blankExit ? BlankExitRevertSec : DefocusRevertSec;
                    if (now - _defocusRealTime > threshold)
                    {
                        RevertToOff(settings);
                        return;
                    }
                }
            }

            WorldComp_Watcher comp = WorldComp_Watcher.Current;
            if (comp == null) return;

            float screenW = Verse.UI.screenWidth;
            float screenH = Verse.UI.screenHeight;
            // 位置：字幕堆栈底线的下方（贴着字幕群），但不出屏
            float chatY = Mathf.Min(screenH - BarHeight - 2f,
                subtitleBaseY + SubtitleOverlay.EntryGap);
            Rect bar = new Rect((screenW - BarWidth) * 0.5f, chatY, BarWidth, BarHeight);
            _chatBarRect = bar;

            // 思考中提示（条上方一行小字，同悬浮窗措辞）
            if (comp.IsBusy)
            {
                string busyName = comp.PendingNarratorName;
                if (string.IsNullOrEmpty(busyName))
                {
                    DialogueChannel ch = GetCurrentChannel();
                    if (ch != null) busyName = ch.Name;
                }
                if (!string.IsNullOrEmpty(busyName))
                {
                    Rect busyRect = new Rect(bar.x, bar.y - 16f, BarWidth, 14f);
                    GUI.color = new Color(1f, 0.85f, 0.3f, 0.9f);
                    Text.Font = GameFont.Tiny;
                    Text.Anchor = TextAnchor.UpperCenter;
                    Widgets.Label(busyRect,
                        "RimTalkWatcher.Dialogue.ThinkingIn".Translate(busyName));
                    Text.Anchor = TextAnchor.UpperLeft;
                    Text.Font = GameFont.Small;
                    GUI.color = Color.white;
                }
            }

            // 半透明底条（与字幕条同色系，稍深一点与字幕区分）
            Widgets.DrawBoxSolid(bar, new Color(0.05f, 0.05f, 0.07f, 0.72f));

            // 频道切换
            Rect channelBtn = new Rect(bar.x + 4f, bar.y + 3f, ChannelBtnW, bar.height - 6f);
            if (Widgets.ButtonText(channelBtn, "\u25be " + GetChannelName()))
                _channelsOpen = !_channelsOpen;

            // 频道下拉（向上弹，避开底部 UI）
            _openListRect = Rect.zero;
            if (_channelsOpen)
            {
                List<DialogueChannel> channels = comp.BuildChannels();
                if (channels != null && channels.Count > 0)
                {
                    float itemH = 22f;
                    float listH = channels.Count * itemH + 2f;
                    float listY = bar.y - listH - 4f;
                    if (listY < 2f) listY = bar.yMax + 4f;
                    Rect listRect = new Rect(bar.x + 4f, listY, 150f, listH);
                    _openListRect = listRect;
                    Widgets.DrawBoxSolid(listRect, new Color(0.10f, 0.10f, 0.13f, 0.95f));
                    Widgets.DrawBox(listRect, 1);
                    for (int i = 0; i < channels.Count; i++)
                    {
                        Rect itemRect = new Rect(listRect.x + 2f, listY + 2f + i * itemH,
                            146f, itemH);
                        if (Widgets.ButtonText(itemRect, channels[i].Name))
                        {
                            _channelsOpen = false;
                            settings.selectedChannelId = channels[i].Id;
                            settings.Write();
                            Event.current.Use();
                            break;
                        }
                    }
                }
                else
                {
                    _channelsOpen = false;
                }
            }

            // 输入框
            float innerX = bar.x + 4f + ChannelBtnW + 4f;
            float innerW = BarWidth - 16f - ChannelBtnW - SendBtnW - 8f;
            GUI.SetNextControlName(InputControlName);
            Rect inputRect = new Rect(innerX, bar.y + 3f, innerW, bar.height - 6f);
            _dialogueInput = Widgets.TextField(inputRect, _dialogueInput);

            // 发送
            Rect sendRect = new Rect(bar.xMax - 4f - SendBtnW, bar.y + 3f,
                SendBtnW, bar.height - 6f);
            if (Widgets.ButtonText(sendRect, "RimTalkWatcher.Dialogue.Send".Translate()))
                Submit(comp, settings);

            // Enter 提交
            Event ev = Event.current;
            if (ev.isKey && ev.keyCode == KeyCode.Return && focused)
            {
                Submit(comp, settings);
                ev.Use();
                return;
            }

            // 点空白处解除输入状态（不吞事件——这一下点击仍照常落到地图/UI，
            // 不抢玩家的操作；频道下拉展开时不判，防选频道被顺带失焦）
            if (focused && !_channelsOpen
                && Event.current.type == EventType.MouseDown && Event.current.button == 0)
            {
                Vector2 blankMp = Event.current.mousePosition;
                if (!bar.Contains(blankMp) && !_openListRect.Contains(blankMp))
                {
                    UI.UnfocusCurrentControl();
                    _blankExit = true; // 点空白退出：3 秒后自动退回灰档
                }
            }
        }

        /// <summary>退回灰档（mode 0）：写设置、清计时、收起输入条状态。
        /// 注意：不清 _dialogueInput——离开要记住用户打到一半的话，回来接着写。</summary>
        private static void RevertToOff(RimTalkWatcherSettings settings)
        {
            settings.subtitleInputMode = 0;
            settings.Write();
            _channelsOpen = false;
            _chatBarRect = Rect.zero;
            _openListRect = Rect.zero;
            _defocusRealTime = -1f;
            _lastActivityRealTime = -1f;
            _blankExit = false;
        }

        private static void Submit(WorldComp_Watcher comp, RimTalkWatcherSettings settings)
        {
            string text = _dialogueInput.Trim();
            if (string.IsNullOrEmpty(text)) return;
            DialogueChannel channel = GetCurrentChannel();
            if (channel == null) return;
            // 玩家发言也走字幕显示（说话人=「你」），形成可反驳的对话闭环
            SubtitleOverlay.AddSubtitle("RimTalkWatcher.Dialogue.You".Translate(), text, true);
            comp.StartDialogue(channel.Id, text);
            _dialogueInput = "";
            // 一档：打完发送即退回灰档（用户定调）；二档智能保持，只解除焦点
            if (Mathf.Clamp(settings.subtitleInputMode, 0, 2) == 1)
                RevertToOff(settings);
            else
            {
                UI.UnfocusCurrentControl();
                _blankExit = false; // 发送退出不算空白退出，走 12 秒慢计时
            }
        }

        // ══════════════════════════════════════════════
        //  频道辅助（与 WatcherOverlay 同语义；字幕模式下悬浮窗隐藏，这里独立取）
        // ══════════════════════════════════════════════

        private static DialogueChannel GetCurrentChannel()
        {
            WorldComp_Watcher comp = WorldComp_Watcher.Current;
            if (comp == null) return null;
            List<DialogueChannel> channels = comp.BuildChannels();
            if (channels == null || channels.Count == 0) return null;
            string selId = RimTalkWatcherMod.Instance != null
                ? RimTalkWatcherMod.Instance.Settings.selectedChannelId : "";
            for (int i = 0; i < channels.Count; i++)
                if (channels[i].Id == selId) return channels[i];
            return channels[0];
        }

        private static string GetChannelName()
        {
            DialogueChannel channel = GetCurrentChannel();
            return channel != null ? channel.Name : "";
        }
    }
}
