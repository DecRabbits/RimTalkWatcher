using System;
using System.Collections.Generic;
using System.Text;

namespace RimTalkWatcher
{
    /// <summary>
    /// 事件语义分类器（对抗"张冠李戴"专项）：
    ///   世界事件（袭击/婚礼/天气——殖民地里真实发生的事）
    ///   警报（殖民地内部待办面板——已有专属语义块，走 Alert 通道注入）
    ///   玩家操作（屏幕外玩家用界面安排的事：蓝图/规划——小人只照做，界面上才可见）
    ///   系统反馈（玩家操作触发的报错/提示：无法建造/需要先研究——**世界里什么都没发生**）
    /// 叙事者有打破次元壁人格（mode 1/2："你和屏幕前的玩家一样隔着屏幕观察"），
    /// 但 prompt 里从不告诉它"眼前这条是界面事还是世界事"——它就会把玩家点蓝图的系统报错
    /// 讲成"有个人在盖"（用户实测案例）。分类结果以纪律行注入 ctx，评论前纠偏。
    /// 分类规则外置（Data/SemanticsRules.json，双语+用户可扩展；mod 数据资产，非常识库非设置）——
    /// 文件缺失/损坏回退内置默认（fail-safe）；改文件重启游戏生效。
    /// </summary>
    public static class EventSemantics
    {
        public enum Cat { WorldEvent, Alert, PlayerOp, SystemMsg }

        // 内置默认（双语范本；文件加载失败时的 fail-safe 基线——分发版 Data/SemanticsRules.json 与此同步）
        private static string[] _worldPatterns =
        {
            "暴雨", "下雨", "降雨", "大雪", "降雪", "暴雪", "寒潮", "热浪", "干旱", "沙尘暴", "雷暴", "日蚀", "闪电",
            "袭击", "袭击者", "海盗", "掠夺者", "野蛮人", "突袭", "围攻", "伏击", "虫害", "虫巢", "机械族", "瘟疫", "疾病", "流感",
            "食物中毒", "精神崩溃", "暴走", "狂暴", "火灾", "断电", "停电", "失恋", "婚礼", "订婚", "派对", "聚会", "庆典",
            "商队", "旅队", "访客", "旅者", "难民", "囚徒", "俘虏", "获救", "被救", "探险", "遗迹", "太空服",
            "rained", "snowing", "cold snap", "heat wave", "eclipse", "raid", "raiders", "pirates", "sieged",
            "infestation", "mechanoids", "wedding", "party", "caravan", "visitors", "prisoner", "rescued",
            "refugee", "solar flare", "blight", "toxic fallout", "wildfire", "tornado"
        };
        private static string[] _systemPatterns =
        {
            "无法", "不能", "不支持", "不可用", "不可建", "无法放置", "位置无效", "需先", "请先",
            "先研究", "先完成", "材料不足", "缺少材料", "材料不够", "失败", "错误", "非法", "无效", "已取消", "拒绝",
            "超出范围", "太近", "无法到达", "没有可用的", "暂停中", "自动保存", "正在保存", "存档完成", "已保存",
            "正在载入", "载入完成", "无法执行", "无法操作", "无法使用", "目标无效",
            "cannot", "can't", "cannot be", "not supported", "unable to", "unavailable", "requires research",
            "not enough", "no valid", "invalid", "failed", "must first", "cancelled", "canceled",
            "out of range", "too close", "unreachable", "paused", "autosaving", "saved", "loading", "loaded"
        };
        private static string[] _playerOpPatterns =
        {
            "玩家安排", "玩家规划", "玩家下令", "玩家建造", "玩家指定", "蓝图", "规划", "划线", "优先级",
            "种植区", "储存区", "家区", "限定", "允许", "禁止", "标记", "设置为", "取消标记",
            "blueprint", "blueprints placed", "player designated", "designated zone", "storage zone",
            "allowed", "forbidden", "priority"
        };

        private static bool _rulesLoaded;

        /// <summary>
        /// 加载外置规则（mod 根目录 Data/SemanticsRules.json；RimTalkWatcherMod 构造时调用）。
        /// 解析失败/文件缺失 → 保留内置默认（fail-safe）；日志记结果。
        /// </summary>
        public static void LoadRules(string modRootDir)
        {
            if (_rulesLoaded) return;
            _rulesLoaded = true;
            _modRoot = modRootDir;   // 网页过滤词写回（SetRules→SaveRules）落盘用
            try
            {
                string path = System.IO.Path.Combine(modRootDir ?? "", "Data", "SemanticsRules.json");
                if (!System.IO.File.Exists(path))
                {
                    Verse.Log.Message("[RimTalkWatcher] 语义规则文件不存在（用内置默认）：" + path);
                    return;
                }
                string json = System.IO.File.ReadAllText(path);
                string[] world = ExtractStringArray(json, "worldPatterns");
                string[] sys = ExtractStringArray(json, "systemPatterns");
                string[] player = ExtractStringArray(json, "playerOpPatterns");
                if (world != null) _worldPatterns = world;
                if (sys != null) _systemPatterns = sys;
                if (player != null) _playerOpPatterns = player;
                Verse.Log.Message("[RimTalkWatcher] 语义规则已加载：世界 " + _worldPatterns.Length
                    + " / 系统 " + _systemPatterns.Length + " / 玩家 " + _playerOpPatterns.Length + " 条（Data/SemanticsRules.json）");
            }
            catch (Exception ex)
            {
                Verse.Log.Warning("[RimTalkWatcher] 语义规则加载失败（用内置默认）：" + ex.Message);
            }
        }

        /// <summary>极简 JSON 字符串数组提取——唯一实现在 JsonUtil.ExtractStringArray（本壳保留调用点）。</summary>
        private static string[] ExtractStringArray(string json, string key)
        {
            return JsonUtil.ExtractStringArray(json, key);
        }

        /// <summary>mod 根目录（LoadRules 时记录；网页过滤词写回落盘用）。</summary>
        private static string _modRoot;

        /// <summary>当前规则导出（网页设置页快照用——BuildStateJson→BuildJson）。</summary>
        public static string BuildJson()
        {
            StringBuilder sb = new StringBuilder(1024);
            sb.Append("{\"world\":[");
            AppendArr(sb, _worldPatterns);
            sb.Append("],\"sys\":[");
            AppendArr(sb, _systemPatterns);
            sb.Append("],\"player\":[");
            AppendArr(sb, _playerOpPatterns);
            sb.Append("]}");
            return sb.ToString();
        }

        private static void AppendArr(StringBuilder sb, string[] arr)
        {
            for (int i = 0; i < arr.Length; i++)
            {
                if (i > 0) sb.Append(",");
                sb.Append("\"").Append(JsonUtil.Escape(arr[i])).Append("\"");
            }
        }

        /// <summary>
        /// 网页「语义过滤词」写回（导演台 semset 命令的唯一入口）：
        /// 更新数组 → 立即生效 → 原子写回 Data/SemanticsRules.json（重启保留）。
        /// 任一数组为 null 表示该组保持不变；空数组合法（清空该组=全部兜底世界事件）。
        /// 单词上限 40 字、每组上限 120 条（防刷爆 JSON 与分类循环）。
        /// </summary>
        public static string SetRules(string[] world, string[] sys, string[] player)
        {
            string err = Sanitize(world) ?? Sanitize(sys) ?? Sanitize(player);
            if (err != null) return err;
            if (world != null) _worldPatterns = world;
            if (sys != null) _systemPatterns = sys;
            if (player != null) _playerOpPatterns = player;
            string saveErr = SaveRules();
            Verse.Log.Message("[RimTalkWatcher] 语义过滤词已更新（导演台）：世界 " + _worldPatterns.Length
                + " / 系统 " + _systemPatterns.Length + " / 玩家 " + _playerOpPatterns.Length + " 条");
            return saveErr;
        }

        /// <summary>清洗校验：每组 ≤120 条、单词 ≤40 字；通过返回 null，否则返回错误提示。</summary>
        private static string Sanitize(string[] arr)
        {
            if (arr == null) return null;
            if (arr.Length > 120) return "单组过滤词超过 120 条";
            for (int i = 0; i < arr.Length; i++)
                if (arr[i].Length > 40) return "过滤词过长（>40 字）：" + (arr[i].Length > 20 ? arr[i].Substring(0, 20) + "…" : arr[i]);
            return null;
        }

        /// <summary>原子写回 Data/SemanticsRules.json（tmp + Replace；失败返回错误信息不抛出——不打断游戏）。</summary>
        private static string SaveRules()
        {
            try
            {
                if (string.IsNullOrEmpty(_modRoot)) return "mod 根目录未知（规则尚未加载）";
                StringBuilder sb = new StringBuilder(2048);
                sb.Append("{\n");
                sb.Append("  \"_readme\": \"导演台语义分类规则（按顺序包含匹配：world 白名单先救——防天气/播报类被误判成系统提示；system=屏幕外提示/报错/保存失败类；player=界面安排类；都不中=兜底世界事件。中英双语，网页改立即生效并写回本文件，改文件重启游戏生效）\",\n");
                sb.Append("  \"worldPatterns\": [");
                AppendLines(sb, _worldPatterns);
                sb.Append("  ],\n");
                sb.Append("  \"systemPatterns\": [");
                AppendLines(sb, _systemPatterns);
                sb.Append("  ],\n");
                sb.Append("  \"playerOpPatterns\": [");
                AppendLines(sb, _playerOpPatterns);
                sb.Append("  ]\n");
                sb.Append("}");
                string path = System.IO.Path.Combine(_modRoot, "Data", "SemanticsRules.json");
                string tmp = path + ".tmp";
                System.IO.File.WriteAllText(tmp, sb.ToString());
                if (System.IO.File.Exists(path)) System.IO.File.Replace(tmp, path, null);
                else System.IO.File.Move(tmp, path);
                return null;
            }
            catch (Exception ex)
            {
                return "写回 SemanticsRules.json 失败：" + ex.Message;
            }
        }

        private static void AppendLines(StringBuilder sb, string[] arr)
        {
            for (int i = 0; i < arr.Length; i++)
            {
                sb.Append("\n    \"").Append(JsonUtil.Escape(arr[i])).Append("\"");
                if (i < arr.Length - 1) sb.Append(",");
            }
            if (arr.Length > 0) sb.Append("\n  ");
        }

        /// <summary>按事件入口来源 + 文本分类（顺序：world 白名单先救 → system → player → world）。</summary>
        public static Cat Classify(string source, string text)
        {
            string t = text ?? "";
            if (source == "alert") return Cat.Alert;
            if (source == "playerop") return Cat.PlayerOp;
            if (source == "message")
            {
                if (Hits(t, _worldPatterns)) return Cat.WorldEvent; // 天气/播报类先救（防"暴雨"被误判系统）
                if (Hits(t, _systemPatterns)) return Cat.SystemMsg;
                return Cat.WorldEvent;
            }
            if (Hits(t, _worldPatterns)) return Cat.WorldEvent;
            if (Hits(t, _systemPatterns)) return Cat.SystemMsg;
            if (Hits(t, _playerOpPatterns)) return Cat.PlayerOp;
            return Cat.WorldEvent;
        }

        private static bool Hits(string text, string[] patterns)
        {
            for (int i = 0; i < patterns.Length; i++)
                if (text.IndexOf(patterns[i], StringComparison.Ordinal) >= 0) return true;
            return false;
        }

        /// <summary>类别名（思考流/时间线标签用）。</summary>
        public static string Name(Cat c)
        {
            switch (c)
            {
                case Cat.Alert: return "警报";
                case Cat.PlayerOp: return "玩家";
                case Cat.SystemMsg: return "系统";
                default: return "世界事件";
            }
        }

        /// <summary>纪律行（注入 ctx；世界事件/警报返回 null——各自已有语义框架）。</summary>
        public static string Discipline(Cat c)
        {
            if (c == Cat.SystemMsg)
                return "语义类别：系统反馈——这是屏幕外玩家的操作触发的系统提示/报错（比如蓝图放不了、需要先研究），"
                    + "殖民地里**什么都没有发生**：小人看不见界面、不知道玩家在点什么，世界也没有变化。"
                    + "你以「看着玩家玩的旁观者」身份像吐槽队友一样调侃玩家或报错本身，"
                    + "绝不能写成殖民地世界内发生的事（不是有人盖、有人来、有人丢了东西）。";
            if (c == Cat.PlayerOp)
                return "语义类别：玩家操作——这是屏幕外的玩家用界面主动安排的事（蓝图/规划/指令），"
                    + "殖民地里的小人只是照安排干活。你可以评论玩家的决策（像吐槽队友），"
                    + "不要写成殖民地自己发生的变化。";
            return null;
        }

        /// <summary>给叙事 ctx 注纪律行（警报等已带"语义说明"的 ctx 不重复注入）。</summary>
        public static string ApplyDiscipline(string eventType, string description, string extraContext)
        {
            Cat c = Classify(null, eventType + " " + (description ?? ""));
            string disc = Discipline(c);
            if (disc == null) return extraContext;
            if (!string.IsNullOrEmpty(extraContext) && extraContext.Contains("语义说明")) return extraContext;
            return string.IsNullOrEmpty(extraContext) ? disc : disc + "\n\n" + extraContext;
        }
    }
}
