using System.Collections.Generic;
using UnityEngine;
using Verse;

namespace RimTalkWatcher
{
    /// <summary>
    /// 悬浮窗（RimTalk 成熟风格：无白边、悬停齿轮/X 操作栏、TexUI 缩放角标、
    /// 透明度/字体大小内联设置）。
    /// </summary>
    public class WatcherOverlay : MapComponent
    {
        // ── 评论消息缓存 ──
        private List<CommentEntry> _recentComments = new List<CommentEntry>();
        private const int MaxDisplayed = 8;
        private bool _visible = true;
        private Rect _windowRect = new Rect(20, 80, 420, 200);

        // ── 拖拽/缩放（RimTalk 模式） ──
        private bool _isDragging;
        private bool _isResizing;
        private Vector2 _dragStartOffset;
        private bool _showSettingsDropdown;

        // ── 屏幕空间 Rect 缓存（RimTalk 模式：HitTest 用屏幕坐标） ──
        private Rect _gearIconScreenRect;
        private Rect _closeIconScreenRect;
        private Rect _settingsDropdownRect;
        private Rect _dragHandleRect;
        private Rect _localResizeHandleRect;
        private Rect _screenResizeHandleRect;

        // ── 布局常量 ──
        private const float OptionsBarHeight = 30f;
        private const float ResizeHandleSize = 24f;
        private const float DropdownWidth = 200f;
        private const float DropdownHeight = 200f;

        // ── 对话输入行 ──
        private string _dialogueInput = "";
        private bool _channelsOpen = false;
        private const float DialogueInputH = 30f;

        // ── 静态单例 ──
        private static WatcherOverlay _current;
        public static WatcherOverlay Current
        {
            get { return _current; }
        }

        public WatcherOverlay(Map map) : base(map)
        {
            _current = this;
            if (RimTalkWatcherMod.Instance != null)
            {
                RimTalkWatcherSettings s = RimTalkWatcherMod.Instance.Settings;
                if (s.overlayRectW > 0 && s.overlayRectH > 0)
                    _windowRect = new Rect(s.overlayRectX, s.overlayRectY, s.overlayRectW, s.overlayRectH);
            }
        }

        public override void MapRemoved()
        {
            base.MapRemoved();
            if (_current == this) _current = null;
        }

        public void AddComment(string comment, string narratorName)
        {
            if (string.IsNullOrEmpty(comment)) return;
            _recentComments.Insert(0, new CommentEntry
            {
                comment = comment,
                narratorName = narratorName,
                tickCreated = Find.TickManager.TicksGame
            });
            while (_recentComments.Count > MaxDisplayed)
                _recentComments.RemoveAt(_recentComments.Count - 1);
        }

        /// <summary>
        /// 重新显示悬浮窗（供 Mod 设置面板「重新打开悬浮窗」按钮调用）。
        /// </summary>
        public static void Reopen()
        {
            if (_current != null)
            {
                _current._visible = true;
                Log.Message("[RimTalkWatcher] 悬浮窗已重新打开");
            }
            else
            {
                Log.Warning("[RimTalkWatcher] 当前没有可用地图，无法打开悬浮窗（进入殖民地后再试）");
            }
        }

        // ══════════════════════════════════════════════
        //  主绘制入口（RimTalk 模式：先 HandleInput 再绘图）
        // ══════════════════════════════════════════════

        public override void MapComponentOnGUI()
        {
            bool dialogueOn = RimTalkWatcherMod.Instance != null
                && RimTalkWatcherMod.Instance.Settings.enableDialogue;
            if (!_visible) return;
            if (!dialogueOn && _recentComments.Count == 0) return;
            if (Find.CurrentMap == null) return;
            if (Verse.Current.ProgramState != ProgramState.Playing) return;

            RimTalkWatcherSettings settings = RimTalkWatcherMod.Instance != null
                ? RimTalkWatcherMod.Instance.Settings : null;
            if (settings == null) return;

            // 字幕模式（displayMode=4）：悬浮窗整体隐藏，评论由 SubtitleOverlay 显示，
            // 避免留下只有旧消息的「僵死窗口」。对话输入也随之隐藏（切回其他模式可用）。
            if (settings.displayMode == 4) return;

            if (_windowRect.width <= 0 || _windowRect.height <= 0)
                _windowRect = new Rect(20, 80, 420, 200);
            ClampToScreen(ref _windowRect);

            // 计算屏幕空间 HitTest Rect（先于 Draw，同 RimTalk）
            float iconSize = OptionsBarHeight - 4f;
            _dragHandleRect.Set(_windowRect.x, _windowRect.y,
                _windowRect.width, OptionsBarHeight);
            _gearIconScreenRect.Set(_windowRect.xMax - iconSize - 5f,
                _windowRect.y + 2f, iconSize, iconSize);
            // X 关闭图标（纯字符无底色，位于齿轮左侧）
            _closeIconScreenRect.Set(
                _gearIconScreenRect.x - 4f - iconSize,
                _gearIconScreenRect.y, iconSize, iconSize);

            float dropdownY = _gearIconScreenRect.yMax;
            if (dropdownY + DropdownHeight > Verse.UI.screenHeight)
                dropdownY = _gearIconScreenRect.y - DropdownHeight;

            _settingsDropdownRect.Set(
                _gearIconScreenRect.x - DropdownWidth + _gearIconScreenRect.width,
                dropdownY, DropdownWidth, DropdownHeight);

            _screenResizeHandleRect.Set(_windowRect.xMax - ResizeHandleSize,
                _windowRect.yMax - ResizeHandleSize,
                ResizeHandleSize, ResizeHandleSize);

            HandleInput(ref _windowRect);

            bool isMouseOver = Mouse.IsOver(_windowRect);
            float opacity = settings.overlayOpacity;
            if (opacity <= 0f) opacity = 0.01f;

            // ── 开始窗口绘制（组内局部坐标） ──
            GUI.BeginGroup(_windowRect);
            Rect inRect = new Rect(Vector2.zero, _windowRect.size);

            // 背景——无白边框（RimTalk 纯色风）
            Widgets.DrawBoxSolid(inRect, new Color(0.08f, 0.08f, 0.10f, opacity));

            // ── 悬停操作栏（齿轮 + 关闭，仅鼠标在窗口内时显示） ──
            if (isMouseOver && !_showSettingsDropdown)
            {
                Rect optionsRect = new Rect(inRect.x, inRect.y, inRect.width, OptionsBarHeight);
                DrawOptionsBar(optionsRect);

                // 右下角缩放角标
                _localResizeHandleRect.Set(inRect.width - ResizeHandleSize,
                    inRect.height - ResizeHandleSize,
                    ResizeHandleSize, ResizeHandleSize);
                GUI.DrawTexture(_localResizeHandleRect, TexUI.WinExpandWidget);
                TooltipHandler.TipRegion(_localResizeHandleRect,
                    "RimTalkWatcher.Overlay.ResizeTip".Translate());
            }

            // ── 消息列表 + 对话输入行 ──
            // 输入行「焦点持守」：鼠标悬停窗口 或 输入框正持有 GUI 焦点（纯键盘打字中）
            // 时显示；两者都不满足（鼠标移开且没在输入）→ 随其他 UI 一起回避隐藏。
            // 关键：正在打字（输入法候选词弹出/纯键盘输入）时焦点在 TextField → 保持显示
            // → 控件不卸载 → 焦点不丢 → 输入法不中断；点地图等其他 UI 则焦点转移自然回避。
            bool inputFocused = GUI.GetNameOfFocusedControl() == "RimTalkWatcherDialogueInput";
            float inputH = dialogueOn && (isMouseOver || inputFocused) ? DialogueInputH : 0f;
            DrawMessageList(inRect, inputH);

            if (inputH > 0f)
                DrawDialogueBar(inRect.width, inputH);

            GUI.EndGroup();

            // ── 设置弹窗外框（屏幕坐标，组外绘制） ──
            if (_showSettingsDropdown)
                DrawSettingsDropdown();
        }

        // ══════════════════════════════════════════════
        //  悬停操作栏（纯图标 X + 齿轮，无实体按钮底）
        // ══════════════════════════════════════════════

        private void DrawOptionsBar(Rect rect)
        {
            float iconSize = rect.height - 4f;
            float gap = 4f;

            // 关闭图标（X，无实体按钮：纯字符 + ButtonInvisible，左于齿轮）
            Rect closeRect = new Rect(rect.width - iconSize - 2f - iconSize - gap,
                2f, iconSize, iconSize);
            bool closeHover = Mouse.IsOver(closeRect);
            Text.Font = GameFont.Medium;
            Text.Anchor = TextAnchor.MiddleCenter;
            GUI.color = closeHover
                ? GenUI.MouseoverColor
                : new Color(1f, 1f, 1f, 0.65f);
            Widgets.Label(closeRect, "X");
            GUI.color = Color.white;
            Text.Anchor = TextAnchor.UpperLeft;
            Text.Font = GameFont.Small;
            if (Widgets.ButtonInvisible(closeRect))
                _visible = false;
            TooltipHandler.TipRegion(closeRect,
                "RimTalkWatcher.Overlay.Close".Translate());

            // 齿轮图标
            Rect iconRect = new Rect(rect.width - iconSize - 2f, 2f,
                iconSize, iconSize);
            Texture2D gearTex = ContentFinder<Texture2D>.Get(
                "UI/Icons/Options/OptionsGeneral", false);
            if (gearTex != null)
            {
                float effectiveOpacity = Mathf.Max(
                    RimTalkWatcherMod.Instance != null
                        ? RimTalkWatcherMod.Instance.Settings.overlayOpacity
                        : 0.75f, 0.3f);
                Color iconColor = Color.white;
                iconColor.a = effectiveOpacity;
                Color hoverColor = GenUI.MouseoverColor;
                hoverColor.a = effectiveOpacity;
                if (Widgets.ButtonImage(iconRect, gearTex, iconColor, hoverColor))
                    _showSettingsDropdown = !_showSettingsDropdown;
            }
            else
            {
                // 退化为文字按钮
                if (Widgets.ButtonText(iconRect, "\u2699"))
                    _showSettingsDropdown = !_showSettingsDropdown;
            }
            TooltipHandler.TipRegion(iconRect,
                "RimTalkWatcher.Settings".Translate());
        }

        // ══════════════════════════════════════════════
        //  消息列表（最新在最下，向上堆叠，底部留输入行空间）
        // ══════════════════════════════════════════════

        private void DrawMessageList(Rect inRect, float inputH)
        {
            float contentWidth = inRect.width - 16f;
            float yPos = inRect.height - inputH - 10f;

            RimTalkWatcherSettings settings = null;
            if (RimTalkWatcherMod.Instance != null)
                settings = RimTalkWatcherMod.Instance.Settings;
            int targetFontSize = (settings != null)
                ? Mathf.RoundToInt(settings.overlayFontSize) : 15;

            Text.Anchor = TextAnchor.UpperLeft;

            // 临时替换字体大小（RimTalk 同款 try-finally 保护）
            GameFont gameFont = GameFont.Small;
            int originalFontSize = Text.fontStyles[(int)gameFont].fontSize;
            try
            {
                Text.Font = gameFont;
                Text.fontStyles[(int)gameFont].fontSize = targetFontSize;

                for (int i = 0; i < _recentComments.Count; i++)
                {
                    CommentEntry entry = _recentComments[i];
                    string prefix = entry.narratorName + ": ";

                    // P0 修复：文本超两行第三行被裁——行高必须按内容**实际绘制宽度**
                    // （右列 = contentWidth - 前缀宽，比全宽更窄）计算折行数；
                    // 之前用 CalcHeight(前缀+内容, 全宽) → 折行数低估 → 行高偏小 → 第三行被裁一半
                    float prefixW = Text.CalcSize(prefix).x;
                    if (prefixW > contentWidth) prefixW = contentWidth * 0.4f;
                    float contentW = contentWidth - prefixW;
                    float lineHeight = Text.CalcHeight(entry.comment, contentW) + 6f;
                    if (lineHeight < 24f) lineHeight = 24f;

                    yPos -= lineHeight;
                    if (yPos < 4f) break;

                    // 名称（蓝色，左列）
                    Rect nameRect = new Rect(8, yPos, prefixW, lineHeight);
                    GUI.color = new Color(0.6f, 0.8f, 1f, 0.9f);
                    Widgets.Label(nameRect, prefix);

                    // 内容（白色，右列）
                    Rect commentRect = new Rect(8 + prefixW, yPos,
                        contentW, lineHeight);
                    GUI.color = new Color(1f, 1f, 1f, 0.85f);
                    Widgets.Label(commentRect, entry.comment);
                }
            }
            finally
            {
                Text.fontStyles[(int)gameFont].fontSize = originalFontSize;
            }

            GUI.color = Color.white;
        }

        // ══════════════════════════════════════════════
        //  对话输入行（频道切换 + 输入框 + 发送 + Enter）
        // ══════════════════════════════════════════════

        private void DrawDialogueBar(float windowWidth, float inputH)
        {
            var comp = WorldComp_Watcher.Current;
            float baseY = _windowRect.height - inputH - 4f;
            float innerH = inputH - 4f;
            float contentWidth = windowWidth - 16f;

            // 思考中提示
            if (comp != null && comp.IsBusy)
            {
                string busyName = comp.PendingNarratorName;
                if (string.IsNullOrEmpty(busyName)) busyName = GetChannelName();
                if (!string.IsNullOrEmpty(busyName))
                {
                    Rect busyRect = new Rect(8, baseY - 16f, contentWidth, 14f);
                    GUI.color = new Color(1f, 0.85f, 0.3f, 0.9f);
                    Text.Font = GameFont.Tiny;
                    Widgets.Label(busyRect,
                        "RimTalkWatcher.Dialogue.ThinkingIn".Translate(busyName));
                    Text.Font = GameFont.Small;
                    GUI.color = Color.white;
                }
            }

            // 频道切换按钮
            string channelName = GetChannelName();
            Rect channelBtn = new Rect(4, baseY, 84f, innerH);
            if (Widgets.ButtonText(channelBtn, "\u25be " + channelName))
                _channelsOpen = !_channelsOpen;

            // 频道下拉
            if (_channelsOpen && comp != null)
            {
                var channels = comp.BuildChannels();
                float itemH = 22f;
                float listH = channels.Count * itemH + 2f;
                float listY = baseY - listH;
                if (listY < 2f) listY = 2f;
                Rect listRect = new Rect(4, listY, 150f, listH);
                Widgets.DrawBoxSolid(listRect, new Color(0.10f, 0.10f, 0.13f, 0.95f));
                Widgets.DrawBox(listRect, 1);
                for (int i = 0; i < channels.Count; i++)
                {
                    Rect itemRect = new Rect(6, listY + 2f + i * itemH, 146f, itemH);
                    if (Widgets.ButtonText(itemRect, channels[i].Name))
                    {
                        _channelsOpen = false;
                        if (RimTalkWatcherMod.Instance != null)
                        {
                            RimTalkWatcherSettings s = RimTalkWatcherMod.Instance.Settings;
                            s.selectedChannelId = channels[i].Id;
                            s.Write();
                        }
                        Event.current.Use();
                        break;
                    }
                }
            }

            // 输入框
            GUI.SetNextControlName("RimTalkWatcherDialogueInput");
            Rect inputRect = new Rect(4 + 84f + 4f, baseY,
                contentWidth - 84f - 4f - 56f, innerH);
            _dialogueInput = Widgets.TextField(inputRect, _dialogueInput);

            // 发送按钮
            Rect sendRect = new Rect(contentWidth - 56f, baseY, 52f, innerH);
            if (Widgets.ButtonText(sendRect,
                "RimTalkWatcher.Dialogue.Send".Translate()))
                SubmitDialogue();

            // Enter 提交
            Event ev = Event.current;
            if (ev.isKey && ev.keyCode == KeyCode.Return
                && GUI.GetNameOfFocusedControl() == "RimTalkWatcherDialogueInput")
            {
                SubmitDialogue();
                ev.Use();
            }
        }

        private void SubmitDialogue()
        {
            string text = _dialogueInput.Trim();
            if (string.IsNullOrEmpty(text)) return;
            DialogueChannel channel = GetCurrentChannel();
            var comp = WorldComp_Watcher.Current;
            if (channel == null || comp == null) return;

            AddComment(text, "RimTalkWatcher.Dialogue.You".Translate());
            comp.StartDialogue(channel.Id, text);
            _dialogueInput = "";
        }

        // ══════════════════════════════════════════════
        //  频道辅助方法
        // ══════════════════════════════════════════════

        private DialogueChannel GetCurrentChannel()
        {
            var comp = WorldComp_Watcher.Current;
            if (comp == null) return null;
            var channels = comp.BuildChannels();
            if (channels == null || channels.Count == 0) return null;
            string selId = "";
            if (RimTalkWatcherMod.Instance != null)
                selId = RimTalkWatcherMod.Instance.Settings.selectedChannelId;
            for (int i = 0; i < channels.Count; i++)
                if (channels[i].Id == selId) return channels[i];
            return channels[0];
        }

        private string GetChannelName()
        {
            DialogueChannel channel = GetCurrentChannel();
            return channel != null ? channel.Name : "";
        }

        // ══════════════════════════════════════════════
        //  HandleInput（RimTalk 模式：屏幕坐标 HitTest）
        // ══════════════════════════════════════════════

        private void HandleInput(ref Rect windowRect)
        {
            Event ev = Event.current;

            if (ev.type == EventType.MouseDown && ev.button == 0)
            {
                // 设置弹窗打开时：点击弹窗外（除齿轮外）关闭弹窗
                if (_showSettingsDropdown)
                {
                    if (_settingsDropdownRect.Contains(ev.mousePosition))
                        return; // 让弹窗自己处理点击
                    if (!_gearIconScreenRect.Contains(ev.mousePosition))
                    {
                        _showSettingsDropdown = false;
                        ev.Use();
                        return;
                    }
                }

                // 缩放角标
                if (_screenResizeHandleRect.Contains(ev.mousePosition))
                {
                    _isResizing = true;
                    ev.Use();
                }
                // 标题栏拖动（排除齿轮 + X 关闭图标区域——否则 MouseDown
                // 被拖拽逻辑 Use() 掉，图标按钮收不到点击，X 会「失灵」）
                else if (_dragHandleRect.Contains(ev.mousePosition)
                    && !_gearIconScreenRect.Contains(ev.mousePosition)
                    && !_closeIconScreenRect.Contains(ev.mousePosition))
                {
                    _isDragging = true;
                    _dragStartOffset = ev.mousePosition - windowRect.position;
                    ev.Use();
                }
            }
            else if (ev.type == EventType.MouseUp && ev.button == 0)
            {
                if (_isDragging || _isResizing)
                    SaveRect();
                _isDragging = false;
                _isResizing = false;
            }
            else if (ev.type == EventType.MouseDrag)
            {
                if (_isResizing)
                {
                    float w = ev.mousePosition.x - windowRect.x;
                    float h = ev.mousePosition.y - windowRect.y;
                    windowRect.width = Mathf.Clamp(w, 200f,
                        Verse.UI.screenWidth - windowRect.x);
                    windowRect.height = Mathf.Clamp(h, 60f,
                        Verse.UI.screenHeight - windowRect.y);
                    ev.Use();
                }
                else if (_isDragging)
                {
                    windowRect.position = ev.mousePosition - _dragStartOffset;
                    ev.Use();
                }
                ClampToScreen(ref windowRect);
            }
        }

        // ══════════════════════════════════════════════
        //  设置弹窗（内联 Listing_Standard，屏幕坐标）
        // ══════════════════════════════════════════════

        private void DrawSettingsDropdown()
        {
            RimTalkWatcherSettings settings = null;
            if (RimTalkWatcherMod.Instance != null)
                settings = RimTalkWatcherMod.Instance.Settings;
            if (settings == null) return;

            Widgets.DrawBoxSolid(_settingsDropdownRect,
                new Color(0.15f, 0.15f, 0.15f, 0.95f));

            Listing_Standard listing = new Listing_Standard();
            listing.Begin(_settingsDropdownRect.ContractedBy(10f));

            // 透明度滑块
            listing.Label("RimTalkWatcher.Settings.OverlayOpacity".Translate()
                + ": " + settings.overlayOpacity.ToString("P0"));
            settings.overlayOpacity = listing.Slider(settings.overlayOpacity, 0f, 1.0f);

            listing.Gap(6f);

            // 字体大小滑块
            listing.Label("RimTalkWatcher.Settings.OverlayFontSize".Translate()
                + ": " + settings.overlayFontSize.ToString("F0"));
            float newSize = listing.Slider(
                Mathf.Round(settings.overlayFontSize), 10f, 24f);
            if (Mathf.Round(newSize) != Mathf.Round(settings.overlayFontSize))
                settings.overlayFontSize = newSize;

            listing.Gap(12f);

            if (listing.ButtonText(
                "RimTalkWatcher.Settings.Close".Translate()))
            {
                settings.Write();
                _showSettingsDropdown = false;
            }

            listing.End();
        }

        // ══════════════════════════════════════════════
        //  位置持久化
        // ══════════════════════════════════════════════

        private void SaveRect()
        {
            if (RimTalkWatcherMod.Instance == null) return;
            RimTalkWatcherSettings s = RimTalkWatcherMod.Instance.Settings;
            s.overlayRectX = _windowRect.x;
            s.overlayRectY = _windowRect.y;
            s.overlayRectW = _windowRect.width;
            s.overlayRectH = _windowRect.height;
            s.Write();
        }

        private static void ClampToScreen(ref Rect rect)
        {
            rect.x = Mathf.Clamp(rect.x, 0f, Verse.UI.screenWidth - rect.width);
            rect.y = Mathf.Clamp(rect.y, 0f, Verse.UI.screenHeight - rect.height);
        }

        // ══════════════════════════════════════════════
        //  消息条目结构
        // ══════════════════════════════════════════════

        private struct CommentEntry
        {
            public string comment;
            public string narratorName;
            public int tickCreated;
        }
    }
}