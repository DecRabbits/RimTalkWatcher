namespace RimTalkWatcher
{
    /// <summary>
    /// 选择信弹框判定桥（v0.6.33）：纯字符串逻辑，无 Verse 依赖，可离线断言。
    ///
    /// 背景：RimWorld 的选择信弹框统一走 RimWorld.Dialog_NodeTreeWithFactionInfo 构造函数，
    /// 但任务对话、商队勒索、档案回访也复用它。这里用「弹框正文/标题 ↔ 在列信件正文/标题」
    /// 反向匹配，只放行真信件弹框。DeathLetter 会在正文后追加战斗日志，故用 StartsWith。
    /// </summary>
    public static class ChoiceDialogBridge
    {
        /// <summary>正文互为首尾扩展（DeathLetter 追加日志 / 档案回访摘要）且足够长，
        /// 或标题精确等于信件标题。短文本一律不放行，防「OK」类通用按钮误命中。</summary>
        private const int MinBodyLen = 8;

        public static bool IsLetterDialog(string nodeText, string dialogTitle, string letterText, string letterLabel)
        {
            bool hasNode = !string.IsNullOrEmpty(nodeText);
            bool hasTitle = !string.IsNullOrEmpty(dialogTitle);
            if (!hasNode && !hasTitle) return false;

            if (hasNode && !string.IsNullOrEmpty(letterText))
            {
                string a = nodeText.Trim();
                string b = letterText.Trim();
                if (a.Length >= MinBodyLen && b.Length >= MinBodyLen
                    && (a.StartsWith(b, System.StringComparison.Ordinal)
                        || b.StartsWith(a, System.StringComparison.Ordinal)))
                    return true;
            }
            if (hasTitle && !string.IsNullOrEmpty(letterLabel))
                return dialogTitle.Trim() == letterLabel.Trim();
            return false;
        }
    }
}
