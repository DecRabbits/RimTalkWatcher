using System;
using System.Collections.Generic;

namespace RimTalkWatcher
{
    /// <summary>
    /// 导演台命令注册表（可拓展性核心）：网页 POST 的每条命令经这里分发。
    /// 新增指令 = 在 WorldComp_Watcher.RegisterBuiltinCommands（或任意初始化点）一行
    /// DirectorCommands.Register("名字", "说明", (w, raw) => { ... })——不需要改分发器。
    /// 约定：raw 是完整 JSON body；处理器自行 ExtractJsonField 取参；异常由分发器兜底。
    /// 返回值：null = 成功；非 null = 失败/拒绝原因（回传给网页 ack，前端能看到真实结果）。
    /// 说明文案进 /api/tools 能力清单（外部 AI agent 发现工具面用）。
    /// </summary>
    public static class DirectorCommands
    {
        public delegate string Handler(WorldComp_Watcher watcher, string raw);

        private static readonly Dictionary<string, Handler> Handlers =
            new Dictionary<string, Handler>(StringComparer.Ordinal);
        private static readonly Dictionary<string, string> Descriptions =
            new Dictionary<string, string>(StringComparer.Ordinal);

        /// <summary>注册/覆盖一条命令（带说明文案）。</summary>
        public static void Register(string name, string desc, Handler handler)
        {
            if (string.IsNullOrEmpty(name) || handler == null) return;
            Handlers[name] = handler;
            Descriptions[name] = desc ?? "";
        }

        /// <summary>命令说明（能力清单用；未注册返回空）。</summary>
        public static string Describe(string name)
        {
            string d;
            return Descriptions.TryGetValue(name ?? "", out d) ? d : "";
        }

        /// <summary>分发。返回 null = 成功；非 null = 失败原因；未知命令返回对应提示。</summary>
        public static string TryDispatch(string name, WorldComp_Watcher watcher, string raw)
        {
            if (string.IsNullOrEmpty(name)) return "缺少命令名";
            Handler h;
            if (!Handlers.TryGetValue(name, out h)) return "未知命令：" + name;
            string reason = h(watcher, raw);
            // 命令成功后立即落盘侧车：网页改完常立刻回主菜单，30s 心跳来不及；
            // 主菜单态世界键变 default，延迟落盘会写错桶（加载读真实键 → "清空"）。
            // 只有脏了才写（内部判断），低频命令主线程一次写盘无性能顾虑。
            if (reason == null) ColonyKnowledge.FlushSidecarNow();
            return reason;
        }

        public static IEnumerable<string> Names { get { return Handlers.Keys; } }
    }
}
