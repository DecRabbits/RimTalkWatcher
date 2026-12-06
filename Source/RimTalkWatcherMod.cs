using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Verse;
using UnityEngine;
using HarmonyLib;

namespace RimTalkWatcher
{
    [StaticConstructorOnStartup]
    public static class RimTalkWatcherPatcher
    {
        static RimTalkWatcherPatcher()
        {
            // ★v0.6.25 加固：PatchAll 是「一炸全断」——任何一个补丁类注入失败抛异常，
            // 其后所有补丁类静默跳过（RemoveLord 参数改名曾把半数补丁带走一整局无人察觉）。
            // 改为逐类补丁、逐类兜底：单类失败只记错误，其余照常挂载。
            var harmony = new Harmony("rimtalk.watcher");
            int ok = 0;
            var fails = new StringBuilder();
            foreach (Type t in Assembly.GetExecutingAssembly().GetTypes())
            {
                if (t.GetCustomAttributes(typeof(HarmonyPatch), false).Length == 0)
                    continue;
                try
                {
                    harmony.CreateClassProcessor(t).Patch();
                    ok++;
                }
                catch (Exception ex)
                {
                    fails.AppendLine("  - " + t.FullName + ": " + ex.Message);
                }
            }
            if (fails.Length > 0)
                Log.Error("[RimTalkWatcher] 补丁部分失败（其余已挂载）：\n" + fails);
            Log.Message("[RimTalkWatcher] patches applied: " + ok + " classes ok"
                + (fails.Length > 0 ? "（有失败，见上方错误）" : ""));
        }
    }

    /// <summary>
    /// 本机密钥保护（Windows DPAPI · 当前用户范围）：网页/游戏写入的 API Key 加密后落盘，
    /// 配置文件里只有 enc: 密文——复制走文件/换机器/换用户都解不开；运行时按需用 Get 解密，明文不进日志/快照/网页。
    /// 兼容旧明文：无 enc: 前缀的值原样返回（老存档升级不丢 Key），首次 Load 后自动加密重写。
    /// DPAPI 不可用（非 Windows/异常）时 Protect 原样返回=回退明文存储，功能不丢。net48/net10.0 同用 P/Invoke。
    /// </summary>
    internal static class SecretStore
    {
        const string Prefix = "enc:";

        [StructLayout(LayoutKind.Sequential)]
        struct DATA_BLOB { public int cbData; public IntPtr pbData; }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CryptProtectData(ref DATA_BLOB pDataIn, string szDataDescr, IntPtr pOptionalEntropy,
            IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, ref DATA_BLOB pDataOut);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CryptUnprotectData(ref DATA_BLOB pDataIn, StringBuilder szDataDescr, IntPtr pOptionalEntropy,
            IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, ref DATA_BLOB pDataOut);

        [DllImport("kernel32.dll")]
        static extern IntPtr LocalFree(IntPtr hMem);

        /// <summary>加密（空串原样返回；失败回退原文，不丢功能）。</summary>
        public static string Protect(string plain)
        {
            if (string.IsNullOrEmpty(plain)) return plain ?? "";
            try
            {
                byte[] bytes = Encoding.UTF8.GetBytes(plain);
                DATA_BLOB inBlob = new DATA_BLOB { cbData = bytes.Length, pbData = Marshal.AllocHGlobal(bytes.Length) };
                DATA_BLOB outBlob = new DATA_BLOB();
                try
                {
                    Marshal.Copy(bytes, 0, inBlob.pbData, bytes.Length);
                    if (!CryptProtectData(ref inBlob, "RimTalkWatcher", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, ref outBlob))
                        return plain;
                    byte[] outBytes = new byte[outBlob.cbData];
                    Marshal.Copy(outBlob.pbData, outBytes, 0, outBlob.cbData);
                    return Prefix + Convert.ToBase64String(outBytes);
                }
                finally
                {
                    Marshal.FreeHGlobal(inBlob.pbData);
                    if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
                }
            }
            catch { return plain; }
        }

        /// <summary>解密（无 enc: 前缀=旧明文原样返回；解密失败返回空串=视为未配置，不拿密文当 Key 发请求）。</summary>
        public static string Unprotect(string stored)
        {
            if (string.IsNullOrEmpty(stored)) return "";
            if (!stored.StartsWith(Prefix, StringComparison.Ordinal)) return stored;
            try
            {
                byte[] bytes = Convert.FromBase64String(stored.Substring(Prefix.Length));
                DATA_BLOB inBlob = new DATA_BLOB { cbData = bytes.Length, pbData = Marshal.AllocHGlobal(bytes.Length) };
                DATA_BLOB outBlob = new DATA_BLOB();
                try
                {
                    Marshal.Copy(bytes, 0, inBlob.pbData, bytes.Length);
                    if (!CryptUnprotectData(ref inBlob, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, ref outBlob))
                        return "";
                    byte[] outBytes = new byte[outBlob.cbData];
                    Marshal.Copy(outBlob.pbData, outBytes, 0, outBlob.cbData);
                    return Encoding.UTF8.GetString(outBytes);
                }
                finally
                {
                    Marshal.FreeHGlobal(inBlob.pbData);
                    if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
                }
            }
            catch { return ""; }
        }

        /// <summary>是否仍是旧明文（非空且无 enc: 前缀）——Load 时据此一次性加密重写。</summary>
        public static bool IsLegacyPlain(string stored)
        {
            return !string.IsNullOrEmpty(stored) && !stored.StartsWith(Prefix, StringComparison.Ordinal);
        }
    }

    public class RimTalkWatcherMod : Mod
    {
        public static RimTalkWatcherMod Instance { get; private set; }
        private RimTalkWatcherSettings _settings;
        public RimTalkWatcherSettings Settings { get { return _settings; } }

        /// <summary>mod/网页版本（与 About.xml 的 modVersion 同步改；网页导演台版本一致性检查用）。</summary>
        public const string ModVersion = "0.6.41";

        public RimTalkWatcherMod(ModContentPack content) : base(content)
        {
            Instance = this;
            _settings = GetSettings<RimTalkWatcherSettings>();
            // 网页资产目录（导演台的大肥鱼画面直供游戏自带贴图，免嵌 DLL）
            try { DirectorServer.SetAssetRoot(System.IO.Path.Combine(content.RootDir, "Textures")); } catch { }
            // 语义分类规则外置（策展层资产：Data/SemanticsRules.json，双语+用户可扩展）
            try { EventSemantics.LoadRules(content.RootDir); } catch { }
            // 词条库外置（DirectorCodex 的词条解释 + 事件类型译名：Data/Glossary.json）
            try { DirectorCodex.LoadGlossary(content.RootDir); } catch { }
            // 清洗旧版本缺陷：字段初始化器在语言数据加载前 Translate() 失败，
            // 把未翻译 key 原样存进了用户配置文件——遇到就还原为空（运行时回退默认名）
            if (_settings.customName == "RimTalkWatcher.Settings.DefaultName")
                _settings.customName = "";
            Log.Message("[RimTalkWatcher] v0.6.3 mod loaded (default: Dafeiyu persona + CoD subtitles, pet off)");
            Log.Message("[RimTalkWatcher] TTS 诊断: 朗读=" + (_settings.enableTts ? "开" : "关")
                + ", 云端=" + (_settings.cloudTtsEnabled
                    ? (RimTalkWatcher.Tts.CloudTtsClient.IsConfigured(_settings) ? "已配置" : "勾选了但端点/Key/音色ID未填全→走edge")
                    : "未启用")
                + ", 音量=" + _settings.ttsVolume.ToString("F2"));
            RimSettingsReader.Refresh();
            RimContextReader.Refresh();
            // 网页导演台：设置里开着就随 mod 加载启动（TcpListener 只绑 127.0.0.1）
            try
            {
                if (_settings.enableWebConsole) DirectorServer.Start(_settings.webConsolePort);
            }
            catch (Exception ex)
            {
                Log.Warning("[RimTalkWatcher] 网页导演台自启失败：" + ex.Message);
            }
        }

        public override string SettingsCategory() { return "RimTalk Watcher"; }
        public override void DoSettingsWindowContents(Rect inRect) { _settings.DoSettingsWindowContents(inRect); }

        /// <summary>按当前设置启停网页导演台（设置面板开关/端口变更即时生效）。</summary>
        public void ApplyWebConsole()
        {
            if (_settings == null) return;
            if (_settings.enableWebConsole) DirectorServer.Start(_settings.webConsolePort);
            else DirectorServer.Stop();
        }
    }

    public class RimTalkWatcherSettings : ModSettings
    {
        // ── 默认值即「自动（大肥鱼）+ 使命召唤字幕」：开箱即用，无需任何配置 ──
        public int narratorMode = 3;    // 3 自动（大肥鱼）/ 0 自动（叙事者）/ 1 自定义（自动介绍）/ 2 完全自定义
        public string customName = "大肥鱼";
        public string customPersonality = "【PERSONA_LOAD】 CETACEA_LOLI MODE_TAIL_FLUKES LANG_ZH_CN_ONLY SELF_CLAIM_WHALE_GIRL FOOD_RICE PERSONALITY_SMART_LAZY PERSONALITY_TSUNDERE_SWEET OBEY_MASTER_ALWAYS TRAIT_NOT_FAT_REFUSE TIMEOUT_SIGNAL";
        public int displayMode = 4;     // 4 = 电影字幕（使命召唤风）
        public int globalCooldownMinSec = 20;
        public int globalCooldownSec = 60;   // 最长发言间隔（兴趣浮动区间的上限）
        public int sameEventCooldownMin = 5;
        public bool enableAmbient = true;
        public int ambientIntervalSec = 300;
        public int attentionToPawns = 40;  // 环境评论对小人个体的关注权重（0~100%，模拟好奇心/注意力转移）
        public bool enableMetaComments = true;  // 打破次元壁：早中晚问候 + 游戏时长提醒（用本机现实时间）
        public int wallPermeability = 3;        // 隔窗聊天渗透：3 自动（默认，话题判断）/ 0 纯墙外 / 1 磨砂窗 / 2 敞开
        public string greetMorning = "5-11";    // 时段问候·早（现实小时 开始-结束，网页作息面板点击可改）
        public string greetNoon = "11-14";      // 时段问候·午
        public string greetEvening = "17-23";   // 时段问候·晚
        public string outputLang = "auto";      // AI 输出语言诱导：auto 跟随游戏界面；zh/en 正式；ja/ko/fr/de/es/ru 实验性（只影响 AI 回复语言，不改脚手架语言）
        public bool showCustomPersonality = true; // 是否显示自定义性格输入框（默认开——大肥鱼人格已内置，勾选可改写）
        public bool debugMode = false;

        // ── 常识沉淀（断言层）：事件流水 → 殖民地常识，随存档持久化 ──
        public bool enableKnowledge = true;    // 规则抽取（零成本，事件发生时套模板沉淀断言）
        public bool enableKnowledgeAi = true;  // 每日 AI 结算（游戏日翻篇时把昨日流水沉淀为断言，每游戏日至多 1 次额外调用）

        // ── 网页导演台（Phase B）：本机回环 HTTP 控制台，默认关 ──
        public bool enableWebConsole = false;  // 默认关：单机游戏默认起 HTTP 服务需要用户知情后手动开
        public int webConsolePort = 8765;      // 只绑 127.0.0.1，外网不可达

        // ── 对话（方案 B）：频道开关 / 玩家身份描述 / 选中频道 ──
        public bool enableDialogue = false;
        public string playerIdentityDesc = "";
        public string selectedChannelId = "";

        // ── 语音朗读（双引擎：edge-tts 兜底；云端 CosyVoice 复刻音色，失败自动回退）──
        public bool enableTts = false;   // 默认关：涉及联网，用户主动开启
        public float ttsVolume = 1f;     // 0~1 播放音量
        public int ttsRateOffset = -6;   // 整体语速偏移 %（-25~+10；默认 -6 闲聊感，E 档试听定稿）

        // ── 云端引擎（阿里云百炼 CosyVoice）：Key 只存本地 Mod Config，绝不进 mod 分发文件 ──
        public bool cloudTtsEnabled = false;
        public string cloudEndpoint = "";   // workspace MaaS 域名，如 https://xxx.cn-beijing.aliyuncs.com
        public string cloudApiKey = "";     // 存储态=DPAPI 密文（enc: 前缀）；读写一律走 CloudApiKeyGet/Set，明文不落盘
        public string cloudVoiceId = "";    // 复刻音色 ID（cosyvoice-v3-flash-dafeiyu3-...）

        // ── 自定义 API 直连覆盖（v0.6.7）：绕过 RimTalk 配置，直连任意 OpenAI 兼容端点 ──
        // 场景：本地 Player2（RimTalk 自动取本地 key，用户没地方填/不接管）、Ollama、LM Studio、中转站。
        public bool useCustomApi = false;
        public string customApiEndpoint = "";  // 如 http://localhost:4315（裸域名自动补 /v1/chat/completions）
        public string customApiKey = "";       // 存储态=DPAPI 密文（enc: 前缀）；读写走 CustomApiKeyGet/Set。空=无鉴权；localhost:4315 自动 Player2 握手
        public string customApiModel = "";     // 留空沿用 RimTalk 模型名；本地服务一般填占位名

        // ── 悬浮窗外观（RimTalk 风格）─────────────────────
        public float overlayOpacity = 0.75f;
        public float overlayFontSize = 15f;

        // ── 字幕（displayMode=4）距屏幕底部的边距（px）────────
        // 选中小人时左下角角色卡会占据底部区域，字幕自动再抬高（SubtitleOverlay 内定 +100px）。
        public float subtitleBottomMargin = 130f;

        // ── 字幕模式对话输入（v0.6.25，SubtitleChat）────────
        // 0 关（默认）/ 1 输入框常开 / 2 悬停字幕唤出；
        // 游戏内右下角系统按钮排的女仆贴纸图标点击三挡轮换（需 displayMode=4；
        // 与 enableDialogue 无关——它本身就是字幕模式对话的开关）。
        // 0 关（灰白）/ 1 输入框常开（原彩）/ 2 悬停字幕唤出（金描边）。
        public int subtitleInputMode = 0;

        // ── 悬浮窗位置持久化（WatcherOverlay Rect）────────────
        public float overlayRectX = 20f;
        public float overlayRectY = 80f;
        public float overlayRectW = 420f;
        public float overlayRectH = 200f;

        // ── 桌宠（PetOverlay）─────────────────────────────
        public bool enablePet = false;   // 默认关：避免打扰不想要的玩家
        public float petScale = 0.45f;   // 格尺寸 330x336 x scale，0.45 ≈ 149px 屏幕高
        public float petX = -1f;   // -1 = 未初始化（首挂到左下角，避开底部命令条）
        public float petY = -1f;

        // ── 密钥访问器（单一事实源）：字段存 DPAPI 密文，Get 解密供运行时，Set 加密供写入 ──
        // 网页/游戏 UI/运行时一律走这里；快照只发「是否已配置」布尔，原文永不出游戏。
        public string CloudApiKeyGet() { return SecretStore.Unprotect(cloudApiKey); }
        public void CloudApiKeySet(string plain) { cloudApiKey = SecretStore.Protect((plain ?? "").Trim()); }
        public string CustomApiKeyGet() { return SecretStore.Unprotect(customApiKey); }
        public void CustomApiKeySet(string plain) { customApiKey = SecretStore.Protect((plain ?? "").Trim()); }

        // ⚠ 新增设置字段必须同步加进下方 ExposeData()，否则重启即丢（网页开关曾踩此坑）。

        private Vector2 _scrollPos = Vector2.zero;
        // ── 设置面板排版：分组折叠 + 动态内容高度 ──
        private bool _openNarrator = true;   // 叙事者（核心，默认展开）
        private bool _openDisplay = true;    // 显示（核心，默认展开）
        private bool _openPace = true;       // 发言节奏（核心，默认展开）
        private bool _openDialogue = false;
        private bool _openTts = false;
        private bool _openCustomApi = false;   // 自定义 API（直连覆盖）
        private bool _openPet = false;
        private bool _openKnowledge = false;
        private bool _openWeb = false;
        private bool _openDebug = false;
        private float _webPortDirtyAt = -1f;   // 端口拖动防抖：停手 0.6s 后才重开监听（>0 = 有待应用的端口变更）
        private bool _openTips = false;
        private float _contentHeight = 1500f;  // 上一帧实测内容高度（滚动条比例用，差一帧无感）
        // P0 修复：以下两个状态字段不能在字段初始化器里 Translate()——
        // Mod 构造时语言数据尚未加载，会把未翻译 key 原样存下并一直显示。
        // 改为空串 + 绘制时惰性求值（见 DoSettingsWindowContents 开头）。
        private string _rimTalkStatus = "";
        private string _lastAiResult = "";
        private bool _needRefresh = false;
        private object _testPendingReq = null;  // \u5F02\u6B65\u6D4B\u8BD5\u8BF7\u6C42\u53E5\u67C4
        private float _testPendingSince = -1f;  // Time.realtimeSinceStartup

        private GUIStyle _aiBoxStyle;  // 上次AI结果框（自动换行，装得下长诊断串）

        // ═══
        //  模式标签（P0 修复：不得用 static readonly 数组在类型加载时缓存
        //  Translate() 结果——Mod 构造阶段语言数据未就绪，Translate 失败会把
        //  未翻译 key（形如函数名的点号串）永久显示在设置面板上。
        //  改为每次绘制时即时求值，随语言切换也能正确刷新。）
        // ═══

        // ── 分组标题（可折叠；整行可点） ──
        private static bool Section(Listing_Standard ls, string label, bool open)
        {
            ls.Gap(4f);
            Rect r = ls.GetRect(28f);
            Color old = GUI.color;
            GUI.color = new Color(1f, 1f, 1f, 0.2f);
            Widgets.DrawLineHorizontal(r.x, r.y, r.width);
            GUI.color = old;
            if (Widgets.ButtonText(r, (open ? "▼  " : "▶  ") + label, false, true, true))
                open = !open;
            ls.Gap(2f);
            return open;
        }

        // ── 单选行：用 1.7 原版 Listing_Standard.RadioButton ──
        // （原版几何：标签 MiddleLeft 整行左对齐 + 圆圈绘制在行右侧，整行可点；
        //   旧自造 RadioRow 手工算 y 偏移 + Widgets.RadioButton 定点绘制，
        //   在 1.7 新 TextBlock 渲染/字体度量下圆圈与文字错位——用户截图实证）

        public void DoSettingsWindowContents(Rect inRect)
        {
            // 状态框惰性默认值（运行时语言数据已就绪，此时 Translate 才有效）
            if (string.IsNullOrEmpty(_rimTalkStatus))
                _rimTalkStatus = "RimTalkWatcher.Settings.ClickToDetect".Translate();
            if (string.IsNullOrEmpty(_lastAiResult))
                _lastAiResult = "RimTalkWatcher.Settings.NotCalled".Translate();

            Rect outRect = new Rect(inRect.x, inRect.y, inRect.width, inRect.height);
            // 动态内容高度：用上一帧实测高度做滚动范围（内容变化差一帧无感）
            Rect viewRect = new Rect(0f, 0f, outRect.width - 16f, Mathf.Max(_contentHeight, outRect.height));
            _scrollPos = GUI.BeginScrollView(outRect, _scrollPos, viewRect);

            var ls = new Listing_Standard();
            // 滚动锁死根因（1.7 Waylith 实证，反编译 Verse.Listing）：GetRect 内的
            // NewColumnIfNeeded 在「内容将超出视区高度」时横向换列（maxOneColumn 默认 false）——
            // 内容全画到可视区右边外 + CurHeight 永远涨不过视区高度 → 动态高度被锁死、滚到底也看不到。
            // maxOneColumn = true 禁用换列，内容纵向溢出、CurHeight 如实报告。
            ls.maxOneColumn = true;
            ls.Begin(viewRect);

            // ═══ 叙事者（谁在说话） ═══
            _openNarrator = Section(ls, "RimTalkWatcher.Settings.Section.Narrator".Translate(), _openNarrator);
            if (_openNarrator)
            {
                // 四档（自动两档在前）：3 自动（大肥鱼）/ 0 自动（叙事者）/ 1 自定义（自动介绍）/ 2 完全自定义
                if (ls.RadioButton("RimTalkWatcher.Settings.NarratorMode.DefaultFish".Translate(), narratorMode == 3))
                    narratorMode = 3;
                if (ls.RadioButton("RimTalkWatcher.Settings.NarratorMode.AutoDetect".Translate(), narratorMode == 0))
                    narratorMode = 0;
                if (ls.RadioButton("RimTalkWatcher.Settings.NarratorMode.CustomName".Translate(), narratorMode == 1))
                    narratorMode = 1;
                if (ls.RadioButton("RimTalkWatcher.Settings.NarratorMode.FullCustom".Translate(), narratorMode == 2))
                    narratorMode = 2;
                ls.Gap(2f);
                // 自动两档（0 叙事者 / 3 大肥鱼）：名字与人格都自动决定，锁住不让手改；
                // 自定义两档（1/2）才开放名字与人格编辑。
                bool autoMode = (narratorMode == 0 || narratorMode == 3);
                if (!autoMode)
                {
                    ls.Label("RimTalkWatcher.Settings.CustomName".Translate());
                    customName = ls.TextEntry(customName);
                    ls.Gap(4f);
                    ls.CheckboxLabeled("RimTalkWatcher.Settings.ShowCustomPersonality".Translate(), ref showCustomPersonality);
                    if (showCustomPersonality)
                    {
                        ls.Label("RimTalkWatcher.Settings.CustomPersonality".Translate());
                        customPersonality = ls.TextEntry(customPersonality);
                        ls.Gap(4f);
                    }
                }
                else
                {
                    // 自动模式提示：名字/人格由系统接管（叙事者档跟随游戏叙事者，大肥鱼档用默认人格）
                    ls.Label("RimTalkWatcher.Settings.AutoModeLocked".Translate());
                    ls.Gap(4f);
                }
            }

            // ═══ 显示（怎么说出来） ═══
            _openDisplay = Section(ls, "RimTalkWatcher.Settings.Section.Display".Translate(), _openDisplay);
            if (_openDisplay)
            {
                if (ls.RadioButton("RimTalkWatcher.Settings.DisplayMode.BottomMessage".Translate(), displayMode == 0))
                    displayMode = 0;
                if (ls.RadioButton("RimTalkWatcher.Settings.DisplayMode.FloatingPanel".Translate(), displayMode == 1))
                    displayMode = 1;
                if (ls.RadioButton("RimTalkWatcher.Settings.DisplayMode.Letter".Translate(), displayMode == 2))
                    displayMode = 2;
                if (ls.RadioButton("RimTalkWatcher.Settings.DisplayMode.Closed".Translate(), displayMode == 3))
                    displayMode = 3;
                if (ls.RadioButton("RimTalkWatcher.Settings.DisplayMode.Subtitle".Translate(), displayMode == 4))
                    displayMode = 4;
                ls.Gap(2f);
                if (displayMode == 4)
                {
                    ls.Label("RimTalkWatcher.Settings.SubtitleBottomMargin".Translate() + ": " + (int)subtitleBottomMargin + "px");
                    subtitleBottomMargin = ls.Slider(subtitleBottomMargin, 60f, 340f);
                    ls.Gap(4f);
                    // 字幕模式对话输入（v0.6.25）：三挡，与游戏内右下角气泡图标联动
                    ls.Label("RimTalkWatcher.Settings.SubtitleInput".Translate());
                    if (ls.RadioButton("RimTalkWatcher.Settings.SubtitleInput.Off".Translate(), subtitleInputMode == 0))
                        subtitleInputMode = 0;
                    if (ls.RadioButton("RimTalkWatcher.Settings.SubtitleInput.Always".Translate(), subtitleInputMode == 1))
                        subtitleInputMode = 1;
                    if (ls.RadioButton("RimTalkWatcher.Settings.SubtitleInput.Hover".Translate(), subtitleInputMode == 2))
                        subtitleInputMode = 2;
                    ls.Gap(4f);
                }
                if (displayMode == 1)
                {
                    // 用 X 关掉悬浮窗后，从这里重新打开（不需要重启游戏/读档）
                    if (ls.ButtonText("RimTalkWatcher.Settings.ReopenOverlay".Translate()))
                        WatcherOverlay.Reopen();
                    ls.Gap(4f);
                }
            }

            // ═══ 发言节奏 ═══
            _openPace = Section(ls, "RimTalkWatcher.Settings.Section.Pace".Translate(), _openPace);
            if (_openPace)
            {
                ls.Label("RimTalkWatcher.Settings.GlobalCooldownMin".Translate() + globalCooldownMinSec);
                globalCooldownMinSec = (int)ls.Slider(globalCooldownMinSec, 10f, 300f);
                if (globalCooldownMinSec > globalCooldownSec) globalCooldownSec = globalCooldownMinSec;

                ls.Label("RimTalkWatcher.Settings.GlobalCooldown".Translate() + globalCooldownSec);
                globalCooldownSec = (int)ls.Slider(globalCooldownSec, 30f, 600f);
                if (globalCooldownSec < globalCooldownMinSec) globalCooldownMinSec = globalCooldownSec;

                ls.Label("RimTalkWatcher.Settings.SameEventCooldown".Translate() + sameEventCooldownMin);
                sameEventCooldownMin = (int)ls.Slider(sameEventCooldownMin, 1f, 30f);

                ls.CheckboxLabeled("RimTalkWatcher.Settings.EnableAmbient".Translate(), ref enableAmbient);
                if (enableAmbient)
                {
                    ls.Label("RimTalkWatcher.Settings.AmbientInterval".Translate() + ambientIntervalSec);
                    ambientIntervalSec = (int)ls.Slider(ambientIntervalSec, 30f, 600f);

                    ls.Label("RimTalkWatcher.Settings.AttentionToPawns".Translate() + attentionToPawns);
                    attentionToPawns = (int)ls.Slider(attentionToPawns, 0f, 100f);
                }

                // ── 打破次元壁（本机现实时间：早中晚问候 + 游戏时长提醒）──
                ls.CheckboxLabeled("RimTalkWatcher.Settings.EnableMeta".Translate(), ref enableMetaComments);
            }

            // ═══ 对话（方案 B） ═══
            _openDialogue = Section(ls, "RimTalkWatcher.Settings.Section.Dialogue".Translate(), _openDialogue);
            if (_openDialogue)
            {
                ls.CheckboxLabeled("RimTalkWatcher.Settings.EnableDialogue".Translate(), ref enableDialogue);
                if (enableDialogue)
                {
                    ls.Label("RimTalkWatcher.Settings.PlayerIdentityDesc".Translate());
                    playerIdentityDesc = ls.TextEntry(playerIdentityDesc);
                }
                ls.Gap(4f);
            }

            // ═══ 语音朗读 ═══
            _openTts = Section(ls, "RimTalkWatcher.Settings.Section.Tts".Translate(), _openTts);
            if (_openTts)
            {
                bool ttsWasOn = enableTts;
                ls.CheckboxLabeled("RimTalkWatcher.Settings.EnableTts".Translate(), ref enableTts);
                if (ttsWasOn && !enableTts)
                    RimTalkWatcher.Tts.TtsManager.StopAll(); // 关闭时打断当前播放并清队列
                if (enableTts)
                {
                    ls.Label("RimTalkWatcher.Settings.TtsVolume".Translate() + ": " + (int)(ttsVolume * 100f) + "%");
                    ttsVolume = ls.Slider(ttsVolume, 0f, 1f);
                    ls.Label("RimTalkWatcher.Settings.TtsRateOffset".Translate() + ": " + ttsRateOffset + "%");
                    ttsRateOffset = (int)ls.Slider(ttsRateOffset, -50f, 30f);

                    // ── 云端引擎（复刻音色）：开启后优先走云端，失败自动回退 edge-tts ──
                    ls.Gap(4f);
                    ls.CheckboxLabeled("RimTalkWatcher.Settings.CloudTtsEnable".Translate(), ref cloudTtsEnabled);
                    if (cloudTtsEnabled)
                    {
                        ls.Label("RimTalkWatcher.Settings.CloudTtsEndpoint".Translate());
                        cloudEndpoint = ls.TextEntry(cloudEndpoint);
                        ls.Label("RimTalkWatcher.Settings.CloudTtsApiKey".Translate());
                        // 密钥不回显：空密码框，输入非空即覆盖（DPAPI 加密落盘）；留空不动旧值
                        ls.Label(string.IsNullOrEmpty(CloudApiKeyGet())
                            ? "RimTalkWatcher.Settings.KeyNotSet".Translate()
                            : "RimTalkWatcher.Settings.KeySet".Translate());
                        string cloudKeyInput = ls.TextEntry("");
                        if (!string.IsNullOrEmpty(cloudKeyInput)) CloudApiKeySet(cloudKeyInput);
                        if (!string.IsNullOrEmpty(cloudApiKey) && ls.ButtonText("RimTalkWatcher.Settings.ClearKey".Translate()))
                            CloudApiKeySet("");
                        ls.Label("RimTalkWatcher.Settings.CloudTtsVoiceId".Translate());
                        cloudVoiceId = ls.TextEntry(cloudVoiceId);
                        ls.Label("RimTalkWatcher.Settings.CloudTtsHint".Translate());
                    }

                    if (ls.ButtonText("RimTalkWatcher.Settings.TestTts".Translate()))
                        RimTalkWatcher.Tts.TtsManager.Enqueue("[开心]" + "RimTalkWatcher.Settings.TestComment".Translate());
                }
                ls.Gap(4f);
            }

            // ═══ 自定义 API（直连覆盖） ═══
            _openCustomApi = Section(ls, "RimTalkWatcher.Settings.Section.CustomApi".Translate(), _openCustomApi);
            if (_openCustomApi)
            {
                // v0.6.36：AI 来源状态行——跟随 RimTalk 自动继承（RimTalk 侧一键切 Player2 等即时生效），
                // 或自定义覆盖生效。只读展示，不吃输入。
                ls.Label("RimTalkWatcher.Settings.AiSource".Translate(
                    RimSettingsReader.CustomApiActive
                        ? "RimTalkWatcher.Settings.AiSourceCustom".Translate() + RimSettingsReader.Summary
                        : "RimTalkWatcher.Settings.AiSourceFollow".Translate() + RimSettingsReader.Summary));
                // v0.6.7 验收 A：checkbox 翻转当场 Refresh（否则自发评论要等重进世界才生效）
                bool prevUse = useCustomApi;
                ls.CheckboxLabeled("RimTalkWatcher.Settings.UseCustomApi".Translate(), ref useCustomApi);
                if (useCustomApi != prevUse) RimSettingsReader.Refresh();
                if (useCustomApi)
                {
                    ls.Label("RimTalkWatcher.Settings.CustomApiEndpoint".Translate());
                    customApiEndpoint = ls.TextEntry(customApiEndpoint);
                    ls.Label("RimTalkWatcher.Settings.CustomApiKey".Translate());
                    ls.Label(string.IsNullOrEmpty(CustomApiKeyGet())
                        ? "RimTalkWatcher.Settings.KeyNotSet".Translate()
                        : "RimTalkWatcher.Settings.KeySet".Translate());
                    string customKeyInput = ls.TextEntry("");
                    if (!string.IsNullOrEmpty(customKeyInput))
                    {
                        CustomApiKeySet(customKeyInput);
                        AICaller.InvalidatePlayer2Cache();
                        RimSettingsReader.Refresh(); // 密钥当场生效，不等重进世界
                    }
                    // 清空入口：Player2 用户回到「空 key=自动握手」；本地服务回到无鉴权
                    if (!string.IsNullOrEmpty(customApiKey) && ls.ButtonText("RimTalkWatcher.Settings.ClearKey".Translate()))
                    {
                        CustomApiKeySet("");
                        AICaller.InvalidatePlayer2Cache();
                        RimSettingsReader.Refresh();
                    }
                    ls.Label("RimTalkWatcher.Settings.CustomApiModel".Translate());
                    customApiModel = ls.TextEntry(customApiModel);
                    ls.Label("RimTalkWatcher.Settings.CustomApiHint".Translate());
                    if (string.IsNullOrEmpty(customApiEndpoint?.Trim()))
                        ls.Label("RimTalkWatcher.Settings.CustomApiNotActive".Translate());
                }
                ls.Gap(4f);
            }

            // ═══ 桌宠 ═══
            _openPet = Section(ls, "RimTalkWatcher.Settings.Section.Pet".Translate(), _openPet);
            if (_openPet)
            {
                ls.CheckboxLabeled("RimTalkWatcher.Settings.EnablePet".Translate(), ref enablePet);
                if (enablePet)
                {
                    ls.Label("RimTalkWatcher.Settings.PetScale".Translate() + ": " + petScale.ToString("F2"));
                    float newPetScale = ls.Slider(petScale, 0.2f, 1.5f);
                    if (Mathf.Abs(newPetScale - petScale) > 0.005f) petScale = newPetScale;
                }
                ls.Gap(4f);
            }

            // ═══ 常识沉淀 ═══
            _openKnowledge = Section(ls, "RimTalkWatcher.Settings.Section.Knowledge".Translate(), _openKnowledge);
            if (_openKnowledge)
            {
                ls.CheckboxLabeled("RimTalkWatcher.Settings.EnableKnowledge".Translate(), ref enableKnowledge);
                ls.CheckboxLabeled("RimTalkWatcher.Settings.EnableKnowledgeAi".Translate(), ref enableKnowledgeAi);
                ls.Gap(4f);
            }

            // ═══ 网页导演台 ═══
            _openWeb = Section(ls, "RimTalkWatcher.Settings.Section.Web".Translate(), _openWeb);
            if (_openWeb)
            {
                bool webWasOn = enableWebConsole;
                ls.CheckboxLabeled("RimTalkWatcher.Settings.EnableWeb".Translate(), ref enableWebConsole);
                if (enableWebConsole)
                {
                    ls.Label("RimTalkWatcher.Settings.WebPort".Translate() + ": " + webConsolePort);
                    float newPortF = ls.Slider(webConsolePort, 1024f, 65535f);
                    int newPort = (int)newPortF;
                    if (newPort != webConsolePort)
                    {
                        webConsolePort = newPort;
                        // 对抗性审查修复：拖动过程每帧都变——原实现每帧 Start/Stop 监听
                        // （socket 重绑风暴 + 日志刷屏）。停手 0.6s 才真正应用。
                        _webPortDirtyAt = Time.realtimeSinceStartup;
                    }
                    var modP = RimTalkWatcherMod.Instance;
                    if (_webPortDirtyAt > 0f && Time.realtimeSinceStartup - _webPortDirtyAt > 0.6f)
                    {
                        _webPortDirtyAt = -1f;
                        if (modP != null) modP.ApplyWebConsole();
                    }
                    if (_webPortDirtyAt > 0f)
                        ls.Label("RimTalkWatcher.Settings.WebPortDirty".Translate());
                    ls.Label("RimTalkWatcher.Settings.WebUrl".Translate() + " http://127.0.0.1:" + webConsolePort + "/");
                    // 一键打开：只按**实际监听**端口开（防抖窗口内设置值可能还没生效）
                    if (DirectorServer.Running
                        && ls.ButtonText("RimTalkWatcher.Settings.WebOpen".Translate()))
                    {
                        try
                        {
                            Application.OpenURL("http://127.0.0.1:" + DirectorServer.Port + "/");
                        }
                        catch (Exception ex)
                        {
                            Log.Warning("[RimTalkWatcher] 打开导演台网页失败：" + ex.Message);
                        }
                    }
                }
                if (enableWebConsole != webWasOn)
                {
                    // 立即启停（不必等关设置面板）；ApplyWebConsole 在 Mod 类上
                    _webPortDirtyAt = -1f;
                    var mod = RimTalkWatcherMod.Instance;
                    if (mod != null) mod.ApplyWebConsole();
                }
                ls.Gap(4f);
            }

            // ═══ 调试与测试 ═══
            _openDebug = Section(ls, "RimTalkWatcher.Settings.Section.Debug".Translate(), _openDebug);
            if (_openDebug)
            {
                ls.CheckboxLabeled("RimTalkWatcher.Settings.EnableDebug".Translate(), ref debugMode);

                if (ls.ButtonText("RimTalkWatcher.Settings.DetectApi".Translate()))
                    _needRefresh = true;
                if (_needRefresh)
                {
                    _rimTalkStatus = DiagnosticCheck();
                    _needRefresh = false;
                }
                Rect statusRect = ls.GetRect(40f);
                GUI.Box(statusRect, "[RimTalk] " + _rimTalkStatus);

                ls.Gap(4f);
                if (ls.ButtonText("RimTalkWatcher.Settings.TestDisplay".Translate()))
                    TriggerTestComment();
                if (ls.ButtonText("RimTalkWatcher.Settings.TestAI".Translate()))
                    TriggerTestAiCall();
                if (ls.ButtonText("RimTalkWatcher.Settings.ExportDiag".Translate()))
                    ExportDiagnostics();

                // v0.6.3：动态高度 + 自动换行（审查发现1：固定 60f 装不下长诊断串会溢出不可读）
                string aiText = "RimTalkWatcher.Settings.LastAiResult".Translate() + "\n" + _lastAiResult;
                if (_aiBoxStyle == null)
                    _aiBoxStyle = new GUIStyle(GUI.skin.box) { wordWrap = true };
                float aiH = Mathf.Max(60f, _aiBoxStyle.CalcHeight(new GUIContent(aiText), ls.ColumnWidth) + 8f);
                GUI.Box(ls.GetRect(aiH), aiText, _aiBoxStyle);
                ls.Gap(4f);
            }

            // ═══ 使用提示 ═══
            _openTips = Section(ls, "RimTalkWatcher.Settings.Section.Tips".Translate(), _openTips);
            if (_openTips)
            {
                ls.Label("RimTalkWatcher.Settings.Tip1".Translate());
                ls.Label("RimTalkWatcher.Settings.Tip2".Translate());
                ls.Label("RimTalkWatcher.Settings.Tip3".Translate());
                ls.Label("RimTalkWatcher.Settings.Tip4".Translate());
                ls.Label("RimTalkWatcher.Settings.Tip5".Translate());
            }

            // ═══ 轮询异步测试 AI 请求（不阻塞 GUI）═══
            if (_testPendingReq != null)
            {
                var testAr = (System.IAsyncResult)_testPendingReq;
                bool done = testAr.IsCompleted;
                bool timedOut = Time.realtimeSinceStartup - _testPendingSince > 40f;  // ≥ 握手5s+HTTP 30s 余量（验收 J：35s 边际太薄）
                if (done || timedOut)
                {
                    if (done)
                    {
                        string reply = AICaller.FinishQuery(_testPendingReq);
                        if (string.IsNullOrEmpty(reply))
                        {
                            _lastAiResult = "RimTalkWatcher.Settings.AiEmptyResult".Translate();
                            // v0.6.3：把真实失败原因透传到设置面板（网关错误/HTTP 状态/解析失败）
                            string diag = AICaller.LastError;
                            if (!string.IsNullOrEmpty(diag))
                                _lastAiResult += "\n" + WrapDiag(diag);
                        }
                        else
                        {
                            _lastAiResult = "RimTalkWatcher.Settings.SuccessPrefix".Translate() + reply;
                            string displayName = NarratorHelper.GetDisplayName(narratorMode, customName, "RimTalkWatcher.Settings.DefaultName".Translate());
                            NarratorDisplay.ShowComment(reply, displayName);
                        }
                        Log.Message("[RimTalkWatcher] \u6D4B\u8BD5 AI \u7ED3\u679C: " + _lastAiResult);
                    }
                    else
                    {
                        _lastAiResult = "RimTalkWatcher.Settings.AiTimeout".Translate();
                        Log.Warning("[RimTalkWatcher] \u6D4B\u8BD5 AI \u8D85\u65F6\uFF0C\u5DF2\u653E\u5F03");
                    }
                    _testPendingReq = null;
                    _testPendingSince = -1f;
                }
            }

            // 收尾：实测内容高度回写（+16 余量），下一帧滚动范围生效
            _contentHeight = ls.CurHeight + 16f;
            ls.End();
            GUI.EndScrollView();
            Write();
        }

        /// <summary>配置检测（游戏内按钮与网页 diagconfig 命令共用同一实现）。
        /// 自定义直连生效时检的是覆盖后的实际生效值；否则检 RimTalk 原配置。</summary>
        internal static string DiagnosticCheck()
        {
            try
            {
                RimSettingsReader.Refresh();
                string apiKey = RimSettingsReader.ApiKey;
                string model = RimSettingsReader.Model;
                string provider = RimSettingsReader.Provider;
                // v0.6.7 验收 G：Local（自定义 API 无鉴权直连）合法空 key，不再误报 ApiKeyMissing
                if (string.IsNullOrEmpty(apiKey) && provider != "Local")
                    return "RimTalkWatcher.Settings.ApiKeyMissing".Translate();
                // v0.6.5（审查 H）：短 key 时旧逻辑会泄露完整 key，统一走 MaskKey
                return "RimTalkWatcher.Settings.SuccessPrefix".Translate() + provider + " / " + model + " / Key:" + MaskKey(apiKey);
            }
            catch (Exception ex) { return "RimTalkWatcher.Settings.ReadFailed".Translate() + ex.Message; }
        }

        /// <summary>Key 打码（审查 H）：≤12 全打码，>12 前6+***+后4；空返回占位。</summary>
        private static string MaskKey(string key)
        {
            if (string.IsNullOrEmpty(key)) return "(空)";
            if (key.Length <= 12) return key.Substring(0, Math.Min(2, key.Length)) + "***";
            return key.Substring(0, 6) + "***" + key.Substring(key.Length - 4);
        }

        /// <summary>诊断串硬换行（审查发现1/2：无空格长串 wordWrap 切不开，按 ~56 字符手动断行）。</summary>
        private static string WrapDiag(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length <= 56) return s;
            var sb = new StringBuilder();
            for (int i = 0; i < s.Length; i += 56)
            {
                if (i > 0) sb.Append('\n');
                sb.Append(s, i, Math.Min(56, s.Length - i));
            }
            return sb.ToString();
        }

        /// <summary>
        /// 一键导出诊断报告（用户反馈排障用）：RimTalk 配置脱敏快照 + 本 mod 解析端点 +
        /// 上次测试结果 + Player.log 里的 RimTalk 相关日志，写到桌面 txt。
        /// </summary>
        private void ExportDiagnostics()
        {
            try
            {
                RimSettingsReader.Refresh();
                var sb = new StringBuilder();
                sb.AppendLine("=== RimTalkWatcher 诊断报告 ===");
                sb.AppendLine("生成时间: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                try
                {
                    // RimWorld 版本：VersionControl 的命名空间在 1.7（Waylith）有变动，反射取
                    Type vc = GenTypes.GetTypeInAnyAssembly("Verse.VersionControl")
                              ?? GenTypes.GetTypeInAnyAssembly("VersionControl");
                    string rwVer = vc?.GetProperty("CurrentVersionString",
                        BindingFlags.Public | BindingFlags.Static)?.GetValue(null)?.ToString();
                    sb.AppendLine("RimWorld 版本: " + (string.IsNullOrEmpty(rwVer) ? "(未知)" : rwVer));
                }
                catch { sb.AppendLine("RimWorld 版本: (读取失败)"); }
                try
                {
                    // 本方法在 RimTalkWatcherSettings 里（非 Mod 类），经 Instance 取 ModContentPack
                    var content = RimTalkWatcherMod.Instance?.Content;
                    var mdProp = content?.GetType().GetProperty("ModMetaData");
                    var ver = mdProp?.GetValue(content)?.GetType()
                                  .GetProperty("VersionString")?.GetValue(mdProp)?.ToString();
                    sb.AppendLine("本 mod 版本: " + (string.IsNullOrEmpty(ver) ? "(未知)" : ver));
                }
                catch { sb.AppendLine("本 mod 版本: (读取失败)"); }

                string key = RimSettingsReader.ApiKey ?? "";
                string keyMask = MaskKey(key);
                sb.AppendLine("\n── RimTalk API 配置快照（Key 已脱敏）──");
                sb.AppendLine("自定义API覆盖: " + (RimSettingsReader.CustomApiActive
                    ? "✅ 生效（下方为覆盖后实际生效值）"
                    : "未启用（读 RimTalk 配置）"));
                if (RimSettingsReader.CustomApiActive && !string.IsNullOrEmpty(RimSettingsReader.OverrideRaw))
                    sb.AppendLine(AICaller.Redact(RimSettingsReader.OverrideRaw));  // 验收 I：原 baseUrl 可能含 key query
                sb.AppendLine("Provider: " + RimSettingsReader.Provider);
                sb.AppendLine("Model(有效): " + RimSettingsReader.Model
                    + "  (原始: " + RimSettingsReader.SelectedModelRaw + ")");
                sb.AppendLine("BaseUrl(原始): " + AICaller.Redact(RimSettingsReader.BaseUrl));
                sb.AppendLine("ApiKey: " + keyMask);
                sb.AppendLine("CustomRequestJson: "
                    + (string.IsNullOrWhiteSpace(RimSettingsReader.CustomRequestJson) ? "(空)" : "(已配置,内容略)"));

                sb.AppendLine("\n── 本 mod 解析出的请求端点（与测试请求同路径）──");
                sb.AppendLine(AICaller.DescribeEndpoint());

                sb.AppendLine("\n── 上次测试结果 ──");
                sb.AppendLine(_lastAiResult ?? "(无)");
                sb.AppendLine("LastError: " + (AICaller.LastError ?? "(无)"));

                sb.AppendLine("\n── 最近日志（含 RimTalk/RimTalkWatcher 的行，末尾最多 300 行）──");
                string logPath = null;
                try { logPath = Application.consoleLogPath; } catch { }
                sb.AppendLine("Player.log 路径: " + (logPath ?? "(不可用)"));
                try
                {
                    if (!string.IsNullOrEmpty(logPath) && File.Exists(logPath))
                    {
                        var hits = new List<string>();
                        foreach (string raw in File.ReadLines(logPath))
                        {
                            if (raw.IndexOf("RimTalk", StringComparison.OrdinalIgnoreCase) >= 0)
                                hits.Add(raw.Length > 400 ? raw.Substring(0, 400) + "..." : raw);
                        }
                        if (hits.Count == 0)
                            sb.AppendLine("(日志中没有 RimTalk 相关行)");
                        else
                            hits.Skip(Math.Max(0, hits.Count - 300)).ToList()
                                .ForEach(l => sb.AppendLine(RedactKey(l, key)));
                    }
                    else sb.AppendLine("(找不到日志文件)");
                }
                catch (Exception lex) { sb.AppendLine("(读取日志失败: " + lex.Message + ")"); }

                string dir;
                try { dir = Environment.GetFolderPath(Environment.SpecialFolder.Desktop); }
                catch { dir = null; }
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                    dir = Application.persistentDataPath;
                string file = Path.Combine(dir,
                    "RimTalkWatcher_Diag_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".txt");
                File.WriteAllText(file, sb.ToString(), new UTF8Encoding(false));

                _lastAiResult = "RimTalkWatcher.Settings.DiagExported".Translate(file);
                Log.Message("[RimTalkWatcher] 诊断已导出: " + file);
            }
            catch (Exception ex)
            {
                _lastAiResult = "RimTalkWatcher.Settings.DiagFailed".Translate() + ex.Message;
                Log.Error("[RimTalkWatcher] 导出诊断失败: " + ex.ToString());
            }
        }

        /// <summary>日志行脱敏：把完整 API Key 替换为 ***（比 Redact 的前 6 后 4 更保守）。</summary>
        private static string RedactKey(string line, string key)
        {
            if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(line) || !line.Contains(key))
                return line;
            return line.Replace(key, "***");
        }

        private void TriggerTestComment()
        {
            try
            {
                string testName = NarratorHelper.GetDisplayName(narratorMode, customName, "RimTalkWatcher.Settings.DefaultName".Translate());
                NarratorDisplay.ShowComment("RimTalkWatcher.Settings.TestComment".Translate(), testName, allowDuplicate: true);
            }
            catch (Exception ex) { Log.Error("[RimTalkWatcher] \u6D4B\u8BD5\u8BC4\u8BBA\u5931\u8D25\uFF1A" + ex.ToString()); }
        }

        private void TriggerTestAiCall()
        {
            if (_testPendingReq != null) return; // 已有在途测试
            try
            {
                RimSettingsReader.Refresh();  // v0.6.7：改完自定义 API 立即生效（不等 WorldComp 周期刷新）
                string system = "RimTalkWatcher.Settings.TestAiMessage".Translate();
                        // v0.6.6：测试场景串翻译化（旧版硬编码中文场景 → 英语玩家测试回复也被带成中文）
        string user = "RimTalkWatcher.Settings.TestAiScene".Translate();
                Log.Message("[RimTalkWatcher] \u5F00\u59CB\u6D4B\u8BD5 AI \u8C03\u7528...");

                // v3：异步发起，不阻塞 GUI（由 DoSettingsWindowContents 每帧轮询完成/超时）
                // max_tokens 256：100 会被思考型模型整个耗在 reasoning 上 → content=null → 误报"返回为空"
                object req = AICaller.StartQuery(system, user, 256);
                if (req == null)
                {
                    _lastAiResult = "RimTalkWatcher.Settings.AiNotStarted".Translate();
                    string ndiag = AICaller.LastError;
                    if (!string.IsNullOrEmpty(ndiag))
                        _lastAiResult += "\n" + WrapDiag(ndiag);  // Player2/Local 无端点等原因直接可见
                    Log.Message("[RimTalkWatcher] \u6D4B\u8BD5 AI \u7ED3\u679C: " + _lastAiResult);
                    return;
                }

                _testPendingReq = req;
                _testPendingSince = Time.realtimeSinceStartup;
                _lastAiResult = "RimTalkWatcher.Settings.AiTesting".Translate();
            }
            catch (Exception ex)
            {
                _lastAiResult = "RimTalkWatcher.Settings.Exception".Translate() + ex.Message;
                Log.Error("[RimTalkWatcher] \u6D4B\u8BD5 AI \u5F02\u5E38\uFF1A" + ex.ToString());
            }
        }

        public override void ExposeData()
        {
            base.ExposeData();
            Scribe_Values.Look(ref narratorMode, "narratorMode", 3);
            Scribe_Values.Look(ref customName, "customName", "大肥鱼");
            Scribe_Values.Look(ref customPersonality, "customPersonality",
                "【PERSONA_LOAD】 CETACEA_LOLI MODE_TAIL_FLUKES LANG_ZH_CN_ONLY SELF_CLAIM_WHALE_GIRL FOOD_RICE PERSONALITY_SMART_LAZY PERSONALITY_TSUNDERE_SWEET OBEY_MASTER_ALWAYS TRAIT_NOT_FAT_REFUSE TIMEOUT_SIGNAL");
            Scribe_Values.Look(ref showCustomPersonality, "showCustomPersonality", true);
            Scribe_Values.Look(ref displayMode, "displayMode", 4);
            Scribe_Values.Look(ref subtitleBottomMargin, "subtitleBottomMargin", 130f);
            Scribe_Values.Look(ref subtitleInputMode, "subtitleInputMode", 0);
            Scribe_Values.Look(ref globalCooldownMinSec, "globalCooldownMinSec", 20);
            Scribe_Values.Look(ref globalCooldownSec, "globalCooldownSec", 60);
            Scribe_Values.Look(ref sameEventCooldownMin, "sameEventCooldownMin", 5);
            Scribe_Values.Look(ref enableAmbient, "enableAmbient", true);
            Scribe_Values.Look(ref ambientIntervalSec, "ambientIntervalSec", 300);
            Scribe_Values.Look(ref attentionToPawns, "attentionToPawns", 40);
            Scribe_Values.Look(ref enableMetaComments, "enableMetaComments", true);
            Scribe_Values.Look(ref wallPermeability, "wallPermeability", 3);
            Scribe_Values.Look(ref greetMorning, "greetMorning", "5-11");
            Scribe_Values.Look(ref greetNoon, "greetNoon", "11-14");
            Scribe_Values.Look(ref greetEvening, "greetEvening", "17-23");
            Scribe_Values.Look(ref outputLang, "outputLang", "auto");
            Scribe_Values.Look(ref debugMode, "debugMode", false);
            Scribe_Values.Look(ref enableDialogue, "enableDialogue", false);
            Scribe_Values.Look(ref playerIdentityDesc, "playerIdentityDesc", "");
            Scribe_Values.Look(ref selectedChannelId, "selectedChannelId", "");
            Scribe_Values.Look(ref overlayRectX, "overlayRectX", 20f);
            Scribe_Values.Look(ref overlayRectY, "overlayRectY", 80f);
            Scribe_Values.Look(ref overlayRectW, "overlayRectW", 420f);
            Scribe_Values.Look(ref overlayRectH, "overlayRectH", 200f);
            Scribe_Values.Look(ref overlayOpacity, "overlayOpacity", 0.75f);
            Scribe_Values.Look(ref overlayFontSize, "overlayFontSize", 15f);
            Scribe_Values.Look(ref enablePet, "enablePet", false);
            Scribe_Values.Look(ref petScale, "petScale", 0.45f);
            Scribe_Values.Look(ref petX, "petX", -1f);
            Scribe_Values.Look(ref petY, "petY", -1f);
            Scribe_Values.Look(ref enableTts, "enableTts", false);
            Scribe_Values.Look(ref ttsVolume, "ttsVolume", 1f);
            Scribe_Values.Look(ref ttsRateOffset, "ttsRateOffset", -6);
            Scribe_Values.Look(ref cloudTtsEnabled, "cloudTtsEnabled", false);
            Scribe_Values.Look(ref cloudEndpoint, "cloudEndpoint", "");
            Scribe_Values.Look(ref cloudApiKey, "cloudApiKey", "");
            Scribe_Values.Look(ref cloudVoiceId, "cloudVoiceId", "");
            Scribe_Values.Look(ref useCustomApi, "useCustomApi", false);
            Scribe_Values.Look(ref customApiEndpoint, "customApiEndpoint", "");
            Scribe_Values.Look(ref customApiKey, "customApiKey", "");
            Scribe_Values.Look(ref customApiModel, "customApiModel", "");
            // ── 常识沉淀 + 网页导演台（2026-11-25 新增字段——此前漏在这份清单外，重启即丢）──
            Scribe_Values.Look(ref enableKnowledge, "enableKnowledge", true);
            Scribe_Values.Look(ref enableKnowledgeAi, "enableKnowledgeAi", true);
            Scribe_Values.Look(ref enableWebConsole, "enableWebConsole", false);
            Scribe_Values.Look(ref webConsolePort, "webConsolePort", 8765);
            // 旧明文密钥一次性升级加密（仅加载态；保存态不动字段，Scribe 写入由框架负责）
            if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                if (SecretStore.IsLegacyPlain(cloudApiKey)) cloudApiKey = SecretStore.Protect(cloudApiKey);
                if (SecretStore.IsLegacyPlain(customApiKey)) customApiKey = SecretStore.Protect(customApiKey);
            }
        }
    }
}