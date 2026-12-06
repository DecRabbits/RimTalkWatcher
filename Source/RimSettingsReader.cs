using System;
using System.Reflection;
using Verse;

namespace RimTalkWatcher
{
    public static class RimSettingsReader
    {
        public static string ApiKey { get; private set; }
        public static string BaseUrl { get; private set; }
        public static string Model { get; private set; }  // 有效模型名（已按 RimTalk GetEffectiveModelName 合成）
        public static string SelectedModelRaw { get; private set; }  // 诊断用原始值
        public static string CustomModelNameRaw { get; private set; }
        public static string Provider { get; private set; }
        public static string CustomRequestJson { get; private set; }
        public static string PlayerName { get; private set; }
        public static bool HasValidConfig { get; private set; }

        // ── 自定义 API 覆盖（v0.6.7）──
        public static bool CustomApiActive { get; private set; }
        public static string OverrideRaw { get; private set; }  // 覆盖前的 RimTalk 原值（诊断导出用）

        // ── v0.6.36：AI 来源展示 + 自动继承 RimTalk 设置变更 ──
        /// <summary>当前生效 AI 来源一句话（Provider / 模型；未配置=未配置）。随每次 Refresh 更新。</summary>
        public static string Summary { get; private set; }
        private static string _lastSig;             // 上次对账签名（provider|model|baseUrl）
        private static int _lastCheckMs = int.MinValue;
        private static bool _pollBroken;            // RimTalk 缺失/解析异常 → 停止轮询（手动 Refresh 仍可用）

        /// <summary>强制下一次 CheckStale 立即对账（RimTalk.WriteSettings 钩子调用）。</summary>
        public static void Invalidate()
        {
            _lastSig = null;
            _lastCheckMs = int.MinValue;
        }

        /// <summary>
        /// 墙钟 5 秒对账（Root.Update postfix 调，暂停态也活）：签名=GetActiveConfig 的
        /// Provider/有效模型/BaseUrl——与 RimTalk 自身 WriteSettings 的变更检测同口径。
        /// 变了才 Refresh（几条反射字段读，零热路径压力）。RimTalk 一键切换 Player2 卡片、
        /// 云配置轮换、改 key 都会体现在签名上 → 游戏内状态行与网页 AI 来源即时跟随。
        /// </summary>
        public static void CheckStale()
        {
            if (_pollBroken) return;
            int now = Environment.TickCount;
            if (_lastCheckMs != int.MinValue && now - _lastCheckMs < 5000) return;
            _lastCheckMs = now;
            try
            {
                string sig = BuildSig();
                if (_lastSig != null && sig != _lastSig) Refresh(); // 变更 → 立即继承
                _lastSig = sig;
            }
            catch { _pollBroken = true; }
        }

        private static string BuildSig()
        {
            object settings = GetSettingsInstance();
            if (settings == null) { _pollBroken = true; return ""; }
            object config = GetActiveConfig(settings);
            if (config == null) return "none";
            Type t = config.GetType();
            string provider = ReadFieldStr(t, config, "Provider");
            string baseUrl = ReadFieldStr(t, config, "BaseUrl");
            return provider + "|" + EffectiveModelName(t, config) + "|" + baseUrl;
        }

        private static object GetSettingsInstance()
        {
            Type t = GenTypes.GetTypeInAnyAssembly("RimTalk.Settings");
            if (t == null) return null;
            MethodInfo get = t.GetMethod("Get", BindingFlags.Public | BindingFlags.Static);
            if (get == null) return null;
            return get.Invoke(null, null);
        }

        private static object GetActiveConfig(object settingsInstance)
        {
            MethodInfo m = settingsInstance.GetType().GetMethod("GetActiveConfig",
                BindingFlags.Public | BindingFlags.Instance);
            return m != null ? m.Invoke(settingsInstance, null) : null;
        }

        private static string ReadFieldStr(Type t, object o, string name)
        {
            FieldInfo f = t.GetField(name, BindingFlags.Public | BindingFlags.Instance);
            object v = f != null ? f.GetValue(o) : null;
            return v != null ? v.ToString() : "";
        }

        /// <summary>有效模型名（与 ReadApiConfig 同口径：Local→CustomModelName；"Custom"→CustomModelName；否则 SelectedModel）。</summary>
        private static string EffectiveModelName(Type t, object config)
        {
            string sel = ReadFieldStr(t, config, "SelectedModel");
            if (ReadFieldStr(t, config, "Provider") == "Local" || sel == "Custom")
                return ReadFieldStr(t, config, "CustomModelName");
            return sel;
        }

        public static void Refresh()
        {
            ApiKey = "";
            BaseUrl = "";
            Model = "";
            SelectedModelRaw = "";
            CustomModelNameRaw = "";
            Provider = "";
            CustomRequestJson = "";
            PlayerName = "";
            HasValidConfig = false;
            CustomApiActive = false;
            OverrideRaw = null;
            Summary = "";

            try
            {
                // 1. Find RimTalk.Settings (the Mod class)
                Type settingsModType = GenTypes.GetTypeInAnyAssembly("RimTalk.Settings");
                if (settingsModType == null)
                {
                    Log.Warning("[RimTalkWatcher] RimTalk.Settings not found");
                    return;
                }

                // 2. Call Settings.Get() to get RimTalkSettings instance
                object settingsInstance = GetSettingsInstance();
                if (settingsInstance == null)
                {
                    Log.Warning("[RimTalkWatcher] RimTalk.Settings.Get() not found");
                    return;
                }

                Type rtSettingsType = settingsInstance.GetType();

                // 3. v0.6.5：统一走 GetActiveConfig()——反编译核实它对简单模式也会合成正确的
                //    Provider/SelectedModel（含 IsUsingFallbackModel 的 fallback 模型与
                //    SimpleProvider==Player2 分支），旧版"简单模式硬编码默认值"会发退役模型。
                object configObj = null;
                try { configObj = GetActiveConfig(settingsInstance); }
                catch { configObj = null; }

                if (configObj != null)
                {
                    ReadApiConfig(configObj);
                }
                else
                {
                    // 旧版兜底：GetActiveConfig 不可用时按 UseSimpleConfig 分流
                    PropertyInfo useSimpleProp = rtSettingsType.GetProperty("UseSimpleConfig",
                        BindingFlags.Public | BindingFlags.Instance);
                    bool useSimple = true;
                    if (useSimpleProp != null)
                        useSimple = (bool)useSimpleProp.GetValue(settingsInstance, null);
                    else
                    {
                        FieldInfo useSimpleField = rtSettingsType.GetField("UseSimpleConfig",
                            BindingFlags.Public | BindingFlags.Instance);
                        if (useSimpleField != null)
                            useSimple = (bool)useSimpleField.GetValue(settingsInstance);
                    }

                    if (useSimple)
                    {
                        FieldInfo apiKeyField = rtSettingsType.GetField("SimpleApiKey",
                            BindingFlags.Public | BindingFlags.Instance);
                        if (apiKeyField != null)
                        {
                            object val = apiKeyField.GetValue(settingsInstance);
                            if (val != null) ApiKey = val.ToString();
                        }
                        // 兜底默认对齐 RimTalk 当前行（反编译 AIProviderRegistry/GetActiveConfig）
                        if (string.IsNullOrEmpty(Model))
                            Model = "gemma-4-26b-a4b-it";
                        if (string.IsNullOrEmpty(Provider))
                            Provider = "Google";
                    }
                    else
                    {
                        Log.Warning("[RimTalkWatcher] RimTalkSettings.GetActiveConfig() not found");
                        return;
                    }
                }

                // 4. Player identity name (RimTalk Settings.PlayerName → Cache.GetPlayer)
                FieldInfo playerNameField = rtSettingsType.GetField("PlayerName",
                    BindingFlags.Public | BindingFlags.Instance);
                if (playerNameField != null)
                {
                    object val = playerNameField.GetValue(settingsInstance);
                    if (val != null) PlayerName = val.ToString();
                }
                if (string.IsNullOrEmpty(PlayerName)) PlayerName = "Player";

                // 4.5 v0.6.7：自定义 API 直连覆盖（用户本地 Player2 / Ollama / LM Studio / 中转站）
                ApplyCustomApiOverride();

                // 5. Validate：key 必需（Local/覆盖模式留空=无鉴权直连，由 AICaller 判定）；模型名必须有效
                bool keyOk = !string.IsNullOrEmpty(ApiKey) || Provider == "Local";
                HasValidConfig = keyOk
                    && !string.IsNullOrEmpty(Model)
                    && Model != "(choose model)";

                // v0.6.36：AI 来源一句话（游戏内设置行 + 网页快照 ai 字段共用）
                Summary = HasValidConfig
                    ? Provider + " / " + Model
                    : "未配置（在 RimTalk 设置里选好 AI 后自动继承）";

                // 日志静默：仅调试模式输出，避免「白字循环刷新」
                if (RimTalkWatcherMod.Instance != null && RimTalkWatcherMod.Instance.Settings.debugMode)
                    Log.Message("[RimTalkWatcher] Config: " + (HasValidConfig ? "OK" : "NO KEY")
                        + " | " + Provider + " / " + Model);
            }
            catch (Exception ex)
            {
                Log.Warning("[RimTalkWatcher] Config read failed: " + ex.Message);
            }
        }

        /// <summary>自定义 API 直连覆盖（v0.6.7）：开启且端点非空时，端点/密钥/模型覆盖 RimTalk 配置。
        /// 密钥留空 → Provider=Local（无鉴权直连，AICaller 对 Local 免 key）；模型留空 → 沿用 RimTalk 模型名。</summary>
        private static void ApplyCustomApiOverride()
        {
            var s = RimTalkWatcherMod.Instance?.Settings;
            if (s == null || !s.useCustomApi) return;
            string endpoint = s.customApiEndpoint != null ? s.customApiEndpoint.Trim() : "";
            if (string.IsNullOrEmpty(endpoint)) return;

            OverrideRaw = "RimTalk 原值: provider=" + Provider + " / model=" + Model
                + " / baseUrl=" + (string.IsNullOrEmpty(BaseUrl) ? "(空)" : BaseUrl);

            BaseUrl = endpoint;
            ApiKey = s.CustomApiKeyGet(); // 存储态是 DPAPI 密文，取解密后的明文（空=无鉴权 Local）
            Provider = string.IsNullOrEmpty(ApiKey) ? "Local" : "Custom";
            if (!string.IsNullOrWhiteSpace(s.customApiModel))
                Model = s.customApiModel.Trim();
            CustomApiActive = true;
        }

        /// <summary>从 ApiConfig 读取字段并合成有效模型名（逐字复刻 RimTalk GetEffectiveModelName：
        /// Local → CustomModelName；SelectedModel=="Custom" → CustomModelName；否则 SelectedModel）。</summary>
        private static void ReadApiConfig(object configObj)
        {
            Type configType = configObj.GetType();

            FieldInfo f = configType.GetField("ApiKey", BindingFlags.Public | BindingFlags.Instance);
            if (f?.GetValue(configObj) != null) ApiKey = f.GetValue(configObj).ToString();

            f = configType.GetField("BaseUrl", BindingFlags.Public | BindingFlags.Instance);
            if (f?.GetValue(configObj) != null) BaseUrl = f.GetValue(configObj).ToString();

            f = configType.GetField("SelectedModel", BindingFlags.Public | BindingFlags.Instance);
            if (f?.GetValue(configObj) != null) SelectedModelRaw = f.GetValue(configObj).ToString();

            f = configType.GetField("CustomModelName", BindingFlags.Public | BindingFlags.Instance);
            if (f?.GetValue(configObj) != null) CustomModelNameRaw = f.GetValue(configObj).ToString();

            f = configType.GetField("Provider", BindingFlags.Public | BindingFlags.Instance);
            if (f?.GetValue(configObj) != null) Provider = f.GetValue(configObj).ToString();

            f = configType.GetField("CustomRequestJson", BindingFlags.Public | BindingFlags.Instance);
            if (f?.GetValue(configObj) != null) CustomRequestJson = f.GetValue(configObj).ToString();

            // 有效模型名合成（审查 A：旧版只发 SelectedModel，Custom 用户会发出字面量 "Custom"）
            if (Provider == "Local")
                Model = CustomModelNameRaw ?? "";
            else if (SelectedModelRaw == "Custom")
                Model = CustomModelNameRaw ?? "";
            else
                Model = SelectedModelRaw;
        }
    }
}
