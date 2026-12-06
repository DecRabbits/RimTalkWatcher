using System;
using RimWorld;
using Verse;

namespace RimTalkWatcher
{
    public static class NarratorDisplay
    {
        static string _lastDisplayText;   // 复读拦截：与上一条完全相同则丢弃

        public static void ShowComment(string comment, string narratorName, bool allowDuplicate = false)
        {
            if (string.IsNullOrEmpty(comment))
            {
                Log.Warning("[RimTalkWatcher] ShowComment 收到空评论，跳过。");
                return;
            }

            RimTalkWatcherSettings settings = null;
            if (RimTalkWatcherMod.Instance != null)
                settings = RimTalkWatcherMod.Instance.Settings;

            int mode = (settings != null) ? settings.displayMode : 0;

            // 朗读标记（[开心]/[停顿] 等）只给 TTS 消费，显示永远用净文本
            string displayText = RimTalkWatcher.Tts.TtsTextParser.StripTags(comment);
            if (string.IsNullOrEmpty(displayText))
                displayText = comment; // 纯标签兜底（理论上 Enqueue 已过滤）

            // 复读拦截：同一句一字不差的重复（不管来自哪条路径）直接拦掉。
            // 诊断日志带文本摘要，用于区分「投递了两次」还是「文本本身重复」。
            if (!allowDuplicate)
            {
                if (displayText == _lastDisplayText)
                {
                    Log.Warning("[RimTalkWatcher] 复读拦截（与上一条完全相同）: " + Summarize(displayText));
                    return;
                }
            }
            _lastDisplayText = displayText;

            switch (mode)
            {
                case 0: ShowAsMessage(displayText, narratorName); break;
                case 1: ShowAsOverlay(displayText, narratorName); break;
                case 2: ShowAsLetter(displayText, narratorName); break;
                case 3: break; // closed
                case 4: ShowAsSubtitle(displayText, narratorName); break;
                default: ShowAsMessage(displayText, narratorName); break;
            }

            // 朗读：投递原文（含标记），由 TtsManager 决定是否合成播放。
            // 与显示模式无关——关闭显示也能朗读。
            try { RimTalkWatcher.Tts.TtsManager.Enqueue(comment); }
            catch (Exception ex) { Log.Warning("[RimTalkWatcher] 朗读投递失败: " + ex.Message); }
        }

        private static string Summarize(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            string t = s.Replace("\n", " ").Trim();
            return t.Length <= 24 ? t : t.Substring(0, 24) + "…";
        }

        private static void ShowAsMessage(string comment, string narratorName)
        {
            try
            {
                string displayText = narratorName + ": " + comment;
                Verse.Message msg = new Verse.Message(displayText, MessageTypeDefOf.NeutralEvent);
                Messages.Message(msg, false);
            }
            catch (Exception ex)
            {
                Log.Warning("[RimTalkWatcher] 底部消息失败，降级为信件: " + ex.Message);
                ShowAsLetter(comment, narratorName);
            }
        }

        private static void ShowAsOverlay(string comment, string narratorName)
        {
            try
            {
                // 多地图安全（v0.4.2）：优先取当前地图的组件实例。
                // 旧版用静态 Current（指向最后创建的地图），存档含多张地图时
                // 投递进不在屏组件 → 悬浮窗收不到新消息（表现为「冻结」）。
                WatcherOverlay overlay = null;
                if (Find.CurrentMap != null)
                    overlay = Find.CurrentMap.GetComponent<WatcherOverlay>();
                if (overlay == null)
                    overlay = WatcherOverlay.Current;
                if (overlay != null)
                {
                    overlay.AddComment(comment, narratorName);
                }
                else
                {
                    Log.Warning("[RimTalkWatcher] 叠加层不可用，使用底部消息。");
                    ShowAsMessage(comment, narratorName);
                }
            }
            catch (Exception ex)
            {
                Log.Warning("[RimTalkWatcher] 叠加层失败，降级为消息: " + ex.Message);
                ShowAsMessage(comment, narratorName);
            }
        }

        /// <summary>
        /// 使命召唤式字幕（displayMode = 4）：底部居中深色字幕条，自动淡出。
        /// 条目进静态共享队列（多地图安全，v0.4.2），当前地图组件负责绘制。
        /// </summary>
        private static void ShowAsSubtitle(string comment, string narratorName)
        {
            try
            {
                SubtitleOverlay.AddSubtitle(narratorName, comment);
            }
            catch (Exception ex)
            {
                Log.Warning("[RimTalkWatcher] 字幕显示失败，降级为消息: " + ex.Message);
                ShowAsMessage(comment, narratorName);
            }
        }

        private static void ShowAsLetter(string comment, string narratorName)
        {
            try
            {
                LetterDef letterDef = LetterDefOf.NeutralEvent;
                if (letterDef == null)
                {
                    Log.Error("[RimTalkWatcher] LetterDefOf.NeutralEvent 为 null！");
                    return;
                }

                Letter letter = LetterMaker.MakeLetter(narratorName, comment, letterDef);
                if (letter == null)
                {
                    Log.Error("[RimTalkWatcher] LetterMaker.MakeLetter 返回 null！");
                    return;
                }

                Find.LetterStack.ReceiveLetter(letter);
            }
            catch (Exception ex)
            {
                Log.Error("[RimTalkWatcher] 信件显示异常: " + ex.ToString());
            }
        }
    }
}
