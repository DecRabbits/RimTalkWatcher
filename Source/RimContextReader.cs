using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using RimWorld;
using Verse;

namespace RimTalkWatcher
{
    /// <summary>
    /// 反射读取 RimTalk 的 ContextBuilder 上下文系统 + ApiHistory 聊天历史。
    /// 模式同 RimSettingsReader：一次 Refresh 缓存句柄，后续调用 Invoke 无类型查找开销。
    /// </summary>
    public static class RimContextReader
    {
        // ── 按 RimTalk 用户开关暴露的维度启用状态 ──
        public static bool IncludeMood;
        public static bool IncludeRelations;
        public static bool IncludeThoughts;
        public static bool IncludeHealth;
        public static bool IncludeTraits;
        public static bool IncludeSkills;
        public static bool IncludeEquipment;
        public static bool IncludeIdeology;
        public static bool IncludeBackstory;
        public static bool IncludeRace;
        public static bool IncludeNotableGenes;
        public static bool IncludePrisonerSlaveStatus;
        public static bool IncludeTime;
        public static bool IncludeDate;
        public static bool IncludeSeason;
        public static bool IncludeWeather;
        public static bool IncludeLocationAndTemperature;
        public static bool IncludeTerrain;
        public static bool IncludeBeauty;
        public static bool IncludeCleanliness;
        public static bool IncludeSurroundings;
        public static bool IncludeWealth;

        /// <summary>反射全部就绪 = true，否则降级（退回简单上下文）。</summary>
        public static bool HasValidConfig;

        // ── 反射句柄缓存（Refresh 时填充，后续直接 Invoke） ──
        private static Type _contextSettingsType;
        private static object _contextSettingsInstance;
        private static Type _contextBuilderType;
        private static Type _apiHistoryType;
        private static Type _apiLogType;
        private static object _infoLevelShort;

        /// <summary>缓存的 ContextBuilder.GetXxxContext 方法句柄。</summary>
        private static Dictionary<string, MethodInfo> _contextMethods;

        /// <summary>缓存的 ApiLog 属性句柄（Name / Response）。</summary>
        private static PropertyInfo _apiLogNameProp;
        private static PropertyInfo _apiLogResponseProp;
        private static MethodInfo _apiHistoryGetAllMethod;

        /// <summary>
        /// 构造函数/WorldComp 启动时调一次，反射查找 RimTalk 类型并缓存句柄。
        /// 全部 try-catch，失败仅日志降级。
        /// </summary>
        public static void Refresh()
        {
            // 复位
            IncludeMood = false;
            IncludeRelations = false;
            IncludeThoughts = false;
            IncludeHealth = false;
            IncludeTraits = false;
            IncludeSkills = false;
            IncludeEquipment = false;
            IncludeIdeology = false;
            IncludeBackstory = false;
            IncludeRace = false;
            IncludeNotableGenes = false;
            IncludePrisonerSlaveStatus = false;
            IncludeTime = false;
            IncludeDate = false;
            IncludeSeason = false;
            IncludeWeather = false;
            IncludeLocationAndTemperature = false;
            IncludeTerrain = false;
            IncludeBeauty = false;
            IncludeCleanliness = false;
            IncludeSurroundings = false;
            IncludeWealth = false;
            HasValidConfig = false;
            _contextSettingsInstance = null;
            _contextMethods = null;
            _apiLogNameProp = null;
            _apiLogResponseProp = null;
            _apiHistoryGetAllMethod = null;

            try
            {
                // 1. RimTalk.Settings.Get() → RimTalkSettings → .Context → ContextSettings
                Type settingsModType = GenTypes.GetTypeInAnyAssembly("RimTalk.Settings");
                if (settingsModType == null)
                {
                    if (RimTalkWatcherMod.Instance != null && RimTalkWatcherMod.Instance.Settings.debugMode)
                        Log.Message("[RimTalkWatcher] RimTalk.Settings not found (context reader disabled)");
                    return;
                }

                MethodInfo getMethod = settingsModType.GetMethod("Get",
                    BindingFlags.Public | BindingFlags.Static);
                if (getMethod == null) return;

                object settingsInstance = getMethod.Invoke(null, null);
                if (settingsInstance == null) return;

                Type rtSettingsType = settingsInstance.GetType();

                PropertyInfo contextProp = rtSettingsType.GetProperty("Context",
                    BindingFlags.Public | BindingFlags.Instance);
                if (contextProp == null)
                {
                    FieldInfo contextField = rtSettingsType.GetField("Context",
                        BindingFlags.Public | BindingFlags.Instance);
                    if (contextField == null) return;
                    _contextSettingsInstance = contextField.GetValue(settingsInstance);
                }
                else
                {
                    _contextSettingsInstance = contextProp.GetValue(settingsInstance, null);
                }

                if (_contextSettingsInstance == null) return;
                _contextSettingsType = _contextSettingsInstance.GetType();

                // 2. 读取所有 IncludeXxx 开关
                ReadToggle("IncludeMood", ref IncludeMood);
                ReadToggle("IncludeRelations", ref IncludeRelations);
                ReadToggle("IncludeThoughts", ref IncludeThoughts);
                ReadToggle("IncludeHealth", ref IncludeHealth);
                ReadToggle("IncludeTraits", ref IncludeTraits);
                ReadToggle("IncludeSkills", ref IncludeSkills);
                ReadToggle("IncludeEquipment", ref IncludeEquipment);
                ReadToggle("IncludeIdeology", ref IncludeIdeology);
                ReadToggle("IncludeBackstory", ref IncludeBackstory);
                ReadToggle("IncludeRace", ref IncludeRace);
                ReadToggle("IncludeNotableGenes", ref IncludeNotableGenes);
                ReadToggle("IncludePrisonerSlaveStatus", ref IncludePrisonerSlaveStatus);
                ReadToggle("IncludeTime", ref IncludeTime);
                ReadToggle("IncludeDate", ref IncludeDate);
                ReadToggle("IncludeSeason", ref IncludeSeason);
                ReadToggle("IncludeWeather", ref IncludeWeather);
                ReadToggle("IncludeLocationAndTemperature", ref IncludeLocationAndTemperature);
                ReadToggle("IncludeTerrain", ref IncludeTerrain);
                ReadToggle("IncludeBeauty", ref IncludeBeauty);
                ReadToggle("IncludeCleanliness", ref IncludeCleanliness);
                ReadToggle("IncludeSurroundings", ref IncludeSurroundings);
                ReadToggle("IncludeWealth", ref IncludeWealth);

                // 3. ContextBuilder 类型 + 方法句柄
                _contextBuilderType = GenTypes.GetTypeInAnyAssembly("RimTalk.Service.ContextBuilder");
                if (_contextBuilderType == null) return;

                // 找 InfoLevel 枚举（nested type in PromptService）
                Type promptServiceType = GenTypes.GetTypeInAnyAssembly("RimTalk.Service.PromptService");
                if (promptServiceType != null)
                {
                    Type[] nestedTypes = promptServiceType.GetNestedTypes(
                        BindingFlags.Public | BindingFlags.NonPublic);
                    foreach (Type nt in nestedTypes)
                    {
                        if (nt.Name == "InfoLevel" || nt.Name.Contains("InfoLevel"))
                        {
                            _infoLevelShort = Enum.Parse(nt, "Short");
                            break;
                        }
                    }
                }

                // 如果 PromptService 没找到，直接试着找 InfoLevel 为独立类型
                if (_infoLevelShort == null)
                {
                    Type infoLevelType = GenTypes.GetTypeInAnyAssembly(
                        "RimTalk.Service.PromptService+InfoLevel");
                    if (infoLevelType != null)
                        _infoLevelShort = Enum.Parse(infoLevelType, "Short");
                }

                // 缓存上下文方法
                _contextMethods = new Dictionary<string, MethodInfo>();
                string[] methodNames = new string[]
                {
                    "GetMoodContext", "GetRelationsContext", "GetThoughtsContext",
                    "GetHealthContext", "GetTraitsContext", "GetSkillsContext",
                    "GetEquipmentContext", "GetIdeologyContext", "GetBackstoryContext",
                    "GetRaceContext", "GetNotableGenesContext", "GetPrisonerSlaveContext"
                };
                foreach (string name in methodNames)
                {
                    MethodInfo mi = _contextBuilderType.GetMethod(name,
                        BindingFlags.Public | BindingFlags.Static);
                    if (mi != null)
                        _contextMethods[name] = mi;
                }

                // 4. ApiHistory 历史记录
                _apiHistoryType = GenTypes.GetTypeInAnyAssembly("RimTalk.Data.ApiHistory");
                if (_apiHistoryType != null)
                {
                    _apiHistoryGetAllMethod = _apiHistoryType.GetMethod("GetAll",
                        BindingFlags.Public | BindingFlags.Static);

                    // ApiLog 属性（找 ReturnType 的 Name/Response）
                    if (_apiHistoryGetAllMethod != null)
                    {
                        Type returnType = _apiHistoryGetAllMethod.ReturnType;
                        if (returnType != null && returnType.IsGenericType)
                        {
                            Type[] genericArgs = returnType.GetGenericArguments();
                            if (genericArgs.Length > 0)
                                _apiLogType = genericArgs[0];
                        }
                        if (_apiLogType == null)
                            _apiLogType = GenTypes.GetTypeInAnyAssembly("RimTalk.Data.ApiLog");

                        if (_apiLogType != null)
                        {
                            _apiLogNameProp = _apiLogType.GetProperty("Name",
                                BindingFlags.Public | BindingFlags.Instance);
                            _apiLogResponseProp = _apiLogType.GetProperty("Response",
                                BindingFlags.Public | BindingFlags.Instance);
                        }
                    }
                }

                HasValidConfig = true;

                if (RimTalkWatcherMod.Instance != null && RimTalkWatcherMod.Instance.Settings.debugMode)
                    Log.Message("[RimTalkWatcher] Context reader ready (" + _contextMethods.Count + " methods)");
            }
            catch (Exception ex)
            {
                Log.Warning("[RimTalkWatcher] Context reader init failed: " + ex.Message);
            }
        }

        /// <summary>根据 RimTalk 用户开关构建一个小人的上下文摘要。</summary>
        public static string GetPawnContext(Pawn pawn)
        {
            if (!HasValidConfig || _contextMethods == null || _contextMethods.Count == 0 || pawn == null)
                return null;

            StringBuilder sb = new StringBuilder();
            sb.Append("[" + pawn.LabelShort + "]");

            string nameLine = "：" + (pawn.story != null ? pawn.story.TitleShortCap : "");
            if (!string.IsNullOrEmpty(nameLine))
                sb.Append(nameLine);

            // 自补：正在做的事（RimTalk ContextBuilder 无 Job 方法——反射外补）
            // 重要修正：CurJobDef 在「走路/赶往」阶段即指向目标工作——走路时报「正赶往」，静止才报「正在做」
            try
            {
                if (pawn.pather != null && pawn.pather.Moving)
                {
                    if (pawn.CurJobDef != null)
                        sb.Append("\n  正在做：正赶往" + pawn.CurJobDef.label);
                    else
                        sb.Append("\n  正在做：正赶往某处");
                }
                else if (pawn.CurJobDef != null)
                {
                    sb.Append("\n  正在做：" + pawn.CurJobDef.label);
                }
                else
                {
                    sb.Append("\n  正在做：空闲");
                }
            }
            catch { }

            // 自补：种族（RimTalk GetRaceContext 只读 Xenotype，亚人/非人类 Xenotype 为 null → 感知不到）
            // 直接读 pawn.def（种族 ThingDef）：defName 稳定（Human/Milira/Kiota…），label 为本地化显示名
            try
            {
                if (pawn.def != null)
                {
                    string isHuman = (pawn.RaceProps != null && pawn.RaceProps.Humanlike) ? "（人类）" : "（非人亚人）";
                    sb.Append("\n  种族：" + pawn.def.defName + "：「" + pawn.def.label + "」" + isHuman);
                }
            }
            catch { }

            foreach (KeyValuePair<string, MethodInfo> kvp in _contextMethods)
            {
                try
                {
                    string result = (string)kvp.Value.Invoke(null,
                        new object[] { pawn, _infoLevelShort ?? 0 });
                    if (!string.IsNullOrEmpty(result))
                        sb.Append("\n  " + result);
                }
                catch
                {
                    // 某个维度失败不影响其他维度
                }
            }

            return sb.Length > 0 ? sb.ToString() : null;
        }

        /// <summary>
        /// 短档案（环境评论「瞥一眼某人」用）：一行 [名字（职称）：正在做X，心情Y]。
        /// 不触发 RimTalk 12 维反射——轻量、省 token，防刷屏盯人。
        /// </summary>
        public static string GetPawnContextShort(Pawn pawn)
        {
            if (pawn == null) return null;

            string line = "[" + pawn.LabelShort + "]";
            try
            {
                if (pawn.story != null && !string.IsNullOrEmpty(pawn.story.TitleShort))
                    line += "（" + pawn.story.TitleShort + "）";
            }
            catch { }

            // 正在做——重要修正：CurJobDef 在「走路/赶往」阶段就已指向目标工作
            // （Job 已分配 = 小人可能在路上，实际画面是走路）→ 报「正赶往」，静止才报「正在做」
            // pawn.pather.Moving 公开属性（反射验证：Verse.AI.Pawn_PathFollower）
            string job = "";
            try
            {
                if (pawn.pather != null && pawn.pather.Moving)
                {
                    // 走路中：目标是 CurJobDef 的工作（可能 null——闲逛走路）
                    if (pawn.CurJobDef != null)
                        job = "正赶往" + pawn.CurJobDef.label;
                    else
                        job = "正赶往某处";
                }
                else if (pawn.CurJobDef != null)
                    job = pawn.CurJobDef.label;
            }
            catch { }
            if (string.IsNullOrEmpty(job)) job = "杂事";

            // 心情一句话
            string mood = "";
            try
            {
                Need_Mood m = (pawn.needs != null) ? pawn.needs.mood : null;
                if (m == null) mood = "心情未知";
                else
                {
                    float lv = m.CurLevelPercentage;
                    if (lv < 0.3f) mood = "崩溃边缘";
                    else if (lv < 0.6f) mood = "心情不佳";
                    else if (lv > 0.85f) mood = "心情很好";
                    else mood = "心情平稳";
                }
            }
            catch { mood = "心情未知"; }

            line += "：正在做" + job + "，" + mood;

            // 性格（特质标签）——叙事者点评人物性格的事实依据
            try
            {
                string codexTraits = DirectorCodex.PawnTraitsLine(pawn);
                if (!string.IsNullOrEmpty(codexTraits)) line += "，性格 " + codexTraits;
            }
            catch { }
            return line;
        }

        /// <summary>
        /// 警报涉事角色档案（AlertTracker.BuildDetail 用）：
        /// 短档案（名字/职称/正在做/心情）+ 健康一行（倒地/流血/主要伤病）。
        /// 不走 RimTalk 12 维反射——警报评论低频但要快、要省 token；
        /// 健康是「谁的问题」的核心维度，直接读 hediff 自拼。
        /// </summary>
        public static string GetPawnAlertContext(Pawn pawn)
        {
            if (pawn == null) return null;
            string line = GetPawnContextShort(pawn);
            if (line == null) line = "[" + pawn.LabelShort + "]";

            try
            {
                Pawn_HealthTracker h = pawn.health;
                if (h != null)
                {
                    StringBuilder health = new StringBuilder();
                    if (h.Dead) health.Append("已死亡");
                    else if (h.Downed) health.Append("倒地不起");

                    // 流血：总失血速率 > 0 即在流血（BleedRateTotal，1.6/1.7 共有）
                    try
                    {
                        if (!h.Dead && h.hediffSet != null && h.hediffSet.BleedRateTotal > 0.01f)
                        {
                            if (health.Length > 0) health.Append("，");
                            health.Append("正在流血");
                        }
                    }
                    catch { }

                    // 主要伤病：取严重度最高的至多 3 条可见 hediff（带部位）
                    try
                    {
                        if (!h.Dead && h.hediffSet != null && h.hediffSet.hediffs != null)
                        {
                            List<Hediff> visible = new List<Hediff>();
                            for (int i = 0; i < h.hediffSet.hediffs.Count; i++)
                            {
                                Hediff hd = h.hediffSet.hediffs[i];
                                if (hd != null && hd.Visible && hd.def != null
                                    && hd.def.isBad) // 只报负面伤病/状态，跳过义体与增益
                                    visible.Add(hd);
                            }
                            visible.Sort((a, b) => b.Severity.CompareTo(a.Severity));
                            for (int i = 0; i < visible.Count && i < 3; i++)
                            {
                                Hediff hd = visible[i];
                                if (health.Length > 0) health.Append("，");
                                health.Append(hd.LabelCap);
                            }
                        }
                    }
                    catch { }

                    if (health.Length > 0) line += "\n  健康：" + health;
                    else if (!h.Dead) line += "\n  健康：无明显伤病";
                }
            }
            catch { }
            return line;
        }

        /// <summary>读取最近聊天历史（取最后 N 条）。token 专项：每条截断 120 字——
        /// RimTalk ApiHistory 的 Response 是小人对话全文，长度不可控，不截断会把
        /// 无界文本灌进每次评论请求（尤其历史里有长对话时）。</summary>
        public static string GetRecentHistory(int count)
        {
            if (_apiHistoryGetAllMethod == null || _apiLogNameProp == null)
                return null;

            const int MaxEntryChars = 120;

            try
            {
                object result = _apiHistoryGetAllMethod.Invoke(null, null);
                if (result == null) return null;

                IList list = result as IList;
                if (list == null || list.Count == 0) return null;

                StringBuilder sb = new StringBuilder();
                int start = Math.Max(0, list.Count - count);
                for (int i = start; i < list.Count; i++)
                {
                    object entry = list[i];
                    string name = _apiLogNameProp.GetValue(entry, null) as string ?? "";
                    string response = _apiLogResponseProp.GetValue(entry, null) as string ?? "";
                    if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(response))
                    {
                        if (response.Length > MaxEntryChars)
                            response = response.Substring(0, MaxEntryChars) + "…";
                        sb.AppendLine(name + ": " + response);
                    }
                }

                return sb.Length > 0 ? sb.ToString().TrimEnd() : null;
            }
            catch
            {
                return null;
            }
        }

        // ── 辅助 ──

        private static void ReadToggle(string propName, ref bool target)
        {
            if (_contextSettingsType == null || _contextSettingsInstance == null) return;
            PropertyInfo prop = _contextSettingsType.GetProperty(propName,
                BindingFlags.Public | BindingFlags.Instance);
            if (prop != null)
            {
                target = (bool)prop.GetValue(_contextSettingsInstance, null);
            }
            else
            {
                FieldInfo field = _contextSettingsType.GetField(propName,
                    BindingFlags.Public | BindingFlags.Instance);
                if (field != null)
                    target = (bool)field.GetValue(_contextSettingsInstance);
            }
        }
    }
}