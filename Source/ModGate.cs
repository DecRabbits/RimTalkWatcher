using System;
using System.Collections.Generic;
using Verse;

namespace RimTalkWatcher
{
    /// <summary>
    /// P2 Mod 归属守门（第 19 轮 / v0.6.13；第 21 轮扩展双键 + 工坊 ID）。
    ///
    /// 身份键设计（第 21 轮用户定调）：
    ///   - **主键 = PackageId**（About.xml 的 作者.模组名，引擎统一小写）——守门/归属用它，隐藏内部键；
    ///   - **副键 = 创意工坊 ID**（PublishedFileId）——随条目持久化，网页展示用它（玩家可定位订阅页）。
    ///     mod 卸载后 PackageId 查不到名字，但工坊 ID 已落盘，玩家照样找得回。
    ///   - **_steam 后缀防御**：同一 mod 本地副本↔工坊副本切换时引擎会给 PackageId 追加/剥掉
    ///     "_steam"（ModMetaData.SteamModPostfix，重复订阅撞名场景）。守门集同时收录带/不带后缀
    ///     两种形态，条目的旧键形态无论哪种都命中——防「换个安装来源老知识被误隔离」。
    ///
    /// 性能纪律（用户定调：主要防性能尖啸）：
    ///   - mod 表只在读档时枚举一次缓存——运行中 mod 列表不可能变（改列表须回主菜单重载）；
    ///   - 注入唯一守门点 PrepareCandidates：一次 HashSet.Contains（未命中再试剥后缀一次），
    ///     零分配零反射，150 条上限下开销可忽略；
    ///   - 任何异常 → fail-open 全放行（守门只省提示词长度，绝不因它卡死/丢知识）。
    /// </summary>
    internal static class ModGate
    {
        private static HashSet<string> _active;   // 激活 packageId（忽略大小写，含 _steam 双形态）；"core" 恒在场
        private static Dictionary<string, string> _names;     // packageId → 人可读 mod 名（快照展示）
        private static Dictionary<string, string> _workshop;  // packageId → 工坊 ID 字符串（条目副键来源）
        private static bool _refreshed;

        /// <summary>
        /// 枚举当前会话实际加载的 mod 并缓存。只在读档钩子（WorldComp ExposeData 的
        /// LoadingVars）调用——每次读档一次，绝不在热路径调用。
        /// </summary>
        public static void Refresh()
        {
            try
            {
                HashSet<string> set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                Dictionary<string, string> names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                Dictionary<string, string> ws = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (ModContentPack m in LoadedModManager.RunningMods)
                {
                    string pid = m.PackageId;
                    if (string.IsNullOrEmpty(pid)) continue;
                    set.Add(pid);
                    // _steam 双形态收录：本地↔工坊副本切换后旧条目键仍命中（见类注释）。
                    // 引擎的 TryGetPackageIdWithoutExtraSteamPostfix 在 1.7 已移除——
                    // 后缀是常量 "_steam"（ModMetaData.SteamModPostfix，1.6/1.7 同值），手工剥/补等价。
                    if (pid.EndsWith("_steam", StringComparison.OrdinalIgnoreCase))
                        set.Add(pid.Substring(0, pid.Length - 6));
                    else
                        set.Add(pid + "_steam");
                    string name = null;
                    try { name = m.Name; } catch { }
                    if (!string.IsNullOrEmpty(name)) names[pid] = name;
                    string wid = WorkshopIdOfPack(m);
                    if (wid != null) ws[pid] = wid;
                }
                set.Add("core");                    // 原版条目恒放行（Core 的 packageId 是 ludeon.rimworld，"core" 是本 mod 的内部约定值）
                _active = set;
                _names = names;
                _workshop = ws;
                _refreshed = true;
            }
            catch
            {
                _active = null;
                _names = null;
                _workshop = null;
                _refreshed = false;                 // 下次 Allowed 直接放行（fail-open）
            }
        }

        /// <summary>
        /// 条目所属 mod 是否在场（热路径：一次 Contains，零分配；未命中且带 _steam 后缀时
        /// 剥后缀再试一次——Substring 仅发生在「键形态不匹配」的少数条目上，非常态零分配）。
        /// null/空 ModId（旧数据兜底）与未刷新态（主菜单/枚举失败）一律放行——宁多勿丢。
        /// </summary>
        public static bool Allowed(string modId)
        {
            if (string.IsNullOrEmpty(modId)) return true;
            if (!_refreshed) return true;
            if (_active.Contains(modId)) return true;
            // 键形态防御：条目存的是带 _steam 的旧键而现会话装的是本地副本（或反之）
            if (modId.EndsWith("_steam", StringComparison.OrdinalIgnoreCase))
                return _active.Contains(modId.Substring(0, modId.Length - 6));
            return _active.Contains(modId + "_steam");
        }

        /// <summary>
        /// def 反查归属 mod（第 19 轮 P3）：Def.modContentPack.PackageId——加载器注册 def 时就
        /// 写好的字段，O(1) 读零分配，不用建 def→mod 字典。无主/异常 → null（调用方回退 core）。
        /// 只在事件登记时调用（低频），绝不在每帧路径。
        /// </summary>
        public static string PackageIdOfDef(Def d)
        {
            try
            {
                string p = d?.modContentPack?.PackageId;
                return string.IsNullOrEmpty(p) ? null : p;
            }
            catch { return null; }
        }

        /// <summary>packageId → 工坊 ID（缓存查表；不在场/无工坊来源返回 null）。低频调用（入库/落盘）。</summary>
        public static string WorkshopIdOf(string packageId)
        {
            if (string.IsNullOrEmpty(packageId) || _workshop == null) return null;
            string v;
            if (_workshop.TryGetValue(packageId, out v)) return v;
            // 键形态兜底（条目可能存了另一形态）
            if (packageId.EndsWith("_steam", StringComparison.OrdinalIgnoreCase)
                && _workshop.TryGetValue(packageId.Substring(0, packageId.Length - 6), out v)) return v;
            return null;
        }

        /// <summary>packageId → 人可读 mod 名（快照展示；不在场返回 null，前端回退显示 packageId）。</summary>
        public static string NameOf(string packageId)
        {
            if (string.IsNullOrEmpty(packageId) || _names == null) return null;
            string v;
            if (_names.TryGetValue(packageId, out v)) return v;
            if (packageId.EndsWith("_steam", StringComparison.OrdinalIgnoreCase)
                && _names.TryGetValue(packageId.Substring(0, packageId.Length - 6), out v)) return v;
            return null;
        }

        /// <summary>
        /// ModContentPack → 工坊 ID 字符串。非工坊来源（本地/资料片）返回 null。读档枚举期一次性调用。
        /// 1.6：GetPublishedFileId 在 ModContentPack 上；1.7：挪到了 ModMetaData（m.ModMetaData）。
        /// 反射按两级候选探测（读档一次，不在热路径），字段 m_PublishedFileId 双版本同名（ulong）。
        /// </summary>
        private static string WorkshopIdOfPack(ModContentPack m)
        {
            try
            {
                object holder = m;
                var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
                var meth = m.GetType().GetMethod("GetPublishedFileId", flags);
                if (meth == null)
                {
                    // 1.7：方法在 ModMetaData 上
                    var metaProp = m.GetType().GetProperty("ModMetaData", flags);
                    holder = metaProp != null ? metaProp.GetValue(m, null) : null;
                    if (holder == null) return null;
                    meth = holder.GetType().GetMethod("GetPublishedFileId", flags);
                    if (meth == null) return null;
                }
                object pfid = meth.Invoke(holder, null);
                if (pfid == null) return null;
                var f = pfid.GetType().GetField("m_PublishedFileId", flags);
                if (f == null) return null;
                ulong id = (ulong)f.GetValue(pfid);
                return id == 0 ? null : id.ToString();   // Invalid=0（非工坊来源）
            }
            catch { return null; }
        }
    }
}