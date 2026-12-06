using System;
using System.Reflection;
using Verse;

namespace RimTalkWatcher
{
    /// <summary>
    /// 世界身份（第 16 轮）——「存档/世界」判定的**单一事实源**。
    ///
    /// 用户定调的客观语义：
    ///   · **同一存档内部的多张地图**（主基地、分基地、临时远征图、口袋空间…）都属同一个世界。
    ///     以**主世界**（Find.World / WorldInfo）为准；换家、放弃旧家、迁到新图都不换身份。
    ///     → 身份只看 WorldInfo，**绝不看 Find.CurrentMap / Map.uniqueID**（那是地图级，会随换家变）。
    ///   · **不同存档不论怎么撞名，都是别的世界别的存档**。
    ///     → 名字只是标签，必须叠加世界生成身份分量。
    ///
    /// 键的构成（与第 15 轮侧车键**逐字符一致**，本轮零迁移）：
    ///   FNV-1a32(世界名 + "|" + seedString)
    ///   · seedString = WorldInfo.seedString（世界生成种子字符串，1.6/1.7 公开字段，随存档持久化，
    ///     同世界重开/改名档不变）；不可读时退回纯名字键（旧行为，不炸）。
    ///   · 为什么不用 persistentRandomValue：实测本机 332 个存档，
    ///     「残酷的天市右垣七|海洋」与「残酷的北冕座|海洋」两个不同世界 prv 完全相同
    ///     （1496980083）——它是 Rand.Int 派生、会撞值，不能单独作身份。
    ///     名字+种子双分量能正确把这两个世界分成两桶。
    ///   · 为什么不用 string.GetHashCode：.NET Core（1.7/net10）起每进程随机化，
    ///     跨进程文件名会漂移。FNV-1a 无随机化，1.6/1.7、跨进程、跨机器一致。
    ///
    /// 三处调用点统一到本文件：侧车路径（ColonyKnowledge）、右上角锚点键（RefreshAnchor）、
    /// 回溯判定的世界身份 int（GetWorldSeed）——此前三者各算一套，粒度不一致。
    /// </summary>
    internal static class WorldIdentity
    {
        /// <summary>世界名（主世界 WorldInfo.name）；不可读返回 null。</summary>
        internal static string Name
        {
            get
            {
                try
                {
                    RimWorld.Planet.World w = Find.World;
                    if (w != null && w.info != null && !string.IsNullOrEmpty(w.info.name))
                        return w.info.name;
                }
                catch { }
                return null;
            }
        }

        /// <summary>
        /// 世界生成种子字符串（WorldInfo.seedString）。反射读取以兼容 Waylith 改名；
        /// 默认占位值 "SeedError" 视为不可读。不可读返回 null → 键退回纯名字。
        /// </summary>
        internal static string SeedString
        {
            get
            {
                try
                {
                    RimWorld.Planet.World w = Find.World;
                    if (w == null || w.info == null) return null;
                    FieldInfo f = w.info.GetType().GetField("seedString",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (f != null && f.FieldType == typeof(string))
                    {
                        string v = f.GetValue(w.info) as string;
                        if (!string.IsNullOrEmpty(v) && v != "SeedError") return v;
                    }
                }
                catch { }
                return null;
            }
        }

        /// <summary>
        /// 当前世界的稳定键（8 位十六进制）。侧车文件名、锚点 tooltip 共用同一个值。
        /// 无世界（主菜单）返回 "default"——与第 15 轮侧车行为一致。
        /// </summary>
        internal static string CurrentKey
        {
            get
            {
                try
                {
                    string n = Name;
                    if (string.IsNullOrEmpty(n)) return "default";
                    return KeyOf(n, SeedString);
                }
                catch { return "default"; }
            }
        }

        /// <summary>由名字+种子组装键（种子为空则纯名字）。迁移逻辑与单测复用。</summary>
        internal static string KeyOf(string worldName, string seed)
        {
            if (string.IsNullOrEmpty(worldName)) return "default";
            return string.IsNullOrEmpty(seed)
                ? StableHash(worldName)
                : StableHash(worldName + "|" + seed);
        }

        /// <summary>
        /// 世界身份 int（回溯前后对比用）。取键的 FNV-1a 32 位有符号视图——
        /// 与 CurrentKey 同源，保证「侧车分桶」与「另一条时间线判定」粒度一致。
        /// 无世界返回 -1（调用方以 &gt;=0 判定有效）。
        /// </summary>
        internal static int CurrentIntId
        {
            get
            {
                try
                {
                    string n = Name;
                    if (string.IsNullOrEmpty(n)) return -1;
                    string s = SeedString;
                    return Fnv1a(string.IsNullOrEmpty(s) ? n : n + "|" + s);
                }
                catch { return -1; }
            }
        }

        /// <summary>当前存档已加载的地图数（展示用；失败 0）。不参与身份判定。</summary>
        internal static int MapCount
        {
            get { try { return Find.Maps != null ? Find.Maps.Count : 0; } catch { return 0; } }
        }

        /// <summary>当前地图名（MapParent.LabelCap，如殖民地自定义名；失败返回 null）。
        /// **仅展示用**——换家/切图会变，绝不用作身份。</summary>
        internal static string CurrentMapLabel
        {
            get
            {
                try
                {
                    Map m = Find.CurrentMap;
                    if (m != null && m.info != null && m.info.parent != null)
                    {
                        string s = m.info.parent.LabelCap;
                        if (!string.IsNullOrEmpty(s)) return s;
                    }
                }
                catch { }
                return null;
            }
        }

        /// <summary>FNV-1a 32 位（无随机化，跨进程/跨版本稳定）。</summary>
        private static int Fnv1a(string s)
        {
            unchecked
            {
                uint h = 2166136261u;
                for (int i = 0; i < s.Length; i++) { h ^= s[i]; h *= 16777619u; }
                return (int)h;
            }
        }

        /// <summary>键的十六进制串形式（8 位小写，与既有侧车文件名格式一致）。</summary>
        internal static string StableHash(string s)
        {
            return Fnv1a(s).ToString("x8");
        }
    }
}
