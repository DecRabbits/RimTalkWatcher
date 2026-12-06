using System;
using System.Collections.Generic;
using System.Text;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimTalkWatcher
{
    /// <summary>对话频道（方案 B）：一个频道 = 一种叙事者身份（名字 + 人格段）。</summary>
    public class DialogueChannel
    {
        public string Id;
        public string Name;
        public string Personality;
    }

    /// <summary>
    /// 世界组件：事件入口 + 频率控制 + 单 in-flight 异步评论。
    /// v2 重建（2026-08）：以「副本(8)」IAsyncResult 模型为基座——
    ///   串行化（同一时刻仅一个请求，3600 tick 超时），
    ///   事件冷却门控（全局冷却 + 连续 3 条后双倍冷却），
    ///   配置只在构造时读取一次（不再每次查询反射 RimTalk），
    ///   日志静默（仅 debugMode 输出调试信息）。
    /// </summary>
    public class WorldComp_Watcher : WorldComponent
    {
        public static WorldComp_Watcher Current
        {
            get { return Find.World.GetComponent<WorldComp_Watcher>(); }
        }

        /// <summary>供 UI 轮询：当前是否有 AI 请求在飞（评论或对话）。</summary>
        public bool IsBusy { get { return _isAiBusy; } }

        /// <summary>供 UI 显示「思考中」：当前请求的显示名（频道名/叙事者名）。</summary>
        public string PendingNarratorName { get { return _pendingNarratorName; } }

        /// <summary>
        /// 网页导演台「暂停发言」总闸：四条发言通道全静默（事件仍进时间线与常识沉淀）；
        /// 玩家对话与常识结算不受影响——暂停的是「叙事者开口」，不是「导演的大脑」。
        /// 更细的刀：MutedChannels 按通道单独静音（narrator/battle/ambient/meta）。
        /// </summary>
        public static bool SpeechPaused = false;

        /// <summary>被导演台单独静音的通道（精准手术刀：只闭战斗解说、只停环境闲聊…）。</summary>
        public static readonly HashSet<string> MutedChannels = new HashSet<string>();

        /// <summary>通道是否被静音（总闸 || 单通道刀）。</summary>
        public static bool ChannelOff(string channel)
        {
            return SpeechPaused || MutedChannels.Contains(channel);
        }

        /// <summary>
        /// 读档检测：加载存档（LoadingVars）时把最近一次快照定格为「读档前」基线并置位回溯标记。
        /// 误判防线一：_hasLiveSession——本进程从没游玩过就直读存档（每次打开游戏的正常开局）
        /// 不算回溯；只有「玩过之后又读档」才置位。
        /// 新开局（生成新世界）不走 ExposeData，天然不触发。
        /// </summary>
        public override void ExposeData()
        {
            base.ExposeData();

            // 第 15 轮：读档先重置世界 scoped 的内存态（注册表/历法缓存）——
            // 新世界的构造钩子只在生成新世界时跑，读档路径必须在这里补上
            if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                DirectorCurator.ResetRegistry();
                CalendarCompat.ResetForNewGame();
                VisitorSessions.HardReset();   // 第 33 轮：商队会话跨存档无意义（Lord 状态读档后引擎自会重新给信号）
            }

            // 常识沉淀持久化：事件时间线 + 断言（随存档；LoadingVars 先清防跨存档串数据）
            EventJournal.ExposeData();
            ColonyKnowledge.ExposeData();
            QuestLedgerStore.ExposeData();
            // 侧车文件兜底（Data/Knowledge_<世界ID>.json）：网页台改完没存档就退游戏也不丢——
            // 读档时与存档数据合并（同文取新、缺文补回）；ExposeData 末尾反向同步一份
            if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                ModGate.Refresh();               // P2：每次读档枚举一次激活 mod 表（会话内 mod 列表不变，绝不在热路径重刷）
                ColonyKnowledge.LoadSidecarMerge();
                _knowledgeSidecarMerged = true;  // ExposeData 路径已合并，首次 tick 不重复
                ColonyKnowledge.LoadTrash();
            }
            ColonyKnowledge.NormalizeLegacy();
            ColonyKnowledge.SaveSidecarPublic();

            // 存档时顺带把网页设置的待落盘写掉（存档=玩家在意的持久化节点，1s 合并窗口在此收口）
            if (Scribe.mode == LoadSaveMode.Saving && _settingsDirty)
            {
                _settingsDirty = false;
                try { RimTalkWatcherMod.Instance?.Settings?.Write(); } catch { _settingsDirty = true; }
            }

            if (Scribe.mode == LoadSaveMode.LoadingVars && _hasLiveSession)
            {
                _preDay = _curDay; _preTick = _curTick; _preColonists = _curColonists;
                _preWealth = _curWealth; _preSaveName = _curSaveName;
                _preWorldSeed = _curWorldSeed;
                _timelineRewoven = true;
                // 第 14 轮：游玩中途读档 → 时间线打标记（回档点/加载点）。
                // LoadingVars 时游戏对象尚未就绪，延迟到 WorldComponentTick 判定（RecordLoadMarker）。
                // 正常开局直读档（_hasLiveSession=false）不打标——「保持不用管」。
                _pendingLoadMarker = true;
            }
            // 导演热度表/故事线：读档即清（含直读档——防跨存档串故事、防旧 Pawn 引用泄漏）
            if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                TopicHeat.Reset();
                UserReplyQuiet.Reset(); // 玩家回复压制是会话态：读档 tick 回拨不能让旧截止落到未来
                StressDesensitizer.Reset(); // 短期伤病表是会话态：旧频率不能带进新存档；长期基线保留并从存档灌回
            }

            // 长期脱敏基线随存档持久化（本月学到的常态压力）：Saving 写出；Loading 在 Reset 之后灌回。
            // 无此字段的老档默认 0，从零学起，不改旧行为。
            float desensBaseline = StressDesensitizer.Baseline();
            Scribe_Values.Look(ref desensBaseline, "watcherDesensBaseline", 0f);
            if (Scribe.mode == LoadSaveMode.LoadingVars)
                StressDesensitizer.SetBaseline(desensBaseline);
        }

        /// <summary>
        /// 当前存档文件名（无则 null）。
        /// 1.7 的 Game 里旧的 currentSaveFile 已改名，反射按候选名探测，失败返回 null（提示里降级为「未知」）。
        /// </summary>
        private static string GetSaveName()
        {
            try
            {
                var game = Verse.Current.Game;
                if (game == null) return null;
                Type t = game.GetType();
                foreach (string name in new[] { "saveFile", "currentSaveFile", "newSavefileName" })
                {
                    var f = t.GetField(name, System.Reflection.BindingFlags.Public
                        | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                    if (f != null && f.FieldType == typeof(string))
                    {
                        string v = f.GetValue(game) as string;
                        if (!string.IsNullOrEmpty(v)) return v;
                    }
                }
            }
            catch { }
            return null;
        }

        /// <summary>
        /// 世界身份 int（第 16 轮统一到 WorldIdentity）：以**主世界** WorldInfo 为准，
        /// 取「世界名|seedString」的 FNV-1a——与侧车分桶键同源。
        /// 同存档内多张地图/换家/放弃旧家 → 同一身份；不同存档即使撞名 → 不同身份。
        /// 旧实现探 uniqueID/constantRandSeed/randSeed 在 1.7 全不存在，回落 name.GetHashCode()
        /// 会把同名不同种子判成同一世界，与侧车粒度不一致，已废弃。
        /// </summary>
        private static int GetWorldSeed()
        {
            return WorldIdentity.CurrentIntId;
        }

        /// <summary>游玩中采集轻量时间线快照（游戏日/tick/人口/财富/存档名/世界身份）。只在 Playing 状态被 tick 调用。</summary>
        private static void UpdateLiveSnapshot()
        {
            _hasLiveSession = true;
            try { _curDay = GenDate.DaysPassed; } catch { }
            try { _curTick = Find.TickManager != null ? Find.TickManager.TicksGame : -1; } catch { }
            try { _curWorldSeed = GetWorldSeed(); } catch { }
            try
            {
                Map m = Find.CurrentMap;
                if (m != null)
                {
                    _curColonists = m.mapPawns.FreeColonistsSpawnedCount;
                    // 1.7：wealthTracker 已并入 wealthWatcher
                    _curWealth = m.wealthWatcher != null ? m.wealthWatcher.WealthTotal : -1;
                }
            }
            catch { }
            _curSaveName = GetSaveName() ?? "";
        }

        private static bool DebugOn()
        {
            try { return RimTalkWatcherMod.Instance != null && RimTalkWatcherMod.Instance.Settings != null
                && RimTalkWatcherMod.Instance.Settings.debugMode; }
            catch { return false; }
        }

        /// <summary>
        /// 读档回溯感知：读档后的第一条叙述者评论注入「读档前后差异」元提示，用后即清。
        /// </summary>
        private static string ConsumeReweaveHint()
        {
            if (!_timelineRewoven) return null;
            _timelineRewoven = false;

            string hint = BuildReweaveHint();
            if (hint == null)
            {
                // 误判防线二：读档前后差异不显著（比如存档后马上重读）——静默消费，不注入
                if (DebugOn()) Log.Message("[RimTalkWatcher] 回溯感知：读档前后差异不显著，跳过注入。");
                return null;
            }
            if (DebugOn()) Log.Message("[RimTalkWatcher] 读档回溯感知：已注入本条评论的元提示。");
            return hint;
        }

        private static string BuildReweaveHint()
        {
            // 无读档前基线（极少见：玩过但快照失败）：退化为通用提示
            if (_preTick < 0)
                return "\n\n【元信息】刚刚发生了一次时间线回溯（玩家加载了旧存档）：世界状态可能与你之前观察到的截然不同。"
                    + "你知道真相，但绝不使用「读档/回溯/存档」这类词；"
                    + "对眼下的世界做出自然反应即可，最多隐约透出一丝「时间被重新编织」的意味。";

            // 误判防线二：差异显著性判断——世界相同、存档文件名相同、时间几乎没回拨、
            // 人口财富都没变（典型场景：存档后马上重读、崩溃回读最近自动档且没损失）→ 不算回溯。
            // 「另一条时间线」只由**主世界身份**不同判定（WorldIdentity，与侧车分桶同源）——
            // 手动档/Autosave 1-5/改名档/同存档多地图/换家都共享同一主世界身份，
            // 文件名对不上不等于换了时间线；反过来撞名的两个存档身份不同，仍是两条时间线。
            bool diffPlanet = _preWorldSeed >= 0 && _curWorldSeed >= 0 && _preWorldSeed != _curWorldSeed;
            bool diffSaveFile = !string.Equals(_preSaveName, _curSaveName, StringComparison.OrdinalIgnoreCase);
            long tickBack = _preTick - _curTick;
            bool timeBack = tickBack > 6000;                       // 回拨超过 ~2 游戏小时才算
            bool pawnDiff = _preColonists >= 0 && _curColonists >= 0 && _preColonists != _curColonists;
            bool wealthDiff = _preWealth >= 0 && _curWealth >= 0
                && Math.Abs(_curWealth - _preWealth) > Math.Max(500.0, Math.Abs(_preWealth) * 0.05);
            if (!diffPlanet && !diffSaveFile && !timeBack && !pawnDiff && !wealthDiff)
                return null;

            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            sb.Append("\n\n【元信息】刚刚发生了一次时间线回溯（玩家加载了存档）。回溯前后轻量对比：");
            sb.Append("\n- 时间线：游戏第 ").Append(_preDay).Append(" 天（tick ").Append(_preTick).Append("）→ 游戏第 ")
              .Append(_curDay).Append(" 天（tick ").Append(_curTick).Append("）");
            if (_curTick >= 0 && _preTick >= 0 && _curTick < _preTick)
                sb.Append("，即回拨了 ").Append(_preTick - _curTick).Append(" tick");
            sb.Append("\n- 殖民地人口：").Append(_preColonists < 0 ? "未知" : _preColonists.ToString())
              .Append(" → ").Append(_curColonists < 0 ? "未知" : _curColonists.ToString());
            sb.Append("\n- 殖民地财富：").Append(_preWealth < 0 ? "未知" : ((int)_preWealth).ToString())
              .Append(" → ").Append(_curWealth < 0 ? "未知" : ((int)_curWealth).ToString());
            sb.Append("\n- 存档文件：「").Append(string.IsNullOrEmpty(_preSaveName) ? "未知" : _preSaveName)
              .Append("」→「").Append(string.IsNullOrEmpty(_curSaveName) ? "未知" : _curSaveName).Append("」");
            if (diffPlanet)
                sb.Append("；世界身份 ").Append(_preWorldSeed).Append(" → ").Append(_curWorldSeed)
                  .Append("（主世界不同——这是另一条时间线，哪怕两个存档撞了同一个名字）");
            else if (_preWorldSeed >= 0 && _curWorldSeed >= 0)
                sb.Append(diffSaveFile
                    ? "（存档文件名不同——同一主世界的不同档位，例如手动档与自动存档 Autosave，并非换了时间线）"
                    : "（同一主世界：同存档内的多张地图、换家或放弃旧家都不算换世界）");
            else if (diffSaveFile)
                sb.Append("（存档文件名不同——同一世界的不同档位，例如手动档与自动存档 Autosave，并非换了时间线）");
            sb.Append("\n原因可能是玩家懊恼时间线走向、战斗没打过、预判救不回来，或者只是换了档。请依据上述差异自行判断发生了什么；"
                + "你知道真相，但绝不使用「读档/回溯/存档」这类词；"
                + "对眼下的世界做出自然反应即可，最多隐约透出一丝「时间被重新编织」的意味。");
            return sb.ToString();
        }

        /// <summary>
        /// 第 14 轮：读档标记落线。游玩中途读档（_hasLiveSession 防线一已过滤正常开局）后，
        /// 按时间回拨幅度区分「回档点」与「加载点」，写进 EventJournal（随存档持久化）：
        ///   · tick 回拨 &gt; 6000（~2 游戏小时）→ 回档点（rewind，Major）——时间被拨回去了；
        ///   · 否则 → 加载点（load，Normal）——同一世界接着玩（含换档位：新殖民1→新殖民2、
        ///     手动档→Autosave，世界名/世界 ID 相同即同一条时间线，文件名不同不算换世界）。
        /// 与 BuildReweaveHint 的差异显著性解耦：标记只看时间回拨（用户语义），
        /// AI 元提示仍走全量显著性（人口/财富/世界差异），互不干扰。
        /// </summary>
        private static void RecordLoadMarker()
        {
            UpdateLiveSnapshot(); // 先采「读档后」现况（day/tick/世界/存档名）
            long tickBack = (_preTick >= 0 && _curTick >= 0) ? (long)_preTick - _curTick : 0;
            bool rewind = tickBack > 6000;
            string save = string.IsNullOrEmpty(_curSaveName) ? "未知存档" : _curSaveName;
            string text;
            if (rewind)
            {
                text = "回档点 · 时间回拨约 " + (tickBack / 60000.0).ToString("F1", System.Globalization.CultureInfo.InvariantCulture)
                    + " 游戏日（D" + _preDay + " → D" + _curDay + "）· " + save;
            }
            else
            {
                // 第 16 轮：世界身份可读时**以主世界身份为准**（存档文件名只是档位标签，
                // 撞名不代表同世界、改名不代表换世界）；身份不可读时才退回文件名比较（旧行为）。
                bool idKnown = _preWorldSeed >= 0 && _curWorldSeed >= 0;
                bool sameWorld = idKnown
                    ? _preWorldSeed == _curWorldSeed
                    : (string.IsNullOrEmpty(_preSaveName)
                       || string.Equals(_preSaveName, _curSaveName, StringComparison.OrdinalIgnoreCase));
                text = "加载点 · " + save + (sameWorld ? " · 同一世界接着玩" : " · 世界已切换");
            }
            EventJournal.RecordMarker(text, rewind ? "rewind" : "load");
            if (DebugOn()) Log.Message("[RimTalkWatcher] 时间线标记：" + text);
        }

        // ── 频率控制状态 ──────────────────────────────────────
        private int _lastCommentTick = -99999;
        private int _lastAmbientTick = -99999;
        private int _lastDialogueTick = -99999;         // 对话独立冷却（不共享评论冷却）
        private const int DialogueCooldownTicks = 400;  // ~6.7 秒防连刷
        private int _consecutiveCount = 0;
        private const int MinCooldownTicks = 600;
        private const int ConsecutiveResetTicks = 15000;

        // ── 兴趣分（发言欲望浮动）：事件轻重累积 + 时间衰减 ─────
        private float _interestScore = 0f;
        private int _lastInterestTick = -99999;
        private const float InterestMaxScore = 4f;      // 满值：接近最短间隔
        private const int InterestDecayTicks = 30000;   // ~8.3 分钟衰减到 0
        private int _lastMajorTick = -99999;            // 最近一次 Major 事件（网页监护仪「危机」判据用，v0.6.38）

        // ── 异步请求状态（单 in-flight）───────────────────────
        private bool _isAiBusy = false;
        private object _pendingAsyncResult = null;
        private int _requestStartTick = 0;
        private string _pendingNarratorName = "";
        private bool _usingBridge = false; // 当前 in-flight 是否走 RimTalk 桥
        private const int RequestTimeoutTicks = 3600;

        // ── 网页诊断三件套（diagconfig / diagtest / diagflow）──────────
        // diagtest：独立异步请求（不占单 in-flight 槽，真实评论照常跑），DirectorPulse 每帧轮询
        private object _diagTestReq = null;
        private int _diagTestSinceMs = 0;
        // diagflow：全流程测试观察器——标记一次真实事件评论请求，完成/失败/超时各路径回报结果
        private bool _flowWatch = false;
        private int _flowWatchSinceMs = 0;
        private bool _flowWatchStarted = false; // 请求是否真的发起（StartNarratorComment 可能被话题静音拦下）
        // 结果槽（快照 diag 块回传网页；kind=config|test|flow，ok，text）
        private string _diagKind = "", _diagText = "";
        private bool _diagOk = false;
        private int _diagAtMs = 0;

        // ── 读档回溯感知：轻量时间线快照（读档前后差异对比用）──────────
        // 游玩中每 600 tick 采一次极轻快照（静态，跨世界存活）；读档瞬间定格为「读档前」，
        // 之后第一条评论时与「读档后」现况对比，差异写进元提示。成本：4 个数值 + 1 次反射，可忽略。
        private static bool _timelineRewoven = false;
        private static bool _hasLiveSession = false;   // 本进程是否真实游玩过（区分「正常开局读档」与「游玩中途回溯」）
        private static bool _pendingLoadMarker = false; // 第 14 轮：读档后待落线标记（tick 就绪时判定回档/加载）
        private static int _preDay = -1, _preTick = -1, _preColonists = -1;
        private static double _preWealth = -1;
        private static string _preSaveName = "";
        private static int _preWorldSeed = -1;
        private static int _curDay = -1, _curTick = -1, _curColonists = -1;
        private static double _curWealth = -1;
        private static string _curSaveName = "";

        /// <summary>当前档位名（第 18 轮 P1：常识 SaveTag 落盘盖章用；空=未知。仅展示，永不作键）。</summary>
        internal static string CurrentSaveLabel { get { return _curSaveName; } }
        private static int _curWorldSeed = -1;
        private int _lastLiveSnapTick = 0;

        // ── 判定点（第 14 轮 / 第 16 轮统一身份）：右上角锚点缓存 ──────────
        // 判定点 = **主世界**（WorldInfo）：「新殖民1/2/3/4/5」、Autosave 1-5、改名档、
        // 同存档内的多张地图（主基地/分基地/远征图）、换家放弃旧家 —— 全是同一条时间线。
        // 存档名只是当前档位标签；地图名只是当前视角标签（都只在 tooltip 展示，不参与身份）。
        // 世界键与侧车文件名**同源**（WorldIdentity.CurrentKey），排查时能直接对上文件。
        // 刷新策略：WorldComponentTick 每 600 tick 随 UpdateLiveSnapshot 低频刷；
        // 另设 30s 真实时间兜底（暂停时 tick 停，存档名/切图也能跟上）；快照只读缓存。
        private static string _anchorWorld = "";
        private static string _anchorSave = "";
        private static string _anchorKey = "";
        private static string _anchorMap = "";   // 当前地图名（展示用）
        private static int _anchorMaps;          // 已加载地图数（展示用）
        private int _lastAnchorMs = -100000;

        /// <summary>判定点刷新（低频）：主世界名 + 世界键（与侧车同源）+ 存档名 + 地图概况。
        /// 全 try/catch，失败保留旧值。</summary>
        private void RefreshAnchor()
        {
            try
            {
                string wn = WorldIdentity.Name;
                if (!string.IsNullOrEmpty(wn))
                {
                    _anchorWorld = wn;
                    _anchorKey = WorldIdentity.CurrentKey;
                }
                string sn = GetSaveName();
                if (sn != null) _anchorSave = sn;
                // 地图概况只作展示：换家/切图会改这两项，但世界键不变（同一条时间线）
                _anchorMaps = WorldIdentity.MapCount;
                string ml = WorldIdentity.CurrentMapLabel;
                _anchorMap = ml ?? "";
            }
            catch { }
        }

        // ── P0 修复：微型事件队列（单 in-flight 期间被拒的事件入队，请求完成后补发；最新覆盖）──
        private bool _hasQueuedEvent = false;
        private string _queuedTitle = "";
        private string _queuedDesc = "";
        private string _queuedCtx = "";

        // ── 信件合并窗口（玩家方案 v2：第一条立即单发知会——「已经知会过、并度过一次发言」；
        //    首条之后 10 秒内涌来的批量信件进合并计数：≤5 条全部放行，满 5 条立即合并提交，
        //    10 秒窗口到期自动合并成一条评论（防轰炸死十多个等极短刷屏）；红色信件不计入——直接插队不合并）──
        private readonly List<string> _mergeTitles = new List<string>(); // 窗口内（首条之后）的批量信件标题
        private readonly List<string> _mergeCtx = new List<string>();    // 各信件详情（派系/内容）
        private int _mergeFirstTick = -99999;                            // 批量窗口起始 tick（首条知会时刻）
        private const int MergeWindowTicks = 600;        // ~10 秒：极短刷屏窗口（自动合并）
        private const int MergeMaxEntries = 5;           // ≤5 条全部放行；满 5 条立即合并提交

        // ── 红信合并（玩家追加：红色信件 5 秒内 ≥2 条也开合并，详情更详细——爆炸/多倒地等极短红色刷屏）──
        // 红信合并不截断（详细暴露全文），提交时仍走紧急插队（跳过软 CD，立即播报）——但多条合并成一条
        private readonly List<string> _redMergeTitles = new List<string>();
        private readonly List<string> _redMergeCtx = new List<string>();
        private int _redMergeFirstTick = -99999;
        private const int RedMergeWindowTicks = 300;     // ~5 秒：红信极短刷屏窗口
        private const int RedMergeMaxEntries = 5;        // 满 5 条立即合并

        // ── P0 修复：同类冷却分桶（普通 5 分钟 / 重要 2 分钟 / 紧急 1 分钟）──
        private const int SameEventCooldownImportant = 120 * 60; // 崩溃/感染/疾病等敏感信件
        private const int SameEventCooldownUrgent = 60 * 60;    // 决策弹框/急救警报/行为级紧急信号

        // ── 常驻警报降权：内部待办提醒不是新闻，评论要稀有 ──
        // 用户定调：除非有更新（新警报出现）否则不频繁提起，让位其他兴趣话题；
        // 一游戏日 = 60000 ticks，同名警报 2 个游戏日才可再评论
        private const int SameEventCooldownAlert = 2 * 60000;
        // 全局节流：所有警报合计每游戏日至多 1 条评论（Major=急救/生命威胁例外）
        private const int AlertCommentIntervalTicks = 60000;
        private int _lastAlertCommentTick = -99999;

        // ── 态势快照缓存 ─────────────────────────────────────
        private ColonySnapshot _cachedSnapshot;
        private bool _hasCachedSnapshot = false;
        private int _lastCacheRefreshTick = -99999;
        private const int CacheRefreshIntervalTicks = 250;

        // ── 任务簿（v0.6.34）：低频同步 QuestManager 生命周期 ──
        private int _lastQuestSyncTick = -99999;
        private const int QuestSyncIntervalTicks = 120; // ~2 秒：过期/接取/结束跃迁及时落账

        private string _detectedNarrator = "观察者";
        private string _detectedProvider = "";
        // 叙事者自动跟随：缓存当前 def 引用，只有 def 真的换了才重读 label（指针比较，每帧零分配）。
        // 此前 _detectedNarrator 只在构造时读一次——游戏中途换叙事者（ dev 工具 / 特殊事件）网页镜像与
        // 对话频道会停在旧名字。现在 DirectorPulse / WorldComponentTick 每帧廉价对账，自动跟随更换。
        private StorytellerDef _lastStorytellerDef = null;

        // ── 打破次元壁（本机现实时间感知）：早中晚问候 + 游戏时长提醒 ──
        // System.DateTime.Now 是 .NET 本机时间，RimWorld 进程内直接可读（非游戏内时间）
        private DateTime _sessionStartRealTime = DateTime.Now;   // 本次会话开始时刻（进游戏时）
        private DateTime _lastMetaCheckAt = DateTime.Now;        // 现实时间检查节流（现实时间，非游戏 tick）
        private DateTime _lastMetaSentAt = DateTime.MinValue;    // 破次元壁消息发送间隔（防两句挤在一起）
        private int _lastPlaytimeMilestone = 0;                  // 已提醒过的小时里程碑（2h/4h/6h…）
        private int _lastMetaCheckTick = -99999;                 // 现实时间检查的 tick 粗门控
        private const double MetaCheckIntervalSeconds = 600.0;   // 每 10 现实分钟检查一次本机时间（开销可忽略）
        private const double MetaSendCooldownSeconds = 30.0;     // 两次破次元壁消息至少相隔 30 现实秒

        // ── 次元壁 v2（网页 06 页）：你的在场状态 + 隔窗聊天 + 小约定 + 墙外发言记录 ──
        // 全部会话内（不入存档——这些是「今晚的陪伴」，不是殖民地的历史）。
        // 设计原则：内容不出墙，节奏过墙——她的墙外发言从不携带殖民地数据；
        // 过墙的只有两边的「节奏」：游戏侧（战斗/平静）决定她何时用什么心情敲墙，
        // 现实侧（你在不在）决定她敢不敢敲墙。数据想聊，走 07 之外的游戏内对话（悬浮窗）。
        private string _presence = "here";                 // here/away/meal/sleep
        private DateTime _presenceSince = DateTime.Now;    // 当前状态起始（离开时长计算）
        private bool _presencePaused = false;              // 因不在场按下的暂停（区别于导演台手按的暂停——互不覆盖）
        private string _pendingMetaKind = null;            // in-flight 元评论种类（时段问候/时长提醒/欢迎回来/晚安/约定提醒）
        private readonly HashSet<string> _metaGreetDone = new HashSet<string>(); // 已问候过的 日期_时段（作息面板可见）
        private readonly List<WallReminder> _reminders = new List<WallReminder>();   // 小约定（现实时间到期）
        private int _reminderSeq = 0;
        private readonly List<WallLogEntry> _wallLog = new List<WallLogEntry>();     // 墙外发言史：她的问候/提醒 + 你的状态广播
        private readonly List<WallChatMsg> _wallChat = new List<WallChatMsg>();      // 隔窗聊天记录（双方，墙外频道）
        private readonly List<WallWhisper> _whispers = new List<WallWhisper>();      // 悄悄话便签：你贴给她 + 她贴给你（双向，不出声）
        private DateTime _lastWhisperAt = DateTime.MinValue; // 她的主动悄悄话节流（现实人类时间跨度：≥90 分钟）
        private const int WallLogMax = 30;
        private const int WallChatMax = 40;
        private const int WhisperMax = 12;
        private const double WhisperMinIntervalSeconds = 5400.0; // 她主动留悄悄话的最小间隔：90 现实分钟
        private const int ReminderMax = 8;
        private const double WelcomeBackMinMinutes = 10.0; // 离开 ≥10 分钟才说欢迎回来（短离开不值得开口）

        private class WallReminder { public int Id; public string Text; public DateTime Created; public DateTime Due; public bool Fired; }
        private class WallLogEntry { public string Time; public string Kind; public string Text; }
        private class WallChatMsg { public string Time; public string Who; public string Text; public bool Game; } // Game=这句被判定在聊游戏
        private class WallWhisper { public string Time; public string From; public string Text; public bool Read; } // From=me/her

        // ── 墙外话题判断（本地零 token）：玩家隔窗说话时判「聊游戏还是聊现实」——
        // 磨砂窗档（渗透=1）按此自动开/关窗。词表兜底 + 实体注册表名字命中（DirectorCurator）。──
        private static readonly string[] GameTopicWords = {
            "游戏", "RimWorld", "rimworld", "环世界", "殖民地", "小人", "殖民者",
            "袭击", "敌人", "战斗", "打仗", "开战", "夜袭", "虫灾", "空投", "入侵", "突袭",
            "商队", "派系", "盟友", "好感", "外交", "势力",
            "研究", "科技", "蓝图", "建造", "施工", "拆", "规划", "采矿", "挖矿",
            "种植", "农田", "庄稼", "收割", "播种", "供电", "电线", "机械族",
            "治疗", "医疗", "手术", "感染", "疾病", "手术",
            "驯", "动物", "宠物", "畜牧业",
            "绑架", "俘虏", "囚犯", "奴隶", "招募", "入伙",
            "婚礼", "葬礼", "祭祀", "仪式", "风暴", "野火", "寒潮", "热浪",
            "他们", "她会不会", "他在干嘛", "殖民",
            "银币", "财富", "交易", "买卖", "物资", "装备", "武器", "护甲",
            "开局", "存档", "读档", "mod", "Mod", "MOD"
        };

        /// <summary>本地话题判断：命中游戏词表或注册表实体名 → 这句话在聊游戏。</summary>
        private static bool IsGameTopicText(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            for (int i = 0; i < GameTopicWords.Length; i++)
                if (text.IndexOf(GameTopicWords[i], StringComparison.OrdinalIgnoreCase) >= 0) return true;
            try { return DirectorCurator.TextMentionsEntity(text); } catch { return false; }
        }

        // ── 战斗解说（现场判断：还有健康能动的敌人吗？——无状态机）────
        // 性能：_battleScanActive 开关只在袭击时开；扫描到无敌人立即关 → 无战斗时零遍历
        // _battleFaction 只是「锚」：区分这场袭击的敌人 vs 野外动物（null 则按 HostileTo 兜底）
        private bool _battleScanActive = false;
        private Faction _battleFaction = null;
        private int _battleInitialCount = 0;
        private int _lastBattleScanTick = -99999;
        private int _lastBattleCommentTick = -99999;
        private float _battleTensionScore = 0f;                // 战斗独立张力分（不污染全局事件兴趣）
        private int _lastBattleTensionTick = -99999;
        private Map _lastBattleScanMap = null;                  // 切地图自愈：地图变就重开一次扫描
        private readonly Dictionary<Pawn, int> _downedEnemyFirstSeen = new Dictionary<Pawn, int>(); // 倒地超时跟踪
        private const int BattleScanIntervalTicks = 60;        // 敌人扫描间隔：1 秒（60 tick）——不用每 tick 遍历
        private const int MinBattleIntervalTicks = 450;        // 紧张时最密 ~7.5 秒一条（防连发）
        private const float BattleTensionDecayTicks = 60000f; // 战斗张力长衰减 ~16.7 分钟（比全局兴趣 8.3min 更长——归于平常更慢更平滑）
        private const int DownedEnemyTimeoutTicks = 5400;      // 倒地敌人 90 秒未处理不再算「在场」——防开关永开

        // ── 同类事件冷却表（key：事件标题 / 信件 defName / 警报标签）──────
        // 内存专项：key 可能含消息全文，长会话只增不减 → 超 300 条清理早已过期的
        // （本表最长冷却 = 警报 2 游戏日 = 120000 ticks，留 300000 ticks 缓冲）
        private readonly Dictionary<string, int> _lastSameEventTick = new Dictionary<string, int>();

        // ── 状态级去重（学习 RimTalk LastStatus：态势没变不反复评价环境）──
        // 同态势最多跳过 2 次，第 3 次仍放行（防刷但不完全静默，仿 RejectCount<2 语义）
        private string _lastAmbientStatusKey = "";
        private int _ambientSameStatusCount = 0;
        private int _lastGameDay = -1;                     // 游戏日跟踪（④ 每日清历史用）

        // ── 轻量上下文缓存：AI 近期自己说过的话（防前后互搏——让它记得自己的立场/口气）──
        // 环形列表，最多 6 条、每条截断 60 字——总 token 开销可控（轻量）
        private readonly List<string> _commentHistory = new List<string>();
        private const int CommentHistoryMax = 3; // 评论史进 prompt 的条数（6→3：老话题早被 CD 挡住，多留纯耗 token）
        private const int CommentHistoryCharPerEntry = 60;

        // 同题续说：本条 in-flight 请求的主体键（E:实体 / T:主题），回复落地时随评论记入话题串。
        // 回复完成/超时即清，绝不跨请求残留（否则对话回复会被记到别的主体名下）。
        private string _pendingThreadKey = null;

        // 使用反馈对账：本条 in-flight 请求注入了哪些常识断言（BuildUserMessage 时捕获，
        // 回复落地时对账——AI 真的提到 → 强化。清单随请求保存，防补发路径覆盖）
        private List<string> _pendingInjectedRecall;
        private List<DirectorCurator.RecalledItem> _pendingRecallDetail; // 注入溯源（随本请求保存，回复后进交接卡）

        // 交接记录：本条 in-flight 请求的交接单（发射时 Begin，回复落地时 Complete→网页「交接」页）
        private HandoffTrace.Entry _traceEntry;

        // ── 常识沉淀（断言层）：昨日流水每日 AI 结算调度 ──
        // 预算制：每游戏日至多 1 次额外 AI 调用（记忆插件逆向笔记：达到阈值才总结）；
        // 借单 in-flight 槽位（_pendingKind 区分），AI 空闲才发，不与评论抢。
        private int _settlementPendingDay = -999;   // 待结算的流水日（-999 = 无待办）
        private int _pendingSettlementDay = 0;      // in-flight 结算对应的流水日（FinishPendingRequest 消费用）
        private int _pendingKind = 0;               // in-flight 请求类型：0=评论 1=常识结算
        private bool _settlementForced = false;     // 本条结算是否网页台手动强制（强制=预览，不占幂等键）
        private const int SettlementMinEntries = 4; // 昨日流水少于 4 条不值得一次 AI 调用

        // ── 矛盾巩固：每 6 结算日一次（侧车合并只做并集，互斥断言靠这里 AI 裁决合并）──
        // 借结算管线同款 in-flight 槽位（_pendingKind=2）；无互斥组只记账不发射，零 token。
        private const int ConsolidateEveryDays = 6;
        private int _lastConsolidateDay = -99999;
        private List<ColonyKnowledge.ConsolidationGroup> _consolidateGroups; // in-flight 巩固组

        // ── 网页导演台（Phase B）：快照发布节流 + 导演提示（一次性注入，可定向通道）──
        private int _lastDirectorPublishTick = -99999;
        private static string _directorHint = null;        // 网页注入的提示（一次性）
        private static string _directorHintTarget = "any"; // 提示去向：any/event/ambient

        // 命令回执（ack 协议）：前端每条命令带自增 seq，主线程执行后记下结果随快照回传，
        // 前端按 seq 对账——改掉「/api/cmd 永远回 ok:true、失败静默」的假成功。
        // 旧版是单槽（只存最后一次结果）：saveSettings 一帧批量发 12 条命令时，
        // 前端把同一条 ack 回给所有 pending seq，中间被拒的命令被最后一条的成功掩盖。
        // 改为环形数组保留最近 32 条，快照以 acks 数组回传，前端按 seq 精确对账。
        private struct AckEntry { public int Seq; public bool Ok; public string Reason; }
        private const int AckRingSize = 32;
        private readonly AckEntry[] _ackRing = new AckEntry[AckRingSize];
        private int _ackRingPos = 0;   // 下一个写入位置
        private int _ackCount = 0;     // 已写入条数（封顶 AckRingSize）

        // 真实时间发布节流（Environment.TickCount）：高倍速下 30 tick 间隔会远小于 0.5s，
        // 快照拼串节流到 ≥250ms 一次；Root.Update 心跳路径同用此节流。
        private static int _lastStatePublishMs = -100000;

        // ── 网页设置落盘合并（脏标记 + 1s 延迟）──
        private static bool _settingsDirty = false;
        private static int _settingsDirtyAtMs = 0;

        /// <summary>网页 set 的延迟落盘：脏后 1s 内的连续写合并为一次 Write()。
        /// 搭 Root.Update 心跳（暂停时也跑）——批量保存 12 次写盘合 1 次，抹平主线程尖峰。</summary>
        internal static void FlushSettingsIfDue()
        {
            if (!_settingsDirty) return;
            int nowMs = Environment.TickCount;
            if (nowMs - _settingsDirtyAtMs < 1000) return; // 首脏后 1s 内的连续写合并
            _settingsDirty = false;
            try { RimTalkWatcherMod.Instance?.Settings?.Write(); }
            catch { _settingsDirty = true; _settingsDirtyAtMs = nowMs; } // 写失败回脏，1s 后再试
        }

        // 网页会话 ID（每次游戏进程启动生成一次——静态字段随程序集加载存活）：
        // 控制台用它做「开机动画每游戏会话只播一次」的判据（前端 localStorage 对账）。
        private static string _webSessionId;

        /// <summary>本游戏进程的导演台会话 ID（8 位十六进制，进程内稳定）。</summary>
        public static string WebSessionId
        {
            get
            {
                if (_webSessionId == null)
                {
                    try { _webSessionId = Guid.NewGuid().ToString("N").Substring(0, 8); }
                    catch { _webSessionId = "sess"; }
                }
                return _webSessionId;
            }
        }

        static WorldComp_Watcher()
        {
            // 导演台命令注册（可拓展挂接点：新指令 = RegisterBuiltinCommands 里一行 Register）
            RegisterBuiltinCommands();
        }

        public WorldComp_Watcher(World world) : base(world)
        {
            // 常识沉淀内存态先清（新世界=空账本；读档路径随后由 ExposeData 从存档灌回）
            EventJournal.HardReset();
            ColonyKnowledge.HardReset();
            QuestLedger.HardReset();           // v0.6.34：任务簿随新世界清空；读档由 ExposeData 灌回
            PlantDeathGate.HardReset();        // v0.6.35：作物死亡聚合窗随新世界清零
            DirectorCurator.ResetRegistry();   // 第 15 轮：实体注册表随新世界重置（防跨世界人名残留）
            CalendarCompat.ResetForNewGame();  // 第 15 轮：历法缓存复位（防旧存档年长停滞探测）
            StressDesensitizer.ResetAll();     // 长期脱敏基线从零学起；读档随后由 ExposeData 灌回本存档基线

            try
            {
                if (Find.Storyteller != null && Find.Storyteller.def != null)                {
                    _detectedNarrator = Find.Storyteller.def.label;
                    _lastStorytellerDef = Find.Storyteller.def; // 初始化自动跟随缓存（此后 def 变了才重读）
                    if (IsDebug()) Log.Message("[RimTalkWatcher] 检测到叙事者：" + _detectedNarrator);
                }
            }
            catch { }

            try
            {
                RimSettingsReader.Refresh();
                _detectedProvider = RimSettingsReader.Provider;
            }
            catch { }
        }

        private bool _knowledgeSidecarMerged = false;

        public override void WorldComponentTick()
        {
            if (Verse.Current.ProgramState != ProgramState.Playing) return;
            if (Find.TickManager == null) return;

            // 第 20 轮：侧车合并兜底——存档早于本世界组件注册时（如 11-14 的老档），引擎读档后
            // 新建组件实例且不走 ExposeData，读档合并永远不跑：常识每次读档「清空」，心跳还会把
            // 会话内新攒的几条覆盖回侧车（实测 13→4）。首次 tick 补合并——实例标志位随组件实例
            // 重建（每次读档/开新世界）天然复位，幂等且只有一次调用成本。
            if (!_knowledgeSidecarMerged)
            {
                _knowledgeSidecarMerged = true;
                ColonyKnowledge.LoadSidecarMerge();
            }

            RefreshDetectedNarrator(); // 叙事者自动跟随（def 引用比较，零分配；与 DirectorPulse 双保险）

            // ④每日清历史（学习 RimTalk TickManagerPatch：游戏日变化时清空 LLM 历史防退化重复）：
            // 清轻量上下文缓存——让 AI 对过去一天的评论「翻篇」，新一天不再被旧口径带偏；
            // 同时调度常识结算：把昨日流水沉淀为断言（预算制，每游戏日至多 1 次）
            try
            {
                int day = RimWorld.GenDate.DaysPassed;
                if (_lastGameDay >= 0 && day != _lastGameDay)
                {
                    _commentHistory.Clear();
                    TopicHeat.ClearThreads(); // 同题续说也翻篇，不跨日串旧主体
                    ScheduleKnowledgeSettlement(day - 1);
                }
                _lastGameDay = day;
            }
            catch { }

            int curTick = Find.TickManager.TicksGame;

            // ═══ 任务簿：低频同步（新任务/接取/过期/结束/移除）═══
            // 独立于 AI in-flight 与导演台观看状态——账本要一直准，网页/上下文只是消费者。
            if (curTick - _lastQuestSyncTick >= QuestSyncIntervalTicks)
            {
                _lastQuestSyncTick = curTick;
                int questDay = 0;
                try { questDay = RimWorld.GenDate.DaysPassed; } catch { }
                QuestLedgerStore.Sync(curTick, questDay);
            }

            // 轻量时间线快照（每 ~10 秒），供读档回溯感知做前后差异对比
            if (curTick - _lastLiveSnapTick > 600)
            {
                _lastLiveSnapTick = curTick;
                UpdateLiveSnapshot();
                RefreshAnchor(); // 判定点随快照低频刷（世界名/存档名基本不变，零每帧反射）
            }
            // 判定点真实时间兜底（暂停时 tick 停；30s 一次，反射成本可忽略）
            int anchorNowMs = Environment.TickCount;
            if (anchorNowMs - _lastAnchorMs > 30000)
            {
                _lastAnchorMs = anchorNowMs;
                RefreshAnchor();
            }
            // 读档标记落线（回档点/加载点）：等游戏对象就绪后按显著性判定，一次性
            if (_pendingLoadMarker)
            {
                _pendingLoadMarker = false;
                try { RecordLoadMarker(); } catch { }
            }

            // ═══ 检查待处理的 AI 请求（单 in-flight：桥 / 自直连双路）═══
            if (_isAiBusy)
            {
                if (_usingBridge)
                {
                    string bridgeReply = RimTalkAIBridge.Poll();
                    if (bridgeReply != null)
                    {
                        RimTalkAIBridge.Consume();
                        _usingBridge = false;
                        _isAiBusy = false;
                        string threadKey = _pendingThreadKey;
                        _pendingThreadKey = null;
                        // 交接卡先摘再补发（Flush 会开新请求覆盖 _traceEntry）
                        HandoffTrace.Entry trace = _traceEntry;
                        _traceEntry = null;
                        UserReplyQuiet.End(Find.TickManager.TicksGame); // 回复落地 → 冷场+缓动
                        FlushQueuedEvent(); // P0：补发被 in-flight 吞掉的最新事件

                        string comment = CleanComment(bridgeReply);
                        if (!string.IsNullOrEmpty(comment))
                        {
                            // v0.6.36：状态语义诚实化——只有「玩家私聊被 AI 接住且回了话」才叫「已回复」；
                            // 事件评论/解说等是「她说出口了」（已播报），不是回给谁。
                            if (trace != null) HandoffTrace.Complete(trace, comment, trace.Mine ? "已回复" : "已播报");
                            // v0.6.36：游戏内可辨——私聊回复的说话人带「（回你）」标记，
                            // 与事件评论（同一个叙事者名字）一眼区分，不再分不清是不是在回答自己。
                            string speaker = _pendingNarratorName;
                            if (trace != null && trace.Mine && !string.IsNullOrEmpty(speaker))
                                speaker = speaker + "（回你）";
                            NarratorDisplay.ShowComment(comment, speaker);
                            RememberComment(comment, threadKey);
                        }
                        else if (trace != null) HandoffTrace.Complete(trace, null, "无回复");
                        return;
                    }

                    if (curTick - _requestStartTick > RequestTimeoutTicks)
                    {
                        RimTalkAIBridge.Reset();
                        _usingBridge = false;
                        _isAiBusy = false;
                        _pendingThreadKey = null; // 超时不占话题串
                        HandoffTrace.Entry trace = _traceEntry;
                        _traceEntry = null;
                        UserReplyQuiet.End(Find.TickManager.TicksGame); // 超时也解除强压制，进入冷场
                        if (trace != null) HandoffTrace.Complete(trace, null, "超时未回复");
                    }
                    return; // 桥请求未完成时不处理其他事件
                }

                if (_pendingAsyncResult != null)
                {
                    if (((System.IAsyncResult)_pendingAsyncResult).IsCompleted)
                    {
                        FinishPendingRequest();
                    }
                    else if (curTick - _requestStartTick > RequestTimeoutTicks)
                    {
                        _pendingAsyncResult = null;
                        _isAiBusy = false;
                        _pendingKind = 0;
                        _pendingMetaKind = null; // 超时丢弃：元评论种类不残留到下一个请求
                        _pendingThreadKey = null; // 超时不占话题串
                        HandoffTrace.Entry trace = _traceEntry;
                        _traceEntry = null;
                        UserReplyQuiet.End(Find.TickManager.TicksGame);
                        if (trace != null) HandoffTrace.Complete(trace, null, "超时未回复");
                        FlowWatchReport(false, "❌ 全流程测试：AI 请求超时（60 秒游戏时间无响应——网络/端点不可达）");
                    }
                }
                return; // 请求未完成时不处理其他事件
            }

            // ═══ 刷新态势快照缓存 ═══
            if (curTick - _lastCacheRefreshTick >= CacheRefreshIntervalTicks)
            {
                _cachedSnapshot = ColonySnapshot.Collect();
                _hasCachedSnapshot = true;
                _lastCacheRefreshTick = curTick;
            }

            // ═══ 重置连续计数 ═══
            if (_consecutiveCount > 0 && curTick - _lastCommentTick > ConsecutiveResetTicks)
                _consecutiveCount = 0;

            // ═══ 信件合并窗口到期检查（蓝/黄 10s 窗口；红信 5s 窗口——极短刷屏自动合并）═══
            if (_mergeTitles.Count > 0 && curTick - _mergeFirstTick >= MergeWindowTicks)
                FlushMerged(); // 蓝/黄：10s 到期合并
            if (_redMergeTitles.Count > 0 && curTick - _redMergeFirstTick >= RedMergeWindowTicks)
                FlushRedMerged(); // 红信：5s 到期合并（≥2 条详细，1 条单发）

            // ═══ 打破次元壁（本机现实时间：早中晚问候 + 游戏时长提醒）═══
            CheckRealtimeMeta();

            // ═══ 常识沉淀：昨日流水 AI 结算（借单 in-flight 槽位，AI 空闲才发，不与评论抢）═══
            if (_settlementPendingDay != -999 && !_isAiBusy && _pendingAsyncResult == null)
                StartKnowledgeSettlement(_settlementPendingDay);

            // ═══ 网页导演台：快照发布（~0.5 秒一次，IO 线程只回缓存字符串）+ 命令消费 ═══
            if (DirectorServer.Running)
            {
                if (curTick - _lastDirectorPublishTick >= 30)
                {
                    _lastDirectorPublishTick = curTick;
                    PublishDirectorState();
                }
                ProcessDirectorCommands();
            }

            // ═══ 战斗解说检查（现场判断 + 扫描开关降耗）═══
            // 只有袭击开过开关才扫描（无战斗时零遍历）；扫描间隔 1 秒（非每 tick）
            // 敌人没了 → 本次扫描发现为空 → 开关关闭 → 之后不再遍历（省 CPU 且解说立即停）
            // token 保护：本地遍历零 token；AI 请求被动态节流 + 单 in-flight 锁死

            // 切地图自愈：仅当「地图确实变化」且「有战斗锚」才重开扫描（1 秒内自动评估，无则自动关）
            // _lastBattleScanMap 初始为 null：首次 tick 不算切图（否则开游戏即强制开扫描→误判）
            if (_lastBattleScanMap != Find.CurrentMap)
            {
                bool mapChanged = _lastBattleScanMap != null;
                _lastBattleScanMap = Find.CurrentMap;
                if (mapChanged && _battleFaction != null)
                    _battleScanActive = true;
            }

            if (_battleScanActive)
            {
                if (curTick - _lastBattleScanTick >= BattleScanIntervalTicks)
                {
                    _lastBattleScanTick = curTick;
                    // 单次遍历采集全部战场统计（性能专项修复：原实现门控+解说各自独立遍历，
                    // 同一 tick 最多 7~10 次全图 Pawn 扫描；现合并为 1 次，结果复用到解说）
                    BattleStats st = CollectBattleStats();
                    if (st.hostileAlive > 0 || st.hostileDowned > 0)
                    {
                        // 战斗紧张度浮动：战斗开始张力满 + 我方伤亡抬升欲望 → 更密；
                        // 张力按长窗口(~16.7min)衰减 → 平滑回归到「平常」——平常基准由全局设置决定
                        // （globalCooldownSec 最长发言间隔），回归过程平滑不突变；战斗明确结束则直接停（下方 else）
                        int casualties = st.colonistsDowned + st.colonistsCritical;

                        // 征兆状态（MentalBreaker imminent：小人临近精神崩溃）——战斗中额外兴趣：
                        // 交战时有人濒临崩溃是高级戏码（战斗+崩溃双重紧张），即时加分不衰减
                        int breakImminent = st.breakImminent;

                        // 张力分 = 战斗独立张力（衰减后，长窗口）+ 我方伤亡即时加分（不衰减，伤亡在场=事实）
                        //        + 征兆加成（交战中濒临崩溃的小人，即时加分）
                        // 开火人数 = 交火强度（我方开火 + 敌方开火——真在打的才加张力，站着围观不算）
                        int firing = (st.ourFiring != null ? st.ourFiring.Count : 0)
                            + (st.enemyFiring != null ? st.enemyFiring.Count : 0);

                        float tensionScore = BattleTension() + casualties * 0.6f + breakImminent * 0.4f
                            + firing * 0.25f;
                        if (tensionScore > InterestMaxScore) tensionScore = InterestMaxScore;
                        float tensionT = tensionScore / InterestMaxScore;

                        // 平常基准：全局设置（最长发言间隔）——战斗余波中按平常节奏插话
                        RimTalkWatcherSettings bs = GetSettings();
                        int normalBase = bs != null ? bs.globalCooldownSec * 60 : 3600;
                        if (normalBase < MinBattleIntervalTicks * 2) normalBase = MinBattleIntervalTicks * 2;

                        // 线性平滑：张力满→最密(7.5s)；张力零→平常基准（平滑过渡，不突变）
                        int battleCd = MinBattleIntervalTicks
                            + (int)((normalBase - MinBattleIntervalTicks) * (1f - tensionT));
                        if (battleCd < MinBattleIntervalTicks) battleCd = MinBattleIntervalTicks;

                        if (curTick - _lastBattleCommentTick >= battleCd && !QuietNow())
                        {
                            _lastBattleCommentTick = curTick;
                            StartBattleComment(st);
                        }
                    }
                    else
                    {
                        _battleScanActive = false; // 敌人已清空/撤离 → 关闭扫描，零遍历
                        _battleFaction = null;    // 清战斗锚：防残留→切图自愈重开扫描时误判
                        _battleInitialCount = 0;  // 清初始敌人数：防「来犯约10」杜撰
                    }
                }
            }

            // ═══ 环境评论检查 ═══
            RimTalkWatcherSettings s = GetSettings();
            if (s == null || !s.enableAmbient) return;

            int ambientCd = s.ambientIntervalSec * 60;
            // 兴趣缩放：有话想聊时主动得更频繁（最多缩短一半）
            float interestT = Math.Min(1f, CurrentInterest() / InterestMaxScore);
            ambientCd = (int)(ambientCd * (1f - 0.5f * interestT));
            if (ambientCd < MinCooldownTicks) ambientCd = MinCooldownTicks;
            if (curTick - _lastAmbientTick < ambientCd) return;
            if (!CanSendNow()) return;

            // ①状态级去重（学习 RimTalk LastStatus）：态势没变 → 最多跳过 2 次（防反复评价同样环境），
            //   第 3 次仍放行（不静默，正常闲聊节奏由 ambientCd 控制）
            if (_hasCachedSnapshot)
            {
                string statusKey = BuildAmbientStatusKey(_cachedSnapshot);
                if (statusKey == _lastAmbientStatusKey && _ambientSameStatusCount < 2)
                {
                    _ambientSameStatusCount++;
                    return;
                }
                _ambientSameStatusCount = 0;
                _lastAmbientStatusKey = statusKey;
            }

            _lastAmbientTick = curTick;
            StartAmbientComment();
        }

        // P0 修复：请求完成后补发被单 in-flight 锁吞掉的事件（最新一条；无则无事）
        private void FlushQueuedEvent()
        {
            if (!_hasQueuedEvent) return;
            _hasQueuedEvent = false;
            string t = _queuedTitle;
            string d = _queuedDesc;
            string c = _queuedCtx;
            _queuedTitle = "";
            _queuedDesc = "";
            _queuedCtx = "";
            // 玩家刚说过话：补发也闭嘴（事件已进时间线/兴趣，事实不丢；冷场后由正常节奏接手）
            if (QuietNow()) return;
            StartNarratorComment(t, d, c);
        }

        private void FinishPendingRequest()
        {
            string reply = AICaller.FinishQuery(_pendingAsyncResult);
            string narratorName = _pendingNarratorName;
            bool wasSettlement = _pendingKind == 1;
            bool wasConsolidation = _pendingKind == 2;
            bool wasWallChat = _pendingKind == 3;
            bool wasWhisper = _pendingKind == 4;
            string metaKind = _pendingMetaKind;   // 元评论种类（捕获即清——防补发路径复用错记）
            _pendingMetaKind = null;
            string threadKey = _pendingThreadKey; // 同题续说主体键（捕获即清，防补发路径串台）
            _pendingThreadKey = null;
            List<ColonyKnowledge.ConsolidationGroup> consGroups = _consolidateGroups;
            _consolidateGroups = null;
            int settledDay = _pendingSettlementDay;
            _pendingAsyncResult = null;
            _isAiBusy = false;
            _pendingKind = 0;
            // 交接单先摘下来再补发（Flush 路径可能开新请求并覆盖 _traceEntry——时序竞争防御）
            HandoffTrace.Entry trace = _traceEntry;
            _traceEntry = null;
            UserReplyQuiet.End(Find.TickManager.TicksGame); // 对话/事件回复落地 → 冷场+缓动
            FlushQueuedEvent();   // 单事件队列补发
            FlushMerged();        // 蓝/黄合并窗口补发
            FlushRedMerged();     // 红信合并窗口补发（5s 窗口，≥2 条合并）

            if (wasConsolidation)
            {
                // 常识巩固：不显示、不入评论史——互斥断言按 AI 裁决合并入库
                int merged = ColonyKnowledge.ApplyConsolidation(reply, consGroups);
                if (IsDebug()) Log.Message("[RimTalkWatcher] 常识巩固完成：合并 " + merged + " 组");
                // v0.6.36：结算/巩固是内部归档不是「回复」——状态叫「已归档」，别盖「已回复」的章
                if (trace != null) HandoffTrace.Complete(trace, "合并 " + merged + " 组互斥断言（不入评论史）", "已归档");
                return;
            }

            if (wasSettlement)
            {
                // 常识结算：不显示、不入评论史——解析断言入库（证据门控在 ApplySettlement 内）。
                // 网页台手动强制 = 预览，不占幂等键（日翻篇的正式结算仍会跑全量）
                int learned = ColonyKnowledge.ApplySettlement(reply, settledDay, markSettled: !_settlementForced);
                if (IsDebug()) Log.Message("[RimTalkWatcher] 常识结算完成（第 " + settledDay + " 天流水）：沉淀 " + learned + " 条断言");
                // v0.6.36：结算同样是内部归档——「已归档」不冒充回复
                if (trace != null) HandoffTrace.Complete(trace, "沉淀 " + learned + " 条断言（不入评论史）", "已归档");

                // 结算后顺手调度矛盾巩固（每 6 结算日；AI 空闲才发——补发占用则下轮再并）
                if (settledDay - _lastConsolidateDay >= ConsolidateEveryDays && !_isAiBusy)
                    StartConsolidation(settledDay);
                return;
            }

            if (string.IsNullOrEmpty(reply))
            {
                if (trace != null) HandoffTrace.Complete(trace, null, "无回复");
                // 墙外频道的失败也要留痕：她想说但没说出口（隔窗聊天挂了一条没接上的话）
                if (wasWallChat)
                    WallLogAdd("状态", "她想回你的话，但没说出口（请求失败）——稍后再说一次");
                else if (metaKind != null && metaKind != "欢迎回来")
                    WallLogAdd(metaKind, "（这次没说出口——下轮再试）");
                string fd = AICaller.LastError;
                FlowWatchReport(false, "❌ 全流程测试：AI 返回为空" + (string.IsNullOrEmpty(fd) ? "" : "\n" + fd));
                return;
            }

            string comment = CleanComment(reply);
            if (string.IsNullOrEmpty(comment))
            {
                if (trace != null) HandoffTrace.Complete(trace, "(清洗后无有效评论)", "清洗失败");
                if (wasWallChat)
                    WallLogAdd("状态", "她想回你的话，但没说出口（回复清洗失败）——稍后再说一次");
                FlowWatchReport(false, "❌ 全流程测试：回复清洗后无有效评论（原始回复：" + reply + "）");
                return;
            }

            // 注入溯源：这次装填了哪些旧事断言（text+score+policy）挂进交接卡——「为什么 AI 记得这个」可查
            if (trace != null && _pendingRecallDetail != null && _pendingRecallDetail.Count > 0)
                trace.Recalls = _pendingRecallDetail;
            // v0.6.36：状态诚实化（同桥路径）——私聊=已回复，事件评论等=已播报
            if (trace != null) HandoffTrace.Complete(trace, comment, trace.Mine ? "已回复" : "已播报");

            // 次元壁 v2 落账：元评论 → 墙外发言史；墙聊 → 聊天记录（双方）；悄悄话 → 便签墙（不出声）
            if (metaKind != null) WallLogAdd(metaKind, comment);
            if (wasWallChat) WallChatAdd("her", comment);
            if (wasWhisper)
            {
                LeaveWhisper("her", comment);
                WallLogAdd("悄悄话", comment); // 墙外发言史也留一笔（它是「写的」——不在游戏里念出来）
            }

            if (!wasWhisper)
            {
                // v0.6.36：私聊回复在游戏内带「（回你）」说话人标记——与事件评论一眼区分
                string speaker = narratorName;
                if (trace != null && trace.Mine && !string.IsNullOrEmpty(speaker))
                    speaker = speaker + "（回你）";
                NarratorDisplay.ShowComment(comment, speaker);
                RememberComment(comment, threadKey);
            }
            FlowWatchReport(true, "✅ 全流程测试通过：管线装填 → AI 请求 → 清洗 → 显示全链路正常\n她的回复：" + comment);
        }

        /// <summary>记入轻量上下文缓存（截断 + 环形上限 3 条）+ 同题续说的短时话题串。</summary>
        private void RememberComment(string comment, string threadKey)
        {
            if (string.IsNullOrEmpty(comment)) return;
            string c = comment.Trim();
            if (c.Length > CommentHistoryCharPerEntry)
                c = c.Substring(0, CommentHistoryCharPerEntry) + "…";
            _commentHistory.Add(c);
            while (_commentHistory.Count > CommentHistoryMax)
                _commentHistory.RemoveAt(0);
            // 同题续说：AI 输出按主体入串（只留短时窗口，读档/换日另清）
            if (!string.IsNullOrEmpty(threadKey))
                TopicHeat.NoteThreadComment(threadKey, comment);
            // 使用反馈回路：AI 回复真的提到了注入的常识断言 → 强化+1（「被使用才耐久」）
            if (_pendingInjectedRecall != null)
            {
                List<string> injected = _pendingInjectedRecall;
                _pendingInjectedRecall = null;
                _pendingRecallDetail = null; // 溯源明细已挂交接卡（FinishQuery），对账完即弃
                try { DirectorCurator.MarkUsed(comment, injected); } catch { }
            }
        }

        /// <summary>生成「你之前说过的话」注入文本（限 N 条；无缓存返回 null）。
        /// 导演预算下事件评论 3 条，战斗/环境 6 条（全量）。</summary>
        private string BuildCommentHistoryText(int max = 6)
        {
            if (_commentHistory.Count == 0) return null;
            int start = Math.Max(0, _commentHistory.Count - max);
            string text = "你之前说过的评论（保持这些立场与口气连贯，不要自相矛盾、不要原样重复）：\n";
            for (int i = start; i < _commentHistory.Count; i++)
                text += "  " + (i - start + 1) + ". " + _commentHistory[i] + "\n";
            return text;
        }

        // ══════════════════════════════════════════════
        //  事件入口（含频率门控）
        // ══════════════════════════════════════════════

        /// <summary>
        /// 事件流水 + 常识沉淀统一旁挂（所有事件入口调用；纯内存操作，开销可忽略）。
        /// journal = 发生了什么（时间线，永远记录）；knowledge = 值得长期记住什么（断言层，可关）。
        /// 注意：先于一切频率门控——没被评论的事件也要进时间线（导演的事实底账不允许有洞）。
        /// </summary>
        private void Memorize(string source, string text, EventWeight weight, List<Pawn> pawns = null, string faction = null, Def def = null)
        {
            EventJournal.Record(text, weight, pawns, source, null, def);
            if (weight == EventWeight.Major)
                _lastMajorTick = Find.TickManager.TicksGame;   // v0.6.38：监护仪「危机」判据的新鲜度锚点
            RimTalkWatcherSettings s = GetSettings();
            if (s == null || s.enableKnowledge)
                ColonyKnowledge.Observe(source, text, weight, pawns, faction, def != null ? ModGate.PackageIdOfDef(def) : null);

            // 角色卡自动录入（v0.6.41）：首次进入故事的类人小人 → 一张引擎事实卡（特质/派系）。
            // 触发信号 = 实体注册表「本会话首次登记」——已在册（读档重建/此前出现过）不重复建档；
            // 只在事件直接点名的小人上触发（救治/感染/警报涉事者），不会为路人不建档。
            if (pawns != null && pawns.Count > 0)
            {
                int dayNow = 0;
                try { dayNow = GenDate.DaysPassed; } catch { }
                for (int i = 0; i < pawns.Count; i++)
                {
                    Pawn p = pawns[i];
                    if (p == null) continue;
                    try
                    {
                        if (p.RaceProps == null || !p.RaceProps.Humanlike) continue;
                        string nm = p.LabelShort;
                        if (string.IsNullOrEmpty(nm) || nm.Length < 2) continue;
                        if (DirectorCurator.RegisterEntity(nm)) ArchivePawnCard(p, nm, dayNow);
                    }
                    catch { }
                }
            }

            // 情绪联动（网页台「情绪基调」的自发来源：事件牵动心情，~1 游戏日衰减回中性）
            if (weight == EventWeight.Major && (source == "incident" || source.StartsWith("letter")))
            {
                if (ColonyKnowledge.ContainsDeathKeyword(text))
                    NarratorMood.Stir(-0.15f, 0.1f);   // 死亡：心情明显下沉
                else if (source == "incident")
                    NarratorMood.Stir(-0.05f, 0.22f);  // 袭击：紧张拉高
                else
                    NarratorMood.Stir(-0.04f, 0.08f);
            }
            else if (source == "research" && text.Contains("完成"))
            {
                NarratorMood.Stir(0.06f, 0f);          // 研究完成：小开心
            }
            else if (source == "rescue" || source == "infected")
            {
                NarratorMood.Stir(-0.03f, 0.05f);
            }
        }

        /// <summary>角色卡（v0.6.41）：首次进入故事的小人 → 一句引擎事实卡（特质 + 派系）。
        /// KDecay.Scar = 特质是长期身份，永不归档；KPolicy.Direct = 可自然提起。
        /// 无特质（异常情况）不建档——半张卡没信息量。</summary>
        private static void ArchivePawnCard(Pawn p, string nm, int dayNow)
        {
            try
            {
                var traits = p.story != null && p.story.traits != null ? p.story.traits.allTraits : null;
                if (traits == null || traits.Count == 0) return;
                var sb = new System.Text.StringBuilder(64);
                sb.Append("「").Append(nm).Append("」");
                int shown = 0;
                for (int i = 0; i < traits.Count && shown < 2; i++)
                {
                    var t = traits[i];
                    if (t == null || t.def == null || string.IsNullOrEmpty(t.def.label)) continue;
                    if (shown > 0) sb.Append("、");
                    sb.Append(t.def.label);
                    shown++;
                }
                if (shown == 0) return;
                if (p.Faction != null && !string.IsNullOrEmpty(p.Faction.Name))
                    sb.Append("，").Append(p.Faction.Name);
                sb.Append("（D").Append(dayNow).Append(" 进入故事）");
                ColonyKnowledge.Learn(sb.ToString(), KPolicy.Direct, KDecay.Scar,
                    EventWeight.Minor, "档案", null, "小传", nm);
            }
            catch { }
        }

        public void OnIncident(string title, string description, IncidentParms parms, EventWeight weight, Def def = null)
        {
            EventMemory.Register(title, weight);
            TopicHeat.Note(title + " " + description, weight);
            Memorize("incident", title + (string.IsNullOrEmpty(description) ? "" : "：" + description),
                weight, null, parms != null && parms.faction != null ? parms.faction.Name : null, def);
            AddInterest(weight);
            if (weight == EventWeight.Major) PetOverlay.NotifyAlert(); // 桌宠：大事件惊讶一拍

            // 疑似袭击（Major 且事件产出敌方 pawn）→ 记录战斗锚 + 开扫描开关（此后 1 秒/次现场判断，无战斗时不遍历）
            if (weight == EventWeight.Major && parms != null && parms.pawnCount > 0)
            {
                _battleInitialCount = parms.pawnCount;
                _battleFaction = parms.faction;
                _battleScanActive = true;
                _battleTensionScore = InterestMaxScore;   // 战斗开始：张力拉满（密集播报）
                _lastBattleTensionTick = Find.TickManager.TicksGame;
            }

            // 红色（非敏感 Major）→ 插队（SameEventReady 防同类刷 + 软 CD）
            if (weight == EventWeight.Major)
            {
                if (!SameEventReady(title)) return;
                if (!CanSendNow()) return;
                string redCtx = parms != null ? FormatIncidentContext(parms) : "";
                StartNarratorComment(title, description, redCtx);
                return;
            }

            // 第 33 轮：带派系的中性事件（商队抵达 incident 本体）——信件路径（TryExecute 内层
            // 先跑）已开 session 并评论，事件本体再评 = 同场访问双份；同派系翻脸是 Major 不受影响
            if (weight != EventWeight.Major && !VisitorSessions.Touch(
                    parms != null ? parms.faction : null, weight, title)) return;

            // 蓝色/灰色（Normal/Minor：AmbrosiaSprout 等日常事件）→ 走信件合并窗口——
            // 首条立即单发知会；被软 CD 挡不丢，10 秒内批量合并补发（响应不再弱）
            string ctx = parms != null ? FormatIncidentContext(parms) : "";
            if (!string.IsNullOrEmpty(description))
                ctx += " 说明：" + description;
            EnqueueMerged(title, title + "（事件）", ctx, weight);
        }

        public void OnLetter(string label, Letter letter, EventWeight weight, string tone = null, bool environmental = false)
        {
            string key = letter != null ? letter.def.defName : "letter";
            // v0.6.32：非威胁信件（含所有选择信件/机遇）打待决标记——信里出现「袭击」不等于袭击发生，
            // 主题按社交/决策走，不进战斗取材；真威胁（MajorThreat/AnyThreat）保持原样。
            // v0.6.36：环境灾变橙信（寒潮等）降回 Normal 但**不打待决标记**——事件正在发生（不是待决选择）。
            string displayTitle = weight == EventWeight.Major || environmental
                ? label : ChoiceLetterGuard.Marker + label;
            EventMemory.Register(key, weight);
            TopicHeat.Note(displayTitle + " " + key, weight);
            Memorize("letter:" + key, label, weight, null, null, letter != null ? letter.def : null);
            AddInterest(weight);
            if (weight == EventWeight.Major) PetOverlay.NotifyAlert(); // 桌宠：大事件惊讶一拍

            // 第 33 轮：商队/访客会话跟踪——同场访问的后续信件只进时间线不再评论
            if (letter != null && !VisitorSessions.Touch(letter.relatedFaction, weight, label)) return;

            string ctx = letter != null ? "信件：[" + letter.def.defName + "]" : "";
            // v0.6.33：引擎颜色档只作语气提示（蓝=机遇/正面、红=威胁），插队仍看 pauseMode。
            string toneCtx = LetterTone.AsContext(tone);
            if (toneCtx != null) ctx += " " + toneCtx;
            // v0.6.36：环境灾变（寒潮/热浪/闪电风暴…）——明确告诉 AI 这不是袭击。
            if (environmental) ctx += " " + EnvLetterRule.Context;
            if (letter != null && letter.def != null && !string.IsNullOrEmpty(letter.def.description))
                ctx += " 简介：" + letter.def.description;

            // 红/黄/蓝分流：红色（非敏感的 Major）= 插队不计入合并；蓝/黄 = 进合并窗口（短时间 ≤5 全放行）
            EnqueueMerged(key, displayTitle, ctx, weight);
        }

        /// <summary>文本型信件入口（商队/访客 10 参重载 + 日常 6 参重载——旧 Letter 对象版漏接的补口）。</summary>
        public void OnLetterWithText(string label, string text, string defName, string factionDesc,
            EventWeight weight, Faction relatedFaction = null, string tone = null, bool environmental = false)
        {
            if (string.IsNullOrEmpty(defName)) defName = "letter";
            // v0.6.36：环境灾变橙信降回 Normal 但不打待决标记——事件正在发生（不是待决选择）。
            string displayTitle = weight == EventWeight.Major || environmental
                ? label : ChoiceLetterGuard.Marker + label;
            EventMemory.Register(defName, weight);
            TopicHeat.Note(displayTitle + " " + text, weight);
            Memorize("letter:" + defName, label + (string.IsNullOrEmpty(text) ? "" : "：" + text), weight);
            AddInterest(weight);
            if (weight == EventWeight.Major) PetOverlay.NotifyAlert(); // 桌宠：大事件惊讶一拍

            // 第 33 轮：商队/访客会话跟踪（带派系对象的信件 = 开/续 session 的主入口）
            if (!VisitorSessions.Touch(relatedFaction, weight, label + " " + text)) return;

            string ctx = "信件：[" + defName + "]";
            string toneCtx = LetterTone.AsContext(tone);
            if (toneCtx != null) ctx += " " + toneCtx;
            // v0.6.36：环境灾变（寒潮/热浪/闪电风暴…）——明确告诉 AI 这不是袭击。
            if (environmental) ctx += " " + EnvLetterRule.Context;
            if (!string.IsNullOrEmpty(text)) ctx += " 内容：" + text;
            if (!string.IsNullOrEmpty(factionDesc)) ctx += "\n" + factionDesc;

            // 蓝/黄（商队/访客/日常）= 进合并窗口（短时间 ≤5 全放行，60s 内自动合并）；
            // 红色（非敏感 Major——越狱红信等）= 插队不计入合并
            EnqueueMerged(defName, displayTitle, ctx, weight);
        }

        /// <summary>
        /// 信件分流（红/黄/蓝）——玩家方案 v2：
        ///   红色（非敏感且 Major：袭击/威胁/越狱红信）= 不计入合并，直接插队（跳过同类冷却与全局速率，紧急优先）；
        ///   蓝/黄（商队/访客/日常/敏感）= 窗口空时**第一条立即单发知会**（即时响应，不延迟）；
        ///   首条之后 10 秒内涌来的批量信件才计数合并（「已经知会过、又度过一次发言之后开始计数」）——
        ///   轰炸死十多个等极短刷屏：首条立即播报，随后批量合并成一条「接连倒了十多个」。
        /// </summary>
        private void EnqueueMerged(string key, string title, string ctx, EventWeight weight)
        {
            // 红色（非敏感 Major：袭击/威胁/越狱红信）：窗口未开 → 首条立即插队单发（紧急优先不延迟）；
            //   之后 5 秒内涌来的红信进红合并窗口——≥2 条到期统一合并（详情全暴露、详细播报，不逐条刷屏）。
            if (weight == EventWeight.Major && !IsSensitiveLetter(key))
            {
                // 窗口未开（无在途红信）：开窗口 + 首条立即插队单发
                if (_redMergeFirstTick == -99999)
                {
                    _redMergeFirstTick = Find.TickManager.TicksGame;
                    StartNarratorComment(title, "", ctx);
                    return;
                }
                // 首条之后（5 秒窗口内）的批量红信：进红合并窗口（≤5；满 5 立即合并收口）
                if (_redMergeTitles.Count < RedMergeMaxEntries)
                {
                    _redMergeTitles.Add(title);
                    _redMergeCtx.Add(ctx);
                }
                if (_redMergeTitles.Count >= RedMergeMaxEntries)
                    FlushRedMerged();
                return;
            }

            // 蓝/黄：窗口空且首条未被吞（无在途/无排队）→ 第一条**立即单发知会**（即时响应，不进合并窗口）
            if (_mergeTitles.Count == 0 && !_hasQueuedEvent)
            {
                _mergeFirstTick = Find.TickManager.TicksGame; // 记录首条时刻 = 批量窗口起点
                // 首条也守软 CD（全局速率，兴趣配合）——刚发过评论时被挡不丢，转进合并窗口等 10s 批量播报
                if (CanSendNow())
                {
                    StartNarratorComment(title, "", ctx);
                    return;
                }
                _mergeFirstTick = Find.TickManager.TicksGame;
            }

            // 「已经知会过、又度过一次发言」之后：批量信进合并窗口（defName 不再挡，≤5 全放行）
            if (_mergeTitles.Count < MergeMaxEntries)
            {
                _mergeTitles.Add(title);
                _mergeCtx.Add(ctx);
                if (_mergeTitles.Count == 1)
                    _mergeFirstTick = Find.TickManager.TicksGame; // 窗口从批量第一条记起
            }
            // 满 5 条：立即合并提交（不等 10s 窗口到期——极短刷屏前及时收口）
            if (_mergeTitles.Count >= MergeMaxEntries)
                FlushMerged();
        }

        /// <summary>
        /// 合并窗口提交：把 10s 内（或满 5 条）的批量信件合并为一条评论。
        /// 单 in-flight 串行保护：请求在飞时保留，由 FinishPendingRequest 补发。
        /// </summary>
        private void FlushMerged()
        {
            if (_mergeTitles.Count == 0) return;
            if (_pendingAsyncResult != null || _isAiBusy) return; // 在飞：保留合并列表，完成后补发

            // 组装合并标题 + 各信件详情（详细说明也暴露，但各自截断防 token 膨胀）
            string joined = "";
            for (int i = 0; i < _mergeTitles.Count; i++)
            {
                if (i > 0) joined += "、";
                joined += _mergeTitles[i];
            }

            string detail = "";
            for (int i = 0; i < _mergeCtx.Count; i++)
            {
                string c = _mergeCtx[i];
                if (c.Length > 120) c = c.Substring(0, 120) + "…";
                detail += "  " + (i + 1) + ". " + c + "\n";
            }

            // 合并 = 一次发言：更新节奏基准（防合并后立刻又单发连刷）
            _lastCommentTick = Find.TickManager.TicksGame;

            _mergeTitles.Clear();
            _mergeCtx.Clear();
            _mergeFirstTick = -99999;

            if (QuietNow()) return; // 玩家回复压制期：合并窗口也不抢话
            StartNarratorComment(joined, detail, "");
        }

        /// <summary>
        /// 红信合并提交（玩家追加：红色 5 秒内 ≥2 条也开合并，详情详细一点）：
        ///   窗口到期（5s）或满 5 条时，把窗口内批量红信合并成一条评论——**详情不截断（全暴露）**，
        ///   仍走紧急插队（不过软 CD），合并 = 一次发言更新节奏基准。
        /// </summary>
        private void FlushRedMerged()
        {
            if (_redMergeTitles.Count == 0) return;
            if (_pendingAsyncResult != null || _isAiBusy) return; // 在飞：保留，完成后补发

            // 组装合并标题 + 各条详情（红色详细播报：详情不截断）
            string joined = "";
            for (int i = 0; i < _redMergeTitles.Count; i++)
            {
                if (i > 0) joined += "、";
                joined += _redMergeTitles[i];
            }

            string detail = "";
            for (int i = 0; i < _redMergeCtx.Count; i++)
                detail += "  " + (i + 1) + ". " + _redMergeCtx[i] + "\n";

            // 合并 = 一次发言：更新节奏基准（防合并后立刻又单发连刷）
            _lastCommentTick = Find.TickManager.TicksGame;

            _redMergeTitles.Clear();
            _redMergeCtx.Clear();
            _redMergeFirstTick = -99999;

            if (QuietNow()) return; // 玩家回复压制期：红信合并也闭嘴（事件已登记）
            StartNarratorComment(joined, detail, ""); // 红信：紧急插队（不过软 CD）
        }

        /// <summary>紧急信件判定：暂停类信件 = 红色紧急（袭击/威胁/任何信件）。</summary>
        private static bool IsUrgentLetter(AutomaticPauseMode mode)
        {
            return mode == AutomaticPauseMode.MajorThreat
                || mode == AutomaticPauseMode.AnyThreat
                || mode == AutomaticPauseMode.AnyLetter;
        }

        /// <summary>敏感信件判定（P0 修复）：崩溃/感染/疾病/伤亡/医疗等「黄色信件」类。
        /// 这些是玩家最在意、最需要叙事者开口的事件，给更短的同类冷却。</summary>
        private static bool IsSensitiveLetter(string defName)
        {
            if (string.IsNullOrEmpty(defName)) return false;
            string d = defName.ToLower();
            // mental 前缀涵盖 MentalBreak（崩溃）；不用裸 "break"——会误伤 PrisonBreak（越狱红信，
            // 应插队不计入合并）
            return d.Contains("mental") || d.Contains("infect")
                || d.Contains("disease") || d.Contains("sick") || d.Contains("injur")
                || d.Contains("tend") || d.Contains("health") || d.Contains("downed")
                || d.Contains("death") || d.Contains("emergency") || d.Contains("resc");
        }

        /// <summary>P1 修复：救援开始（有人着手去救倒地者——无论友方/中立/殖民者）。</summary>
        public void OnPawnRescue(Pawn pawn)
        {
            if (pawn == null) return;
            if (pawn.RaceProps != null && pawn.RaceProps.Animal) return;
            string key = "救援:" + pawn.LabelShort;
            // 救援仍是真紧急（发言照常插队），但高密度伤病期不再把心跳顶满：
            // 兴趣/热度吃脱敏系数，不进压力统计（不算「唠叨源」）。
            int now = Find.TickManager.TicksGame;
            int pop = CarePopulation(), prisoners = CarePrisoners();
            float careScale = StressDesensitizer.InterestScale(now, pop, prisoners, true);
            EventMemory.Register(key, EventWeight.Major);
            TopicHeat.NoteTopic(CommentTopic.Medical, pawn.LabelShort + " 倒下待救援",
                EventWeight.Major, new List<Pawn> { pawn }, careScale);
            Memorize("rescue", pawn.LabelShort + " 倒下待救援", EventWeight.Major, new List<Pawn> { pawn });
            AddInterest(EventWeight.Major, careScale);
            if (!SameEventReadyUrgent(key)) return;
            StartNarratorComment("救援行动", pawn.LabelShort + " 倒下了，有人正赶去救援", "");
        }

        /// <summary>
        /// P1 修复：救治开始（有人开始治疗伤员）。
        /// v0.6.25 主客体修正：第一参数是「病人」（job.targetA.Pawn），第二参数是「医生」；
        /// 旧签名只收医生并报道「医生接受治疗」，叙事者据此误判医生患病。
        /// 动物作为被治疗对象暂不报道（叙事者关注殖民者；动物就诊无新闻价值且会挤占冷却键）。
        /// </summary>
        public void OnPawnTendStarted(Pawn patient, Pawn doctor)
        {
            if (patient == null) return;
            if (patient.RaceProps != null && patient.RaceProps.Animal) return;
            bool selfTend = doctor != null && doctor == patient;
            string doctorName = doctor != null ? doctor.LabelShort : null;
            // 措辞含「治疗/救治」词根（TopicHeat 医疗词表命中，静音拦截才生效）
            string fact = selfTend
                ? patient.LabelShort + " 正在给自己治疗"
                : doctorName != null
                    ? doctorName + " 正在治疗 " + patient.LabelShort
                    : patient.LabelShort + " 正在接受治疗";
            string key = "救治:" + patient.LabelShort;
            int now = Find.TickManager.TicksGame;
            int pop = CarePopulation(), prisoners = CarePrisoners();
            // 每个病人都开一个「救治」键 → 人口/囚犯多时旧实现逐条插队（爆豆子元凶）
            StressDesensitizer.NoteRoutine(now, key, pop, prisoners);
            float careScale = StressDesensitizer.InterestScale(now, pop, prisoners, true);
            EventMemory.Register(key, EventWeight.Normal);
            TopicHeat.NoteTopic(CommentTopic.Medical, fact,
                EventWeight.Normal, new List<Pawn> { patient }, careScale);
            Memorize("tend", fact, EventWeight.Normal, new List<Pawn> { patient });
            AddInterest(EventWeight.Normal, careScale);
            int careCd = (int)(SameEventCooldownUrgent
                * StressDesensitizer.CooldownFactor(now, pop, prisoners, true));
            if (!SameEventReadyTicks(key, careCd)) return;
            // 高压时不再紧急插队，和普通事件一样过软冷却（请求完成后也不连珠补发）
            if (StressDesensitizer.SoftGate(now, pop, prisoners, true) && !CanSendNow()) return;
            StartNarratorComment("救治", fact, "");
        }

        /// <summary>
        /// D1 修复：免疫病出现（新免疫类 hediff 添加到殖民者身上）。
        /// 病名用引擎官方译名（LabelCap），不再一律说「伤口感染」——
        /// 流感/瘟疫/疟疾/昏睡病/婴儿病/动物版现在都进得来（判据在补丁侧：有 Immunizable comp）。
        /// 冷却键带病名：同一人先后得流感与疟疾是两条新闻，不该互相吞。
        /// </summary>
        public void OnPawnInfected(Pawn pawn, Hediff disease)
        {
            if (pawn == null || disease == null || disease.def == null) return;
            if (pawn.RaceProps != null && pawn.RaceProps.Animal) return;
            if (pawn.Faction == null || pawn.Faction != Faction.OfPlayer) return; // 只报自家小人
            string diseaseName = disease.LabelCap;
            if (string.IsNullOrEmpty(diseaseName)) diseaseName = "疾病";
            // 措辞含「病」字：TopicHeat.Classify 的医疗词表（感染/疾病/瘟疫…）不含「患上」，
            // 不含病名关键词的病（如疟疾/昏睡病）会被 StartNarratorComment 的 Classify 误判 Misc。
            // 「染上了病（X）」保证任何病名都落 Medical 主题（静音拦截才生效）。
            string key = "患病:" + pawn.LabelShort + ":" + disease.def.defName;
            int now = Find.TickManager.TicksGame;
            int pop = CarePopulation(), prisoners = CarePrisoners();
            StressDesensitizer.NoteRoutine(now, key, pop, prisoners);
            float careScale = StressDesensitizer.InterestScale(now, pop, prisoners, true);
            EventMemory.Register(key, EventWeight.Normal);
            TopicHeat.NoteTopic(CommentTopic.Medical, pawn.LabelShort + " 染上了病（" + diseaseName + "）",
                EventWeight.Normal, new List<Pawn> { pawn }, careScale);
            Memorize("infected", pawn.LabelShort + " 染上了病（" + diseaseName + "）", EventWeight.Normal,
                new List<Pawn> { pawn }, null, disease.def);
            AddInterest(EventWeight.Normal, careScale);
            int careCd = (int)(SameEventCooldownImportant
                * StressDesensitizer.CooldownFactor(now, pop, prisoners, true));
            if (!SameEventReadyTicks(key, careCd)) return;
            if (StressDesensitizer.SoftGate(now, pop, prisoners, true) && !CanSendNow()) return;
            StartNarratorComment("患病", pawn.LabelShort + " 染上了病（" + diseaseName + "）", "");
        }

        /// <summary>
        /// 常驻警报激活（食物不足/缺御寒衣物/缺研究项目等）。
        /// 降权定调：警报是殖民地内部状态面板的待办提醒，不是新闻——
        /// 仅新警报出现时偶尔评论（同名 2 游戏日冷却 + 全局每游戏日 1 条），兴趣分按 Minor 累积。
        /// </summary>
        public void OnAlert(Alert alert, string alertLabel, EventWeight weight, string priority = null)
        {
            if (string.IsNullOrEmpty(alertLabel)) return;
            // 聚合计数剥离（「衣衫褴褛 x14」→「衣衫褴褛」）：RimWorld 部分聚合警报 Label 自带
            // " xN"——不剥会让冷却键随数量变化每次变新键（冷却失效刷屏），思考流也全是数字噪声
            alertLabel = EventJournal.CleanCountSuffix(alertLabel);

            int now = Find.TickManager.TicksGame;
            int pop = CarePopulation(), prisoners = CarePrisoners();
            // 引擎 High ≠ 紧急：NeedDoctor / ColonistNeedsTend / NeedWarden / LowFood 都是
            // 常规待办（实测引擎 126 个警报里 35 个 High/Critical）。旧实现一律 Major：
            // +3 兴趣、绕软 CD 和每日上限 → 人口上去后常态化爆豆子。
            // 只有 Critical 或明确生命威胁词才保留紧急通道（死亡/倒地/病危/火灾/袭击…）。
            bool hardUrgent = StressDesensitizer.IsHardUrgent(
                weight == EventWeight.Major, priority, alertLabel);
            if (!hardUrgent)
            {
                weight = EventWeight.Normal;
                StressDesensitizer.NoteRoutine(now,
                    "alert|" + (alert != null ? alert.GetType().FullName : "?") + "|" + alertLabel,
                    pop, prisoners);
            }
            float careScale = hardUrgent ? 1f
                : StressDesensitizer.InterestScale(now, pop, prisoners, true);

            EventMemory.Register(alertLabel, weight);
            TopicHeat.NoteTopic(TopicHeat.Classify(alertLabel), alertLabel, weight,
                AlertTracker.GetCulpritPawns(alert), careScale);
            Memorize("alert", alertLabel, weight, AlertTracker.GetCulpritPawns(alert));
            // 兴趣分降权：常规警报按 Minor + 脱敏系数；仅硬紧急保留 Major +3
            AddInterest(hardUrgent ? EventWeight.Major : EventWeight.Minor, careScale);
            // 同名警报长冷却：高密度伤病期按压力拉长（硬紧急不拉）
            int sameCd = hardUrgent ? SameEventCooldownAlert
                : (int)(SameEventCooldownAlert * StressDesensitizer.CooldownFactor(now, pop, prisoners, true));
            if (!SameEventReadyTicks(alertLabel, sameCd)) return;
            // 全局节流：所有警报合计每游戏日至多 1 条（硬紧急生命威胁例外，可插队）
            int curTick = now;
            if (!hardUrgent && curTick - _lastAlertCommentTick < AlertCommentIntervalTicks) return;
            // 硬紧急警报紧急插队跳过 CanSendNow，但玩家刚开口时同样闭嘴（事实/兴趣已登记）
            if (QuietNow()) return;
            if (!hardUrgent && !CanSendNow()) return;
            _lastAlertCommentTick = curTick;
            // 深读（低频，仅评论触发时）：悬停浮窗正文 + 涉事角色实时状态——
            // 「谁需要治疗」不再只有标题，AI 能点名到人、说出伤情与在做什么
            string detail = AlertTracker.BuildDetail(alert);
            // 语义框架：警报 = 内部状态面板（自家事务清单），不是外来事件——
            // 防「衣衫褴褛→外面来了乞丐」式对抗性误读
            string ctx = "语义说明：「内部警报」来自殖民地管理面板，是自家事务的待办提醒"
                + "（物资短缺、设备待修、衣物破旧、健康问题等内部状态），"
                + "不是殖民地外发生的事件——不得解读为外来者、乞丐、商队或袭击抵达；"
                + "警报条数多只说明待办事项多，不说明危险临近。";
            if (!string.IsNullOrEmpty(detail))
                ctx += "\n\n" + detail
                    + "\n\n评论要求：若上方列出了涉事角色，评论要围绕具体的人说"
                    + "（点名+他的处境），不要泛泛而谈；健康问题可提及伤情但不要编造医疗细节。";
            StartNarratorComment("内部警报", alertLabel, ctx);
        }

        /// <summary>研究开始/完成感知——完整内容（名字+描述+成本+完成弹窗正文+解锁）。</summary>
        public void OnResearch(string phase, ResearchProjectDef proj, EventWeight weight)
        {
            if (proj == null) return;
            string projectLabel = proj.LabelCap.ToString();
            EventMemory.Register(projectLabel, weight);
            TopicHeat.NoteTopic(CommentTopic.Research, "研究" + phase + "「" + projectLabel + "」", weight);
            Memorize("research", "研究" + phase + "「" + projectLabel + "」", weight, null, null, proj);
            AddInterest(weight);
            if (!CanSendNow()) return;

            string eventType = "研究" + phase;
            string desc = (phase == "开始" ? "开始研究「" : "完成研究「")
                + projectLabel + "」";

            // 背后的内容：描述 / 成本 / 完成弹窗正文 / 解锁
            try
            {
                string d = proj.description;
                if (string.IsNullOrEmpty(d)) d = proj.Description; // 属性 Fallback（可能已加工）
                if (!string.IsNullOrEmpty(d))
                    desc += "。内容：" + d;

                desc += "。成本 " + proj.baseCost + " 点研究";

                if (phase == "完成")
                {
                    // 研究完成弹窗的正文（游戏自己写的完成说明）
                    string letterText = proj.discoveredLetterText;
                    if (!string.IsNullOrEmpty(letterText))
                        desc += "。完成说明：" + letterText;

                    // 解锁的后续内容（requiredByThis = 这个研究解锁的下游研究/物品）
                    if (proj.requiredByThis != null && proj.requiredByThis.Count > 0)
                    {
                        desc += "。解锁：";
                        for (int i = 0; i < proj.requiredByThis.Count && i < 3; i++)
                        {
                            if (i > 0) desc += "、";
                            if (proj.requiredByThis[i] != null)
                                desc += proj.requiredByThis[i].LabelCap.ToString();
                        }
                    }
                }
            }
            catch { }

            StartNarratorComment(eventType, desc, "");
        }

        /// <summary>玩家决策弹框（ChoiceLetter：标题+正文+可见选项列表）——抓「弹框内容」。
        /// v0.6.32：打开弹框 ≠ 接受机遇——正文/选项里的「等待袭击、攻打别人」只是将来可能，
        /// 玩家可能读了就挂起。按待决信件处理：事实照记，但主题走社交、注入纪律行，
        /// 绝不可讲成敌人已经来了。仍走最短同类冷却（玩家正暂停看着弹框，叙事价值高）。</summary>
        public void OnChoiceLetter(string title, string text, string options, Faction relatedFaction = null)
        {
            if (string.IsNullOrEmpty(title)) return;
            EventMemory.Register(title, EventWeight.Normal);
            TopicHeat.NoteTopic(CommentTopic.Social, ChoiceLetterGuard.Marker + "决策弹框「" + title + "」", EventWeight.Normal);
            Memorize("choice", "决策「" + title + "」（待接受）", EventWeight.Normal);
            AddInterest(EventWeight.Normal);

            // 第 33 轮：商队来访决策弹框 = 同场访问的重复触发面（截图 14:28:37 那条）。
            // 带派系时按 session 判：同场已评论过则只进时间线。
            if (relatedFaction != null && !VisitorSessions.Touch(relatedFaction, EventWeight.Normal, title))
                return;

            if (!SameEventReadyUrgent(title)) return;

            string desc = "决策弹框「" + title + "」";
            if (!string.IsNullOrEmpty(text))
                desc += "：" + text;
            if (!string.IsNullOrEmpty(options))
                desc += "。可见选项：" + options;

            StartNarratorComment(ChoiceLetterGuard.Marker + "决策", desc, "");
        }

        /// <summary>玩家点选了某个选项（DiaOption.Activate）——抓「玩家的选择」。
        /// 同样打待决标记：选项刚点下时后果尚未发生（哪怕写的是「宣战/等待袭击」），
        /// 真袭击会由引擎的 Incident 入口另行播报，这里只评论选择本身。</summary>
        public void OnPlayerChoice(string chosenText)
        {
            if (string.IsNullOrEmpty(chosenText)) return;
            EventMemory.Register(chosenText, EventWeight.Normal);
            TopicHeat.NoteTopic(CommentTopic.Social, ChoiceLetterGuard.Marker + "玩家选择「" + chosenText + "」", EventWeight.Normal);
            Memorize("choice", "玩家选择「" + chosenText + "」", EventWeight.Normal);
            AddInterest(EventWeight.Normal);
            if (!CanSendNow()) return;

            StartNarratorComment(ChoiceLetterGuard.Marker + "玩家选择", "玩家选择了「" + chosenText + "」", "");
        }

        public void OnMessage(string text)
        {
            // 作物死亡刷屏闸（v0.6.35）：寒流/毒雾期间「冻死/毒死/枯萎病」消息每小时十几条，
            // 引擎自身只节流 240 秒拦不住。1 游戏日一窗：首条放行，其余静默吞掉计数，
            // 翻篇后聚合补报「本批已累计 N 株」。被吞的整条管线跳过——不进时间线、不记热度、不通知。
            int nowTick = 0;
            try { nowTick = Find.TickManager.TicksGame; } catch { }
            PlantDeathAction deathAct = PlantDeathGate.Decide(text, nowTick);
            if (deathAct == PlantDeathAction.Suppress) return;
            string notifyText = deathAct == PlantDeathAction.Aggregate
                ? text + "（本批已累计 " + PlantDeathGate.SuppressedInLastBatch + " 株作物死亡，未逐条播报）"
                : text;

            EventMemory.Register(notifyText, EventWeight.Minor);
            TopicHeat.Note(notifyText, EventWeight.Minor);
            Memorize("message", notifyText, EventWeight.Minor);
            AddInterest(EventWeight.Minor);

            // 第 33 轮：底部消息无派系对象——按文本命中在场商队 session 判抑制
            // （「绮罗隐居乡 商队正走向市场」「支付了摊位费：250 白银」= 场内噪声；
            //  命中派系名 + 「离开」字样 = 道别，放行并闭会话）
            if (!VisitorSessions.TouchByText(text, EventWeight.Minor)) return;

            // P0 修复：天气/日常通知（暴雨等）走 Messages（非信件）——被软 CD 挡会直接丢弃
            //   （无队列无合并）→「没反应」。改走信件合并窗口：首条立即单发知会，被软 CD
            //   挡时 10 秒内合并批量播报，不再丢。
            EnqueueMerged("消息:" + notifyText, "消息", notifyText, EventWeight.Minor);
        }

        // ══════════════════════════════════════════════
        //  常识沉淀：昨日流水每日 AI 结算（断言层）
        // ══════════════════════════════════════════════

        /// <summary>游戏日翻篇时调度（force=true = 网页台手动结算当天，跳过量门槛与幂等键）。</summary>
        private void ScheduleKnowledgeSettlement(int day, bool force = false)
        {
            RimTalkWatcherSettings s = GetSettings();
            if (s == null || !s.enableKnowledgeAi || !s.enableWebConsole) return; // plus 关闭=轻模式：无常识 AI 调用（结算/巩固整条管线停摆）
            if (_settlementPendingDay != -999) return; // 已有待办（单槽：先到先结，更晚的翻篇并入下一轮）
            if (force || ColonyKnowledge.ShouldSettle(day, SettlementMinEntries))
            {
                _settlementPendingDay = day;
                if (IsDebug()) Log.Message("[RimTalkWatcher] 常识结算已调度：第 " + day + " 天流水" + (force ? "（网页台手动）" : ""));
            }
        }

        /// <summary>发射结算请求：借单 in-flight 槽位（B 方案：一律自直连，不进 RimTalk 桥）。
        /// 结算不抢戏——AI 忙时挂起待办，评论优先；发射后清调度标记（失败等下次日翻篇再结，防卡死重试）。</summary>
        private void StartKnowledgeSettlement(int day, bool forced = false)
        {
            _settlementPendingDay = -999;
            string userMsg = ColonyKnowledge.BuildSettlementUserMsg(day);
            if (string.IsNullOrEmpty(userMsg)) return;

            object req = AICaller.StartQuery(ColonyKnowledge.SettlementSystemPrompt, userMsg, 250);
            if (req == null)
            {
                if (IsDebug()) Log.Message("[RimTalkWatcher] 常识结算请求被拒（API 配置问题）：第 " + day + " 天流水放弃结算");
                return;
            }

            _isAiBusy = true;
            _pendingAsyncResult = req;
            _pendingKind = 1;
            _pendingSettlementDay = day;
            _settlementForced = forced;
            _pendingNarratorName = ""; // 结算不显示
            _traceEntry = HandoffTrace.Begin("常识结算", "第 " + day + " 天流水", "", userMsg, ColonyKnowledge.SettlementSystemPrompt.Length, null);
            _requestStartTick = Find.TickManager.TicksGame;
            if (IsDebug()) Log.Message("[RimTalkWatcher] 常识结算请求已发出（第 " + day + " 天流水）");
        }

        /// <summary>矛盾巩固请求（借结算管线同款 in-flight 槽位）：无互斥组只记账不发射（零 token）。</summary>
        private void StartConsolidation(int settledDay)
        {
            _lastConsolidateDay = settledDay;
            List<ColonyKnowledge.ConsolidationGroup> groups = ColonyKnowledge.FindContradictions();
            if (groups == null) return;
            string userMsg = ColonyKnowledge.BuildConsolidationUserMsg(groups);
            if (string.IsNullOrEmpty(userMsg)) return;

            object req = AICaller.StartQuery(ColonyKnowledge.SettlementSystemPrompt, userMsg, 200);
            if (req == null)
            {
                if (IsDebug()) Log.Message("[RimTalkWatcher] 常识巩固请求被拒（API 配置问题）");
                return;
            }

            _isAiBusy = true;
            _pendingAsyncResult = req;
            _pendingKind = 2;
            _consolidateGroups = groups;
            _pendingNarratorName = "";
            _traceEntry = HandoffTrace.Begin("常识巩固", groups.Count + " 组互斥断言", "", userMsg, ColonyKnowledge.SettlementSystemPrompt.Length, null);
            _requestStartTick = Find.TickManager.TicksGame;
            if (IsDebug()) Log.Message("[RimTalkWatcher] 常识巩固请求已发出：" + groups.Count + " 组");
        }

        // ══════════════════════════════════════════════
        //  网页导演台（Phase B）：状态快照 + 命令执行
        // ══════════════════════════════════════════════

        /// <summary>发布状态快照给导演台（主线程 30 tick 一次；IO 线程只回缓存串）。
        /// 真实时间 ≥250ms 节流：高倍速 30 tick ≪ 0.5s，避免每帧拼大 JSON 字符串。</summary>
        private void PublishDirectorState()
        {
            try
            {
                int nowMs = Environment.TickCount;
                if (nowMs - _lastStatePublishMs < 250) return;
                NarratorMood.Decay(); // 情绪向中性衰减（与发布同节奏只是蹭节流，不能跟着观众暂停）
                if (!DirectorServer.ViewerActive) return; // 无人观看：跳过 10~30KB JSON 拼装（零收益空转）
                _lastStatePublishMs = nowMs;
                if (_anchorWorld.Length == 0) RefreshAnchor(); // 判定点首采（此后低频刷，快照只读缓存）
                DirectorServer.PublishState(BuildStateJson());
            }
            catch { } // 快照失败不让游戏炸
        }

        /// <summary>
        /// 导演台心跳（Harmony：Verse.Root.Update postfix）——暂停时 WorldComponentTick 停跑，
        /// 快照停更、命令积压；Root.Update 在暂停时仍每帧执行，这里补上暂停态的消费与发布。
        /// 主菜单（无 Game/World）不再静默停更：发布轻量 menu 快照（第 14 轮），
        /// 前端据此区分「回主菜单」（1245 页锁屏）与「游戏进程关闭」（离线幕）。
        /// </summary>
        public static void DirectorPulse()
        {
            try
            {
                if (!DirectorServer.Running) return;
                WorldComp_Watcher comp = null;
                try { comp = Current; } catch { }
                bool inGame = false;
                try { inGame = Verse.Current.Game != null && Find.World != null; } catch { }
                if (comp == null || !inGame)
                {
                    // 主菜单/加载过渡：不碰游戏对象，只发 menu 快照 + 消费主菜单安全命令
                    ProcessMenuCommands();
                    PublishMenuState();
                    return;
                }
                comp.ProcessDirectorCommands(); // 暂停时也消费命令（hint/say/set 都能即时生效）
                comp.RefreshDetectedNarrator(); // 叙事者自动跟随（def 引用比较，零分配；暂停时也跟随）
                comp.PollDiagTest();   // 接通测试轮询（独立请求，暂停时也照常收结果）
                comp.PollFlowWatch();  // 全流程观察器真实时间兜底（暂停时 tick 超时不走）
                int nowMs = Environment.TickCount;
                if (nowMs - _lastStatePublishMs >= 500) // 心跳发布节流放宽到 0.5s
                {
                    // 历法预热（第 15 轮）：暂停时事件不登记、Stamp 不跑，cal 块靠这里跟上
                    try { CalendarCompat.Warm(Find.TickManager != null ? Find.TickManager.TicksGame : 0); } catch { }
                    comp.PublishDirectorState();
                }
            }
            catch { }
        }

        // ── 主菜单态（第 14 轮）────────────────────────────────
        // menu 快照 ~200B（vs 游戏内 10~30KB），1s 节流 + ViewerActive 门（无人观看不拼装）。
        // sess 沿用进程级 WebSessionId——回主菜单不触发前端 reboot reload。
        private static int _lastMenuPublishMs = -100000;
        private static string _menuAckJson = "[]"; // 主菜单命令回执（最近 8 条，前端按 seq 对账）
        private static readonly List<AckEntry> _menuAcks = new List<AckEntry>();

        private static void PublishMenuState()
        {
            try
            {
                int nowMs = Environment.TickCount;
                if (nowMs - _lastMenuPublishMs < 1000) return;
                if (!DirectorServer.ViewerActive) return;
                _lastMenuPublishMs = nowMs;
                StringBuilder sb = new StringBuilder(320);
                sb.Append("{\"menu\":true,\"sess\":\"").Append(WebSessionId)
                  .Append("\",\"ver\":\"").Append(RimTalkWatcherMod.ModVersion)
                  // 锚点沿用游戏内缓存（回主菜单不清）——右上角判定点在菜单态也可见
                  .Append("\",\"anchor\":{\"world\":\"").Append(JsonUtil.Escape(_anchorWorld))
                  .Append("\",\"save\":\"").Append(JsonUtil.Escape(_anchorSave))
                  .Append("\",\"key\":\"").Append(JsonUtil.Escape(_anchorKey))
                  .Append("\",\"map\":\"").Append(JsonUtil.Escape(_anchorMap))
                  .Append("\",\"maps\":").Append(_anchorMaps)
                  // 历法缓存沿用（回主菜单不清）——menu 态锚点 tooltip 也能显示历法
                  .Append("},\"cal\":{\"k\":").Append(CalendarCompat.Kind)
                  .Append(",\"d\":").Append(CalendarCompat.Days)
                  .Append("},\"acks\":").Append(_menuAckJson).Append("}");
                DirectorServer.PublishState(sb.ToString());
            }
            catch { }
        }

        /// <summary>主菜单安全命令白名单：只有不碰游戏对象的指令（pause/resume/chmute/clearhint）
        /// 在主菜单放行；其余（say/learn/set…）回明确拒绝，前端 toast 可见，不再静默丢失。</summary>
        private static void ProcessMenuCommands()
        {
            string raw;
            while (DirectorServer.TryDequeue(out raw))
            {
                string cmd = ExtractJsonField(raw, "cmd");
                bool ok = false; string reason = "主菜单中：该命令需要游戏内才能执行";
                if (cmd == "pause") { SpeechPaused = true; ok = true; reason = null; }
                else if (cmd == "resume") { SpeechPaused = false; ok = true; reason = null; }
                else if (cmd == "chmute")
                {
                    string ch = ExtractJsonField(raw, "channel");
                    if (ch == "narrator" || ch == "battle" || ch == "ambient" || ch == "meta")
                    {
                        if (ExtractJsonField(raw, "on") == "true") MutedChannels.Add(ch);
                        else MutedChannels.Remove(ch);
                        ok = true; reason = null;
                    }
                    else reason = "未知通道：" + ch;
                }
                else if (cmd == "clearhint") { _directorHint = null; _directorHintTarget = "any"; ok = true; reason = null; }
                AckMenu(AckSeq(raw), ok, reason);
            }
        }

        private static void AckMenu(int seq, bool ok, string reason)
        {
            _menuAcks.Add(new AckEntry { Seq = seq, Ok = ok, Reason = reason ?? "" });
            while (_menuAcks.Count > 8) _menuAcks.RemoveAt(0);
            StringBuilder sb = new StringBuilder(128);
            sb.Append("[");
            for (int i = 0; i < _menuAcks.Count; i++)
            {
                if (i > 0) sb.Append(",");
                sb.Append("{\"seq\":").Append(_menuAcks[i].Seq)
                  .Append(",\"ok\":").Append(_menuAcks[i].Ok ? "true" : "false")
                  .Append(",\"reason\":\"").Append(JsonUtil.Escape(_menuAcks[i].Reason)).Append("\"}");
            }
            sb.Append("]");
            _menuAckJson = sb.ToString();
            DirectorServer.CompleteAck(seq, ok, reason);
        }

        /// <summary>状态快照 JSON（全部主线程拼装；字符串一律 JsonUtil.Escape）。</summary>
        private string BuildStateJson()
        {
            int day = 0;
            try { day = RimWorld.GenDate.DaysPassed; } catch { }
            int curTick = 0;
            try { curTick = Find.TickManager.TicksGame; } catch { }
            RimTalkWatcherSettings s = GetSettings();
            int mode = s != null ? s.narratorMode : 0;
            string customName = s != null ? s.customName : "观察者";

            StringBuilder sb = new StringBuilder(6144);
            sb.Append("{");
            sb.Append("\"day\":").Append(day).Append(",");
            sb.Append("\"sess\":\"").Append(WebSessionId).Append("\",");
            sb.Append("\"ver\":\"").Append(RimTalkWatcherMod.ModVersion).Append("\",");
            sb.Append("\"menu\":false,");
            // 判定点（第 14 轮 / 第 16 轮）：主世界=锚点（同世界不同档位/自动存档/多地图/换家归一），
            // 存档名=当前档位标签，map/maps=当前地图视角（仅展示，不参与身份）
            sb.Append("\"anchor\":{\"world\":\"").Append(JsonUtil.Escape(_anchorWorld))
              .Append("\",\"save\":\"").Append(JsonUtil.Escape(_anchorSave))
              .Append("\",\"key\":\"").Append(JsonUtil.Escape(_anchorKey))
              .Append("\",\"map\":\"").Append(JsonUtil.Escape(_anchorMap))
              .Append("\",\"maps\":").Append(_anchorMaps).Append("},");
            // 历法块（第 15 轮）：k=布局（0 原版/1 FullYear/2 B98）、d=年长。
            // 前端 gameCal 据此选渲染式；没装历法 mod 恒 {k:0,d:60}（零影响）。
            sb.Append("\"cal\":{\"k\":").Append(CalendarCompat.Kind)
              .Append(",\"d\":").Append(CalendarCompat.Days).Append("},");
            sb.Append("\"paused\":").Append(SpeechPaused ? "true" : "false").Append(",");
            sb.Append("\"busy\":").Append(_isAiBusy ? "true" : "false").Append(",");
            sb.Append("\"pending\":\"").Append(JsonUtil.Escape(_pendingNarratorName)).Append("\",");
            sb.Append("\"narrator\":\"").Append(JsonUtil.Escape(NarratorHelper.GetDisplayName(mode, customName, _detectedNarrator))).Append("\",");
            // 兴趣归一化 0-100（v0.6.38）：内部口径是 0-4，网页 TL.01 曲线与监护仪公式都按 0-100 设计，
            // 旧快照发 0-4 = 兴趣项近乎无效。顶栏 INTEREST 与曲线从「原始分」变「百分比」——展示更直读。
            sb.Append("\"interest\":").Append((CurrentInterest() / InterestMaxScore * 100f)
                .ToString("F1", System.Globalization.CultureInfo.InvariantCulture)).Append(",");
            // 危机（v0.6.38）：监护仪判据挪到服务端算——
            //   ① Critical 级警报（红脉冲：正在发生的事故，非常驻待办）；
            //   ② 最近 15000 tick（6 游戏小时）内有过 Major 事件。
            // 旧网页判据「alerts>0 或时间线头条 Major」会把常驻待办/全天前的旧大事永久当危机 → 心率恒 80。
            bool vitalsCrisis = (curTick - _lastMajorTick <= 15000) || AlertTracker.CriticalCount() > 0;
            sb.Append("\"crisis\":").Append(vitalsCrisis ? "true" : "false").Append(",");

            // ── 沉默诊断：导演台能回答「他为什么还不说话」──
            sb.Append("\"silence\":").Append(BuildSilenceJson(curTick, s)).Append(",");
            sb.Append("\"lastCommentAgoSec\":").Append(_lastCommentTick > -99999
                ? ((curTick - _lastCommentTick) / 60f).ToString("F0", System.Globalization.CultureInfo.InvariantCulture)
                : "-1").Append(",");

            // ── 情绪基调 + 焦点 ──
            sb.Append("\"mood\":{\"v\":").Append(NarratorMood.Valence.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))
               .Append(",\"a\":").Append(NarratorMood.Arousal.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))
               .Append(",\"manual\":").Append(NarratorMood.Manual ? "true" : "false")
               .Append(",\"baseV\":").Append(NarratorMood.BaseV.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))
               .Append(",\"baseA\":").Append(NarratorMood.BaseA.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)).Append("},");
            sb.Append("\"focus\":\"").Append(JsonUtil.Escape(TopicHeat.FocusName)).Append("\",");
            sb.Append("\"hintTarget\":\"").Append(JsonUtil.Escape(_directorHintTarget)).Append("\",");
            sb.Append("\"hintPending\":\"").Append(JsonUtil.Escape(
                _directorHint != null && _directorHint.Length > 120 ? _directorHint.Substring(0, 120) + "…" : _directorHint)).Append("\",");
            sb.Append("\"channels\":{\"narrator\":").Append(MutedChannels.Contains("narrator") ? "true" : "false")
               .Append(",\"battle\":").Append(MutedChannels.Contains("battle") ? "true" : "false")
               .Append(",\"ambient\":").Append(MutedChannels.Contains("ambient") ? "true" : "false")
               .Append(",\"meta\":").Append(MutedChannels.Contains("meta") ? "true" : "false").Append("},");

            // ── 主题热度（固定全量话题 + 静音标记：可对零热度话题预防性静音）──
            sb.Append("\"topics\":[");
            List<KeyValuePair<string, float>> heats = TopicHeat.HeatSnapshot();
            Dictionary<string, float> heatMap = new Dictionary<string, float>();
            for (int i = 0; i < heats.Count; i++) heatMap[heats[i].Key] = heats[i].Value;
            string[] allTopics = { "Battle", "Medical", "Food", "Apparel", "Research", "Social" };
            bool firstTopic = true;
            for (int i = 0; i < allTopics.Length; i++)
            {
                float h;
                if (!heatMap.TryGetValue(allTopics[i], out h)) h = 0f;
                CommentTopic t;
                bool muted = false;
                try { if (Enum.TryParse(allTopics[i], out t)) muted = TopicHeat.IsMuted(t); } catch { }
                if (!firstTopic) sb.Append(",");
                firstTopic = false;
                sb.Append("{\"n\":\"").Append(allTopics[i])
                   .Append("\",\"h\":").Append(h.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))
                   .Append(",\"muted\":").Append(muted ? "true" : "false").Append("}");
            }
            sb.Append("],");

            // ── 感知面板：叙事者眼中的殖民地（快照缓存 250 tick 一采，零额外遍历）──
            sb.Append("\"colony\":{");
            if (_hasCachedSnapshot)
            {
                ColonySnapshot snap = _cachedSnapshot;
                sb.Append("\"population\":").Append(snap.population)
                   .Append(",\"prisoners\":").Append(snap.prisoners)
                   .Append(",\"tamed\":").Append(snap.tamedAnimals)
                   .Append(",\"wild\":").Append(snap.wildAnimals)
                   .Append(",\"armed\":").Append(snap.armedPawns)
                   .Append(",\"wealth\":\"").Append(JsonUtil.Escape(snap.wealthTier)).Append("\",")
                   .Append("\"food\":\"").Append(JsonUtil.Escape(snap.foodTier)).Append("\",")
                   .Append("\"season\":\"").Append(JsonUtil.Escape(snap.season)).Append("\",")
                   .Append("\"hour\":").Append(snap.hour)
                   .Append(",\"temp\":\"").Append(JsonUtil.Escape(NaturalDesc.Temperature(snap.temperature))).Append("\",");
                sb.Append("\"keyPawns\":\"");
                if (snap.keyPawns != null)
                {
                    bool first = true;
                    for (int i = 0; i < snap.keyPawns.Count; i++)
                    {
                        if (snap.keyPawns[i] == null) continue;
                        if (!first) sb.Append("、");
                        try
                        {
                            string lbl = snap.keyPawns[i].LabelShortCap;
                            sb.Append(JsonUtil.Escape(lbl));
                            DirectorCurator.RegisterEntity(lbl); // 快照关键小人 → 实体注册表
                            first = false;
                        }
                        catch { }
                    }
                }
                sb.Append("\"");
            }
            sb.Append("},");
            sb.Append("\"alerts\":").Append(AlertTracker.ActiveCount()).Append(",");
            sb.Append("\"visits\":").Append(VisitorSessions.OpenCount).Append(","); // 在场商队/访客会话数（第 33 轮诊断）
            // 任务簿（v0.6.34）：新/可接/进行中/即将过期/已过期 + 每个 Quest.id 的查看次数。
            // 纯静态账本拼装；最多 40 条（活任务优先），前端只读。
            sb.Append("\"quests\":").Append(QuestLedger.BuildJson(curTick, 40)).Append(",");
            // AI 来源（v0.6.36）：跟随 RimTalk 自动继承（provider/model 随 RimTalk 设置实时对账），
            // 或自定义直连覆盖。只发布展示值，密钥永不出游戏。
            sb.Append("\"ai\":{\"src\":\"").Append(RimSettingsReader.CustomApiActive ? "custom" : "follow")
              .Append("\",\"provider\":\"").Append(JsonUtil.Escape(RimSettingsReader.Provider ?? ""))
              .Append("\",\"model\":\"").Append(JsonUtil.Escape(RimSettingsReader.Model ?? ""))
              .Append("\",\"ok\":").Append(RimSettingsReader.HasValidConfig ? "true" : "false")
              .Append(",\"sum\":\"").Append(JsonUtil.Escape(RimSettingsReader.Summary ?? ""))
              .Append("\"},");

            // ── 词条候选（游戏查表）：势力关系 + 关键小人性格——网页台玩家挑着记入常识 ──
            sb.Append("\"codex\":{\"factions\":[");
            try
            {
                Faction pf = Faction.OfPlayer;
                if (pf != null && Find.FactionManager != null)
                {
                    int fCount = 0;
                    foreach (Faction f in Find.FactionManager.AllFactionsListForReading)
                    {
                        if (f == pf || f.temporary || fCount >= 6) continue;
                        string rel;
                        if (f.HostileTo(pf)) rel = "敌对";
                        else if (f.PlayerRelationKind == FactionRelationKind.Ally) rel = "盟友";
                        else rel = "中立";
                        // 好感度实抓（RimWorld 派系关系数值；1.6/1.7 差异走防御）
                        int gw = 0;
                        try { gw = f.PlayerGoodwill; } catch { }
                        if (fCount > 0) sb.Append(",");
                        sb.Append("{\"n\":\"").Append(JsonUtil.Escape(f.Name)).Append("\",\"r\":\"").Append(rel)
                           .Append("\",\"g\":").Append(gw).Append("}");
                        fCount++;
                    }
                }
            }
            catch { }
            sb.Append("],\"pawns\":[");
            // 角色候选（用户定调 2026-11-26 第二轮：恢复采样；卡上带势力归属——
            // 玩家派系直接标"殖民者"；其余势力名取 pawn.Faction，关系色按常识库判定
            // （KCat=势力 的断言），常识库没记过再用游戏关系兜底）
            const bool IncludePawnCandidates = true;
            try
            {
                if (IncludePawnCandidates && _hasCachedSnapshot && _cachedSnapshot.keyPawns != null)
                {
                    int pCount = 0;
                    foreach (Pawn kp in _cachedSnapshot.keyPawns)
                    {
                        if (kp == null || kp.Dead || pCount >= 3) continue;
                        string traits = DirectorCodex.PawnTraitsLine(kp);
                        if (string.IsNullOrEmpty(traits)) continue;
                        string fname = null, rel = null;
                        try
                        {
                            Faction kf = kp.Faction;
                            if (kf != null)
                            {
                                if (kf.IsPlayer) { fname = "殖民者"; rel = "殖民者"; }
                                else
                                {
                                    fname = kf.Name;
                                    rel = ColonyKnowledge.FactionRelOf(fname);
                                    if (rel == null)
                                    {
                                        Faction pf = Faction.OfPlayer;
                                        if (pf != null && kf.HostileTo(pf)) rel = "敌对";
                                        else if (kf.PlayerRelationKind == FactionRelationKind.Ally) rel = "盟友";
                                        else rel = "中立";
                                    }
                                }
                            }
                        }
                        catch { }
                        if (pCount > 0) sb.Append(",");
                        sb.Append("{\"n\":\"").Append(JsonUtil.Escape(kp.LabelShortCap)).Append("\",\"t\":\"").Append(JsonUtil.Escape(traits)).Append("\"");
                        if (fname != null)
                            sb.Append(",\"f\":\"").Append(JsonUtil.Escape(fname))
                               .Append("\",\"r\":\"").Append(JsonUtil.Escape(rel)).Append("\"");
                        sb.Append("}");
                        pCount++;
                    }
                }
            }
            catch { }
            sb.Append("]},");

            // ── 事件时间线（最近 60 条，最新在前）──
            sb.Append("\"jtotal\":").Append(EventJournal.Count).Append(",");
            // 回收站（撤回闭环；环形 30 条）
            sb.Append("\"trash\":[");
            List<KnowledgeEntry> trash = ColonyKnowledge.TrashItems;
            for (int i = 0; i < trash.Count; i++)
            {
                KnowledgeEntry e = trash[i];
                if (i > 0) sb.Append(",");
                sb.Append("{\"text\":\"").Append(JsonUtil.Escape(e.Text))
                   .Append("\",\"kc\":\"").Append(JsonUtil.Escape(e.KCat))
                   .Append("\",\"kn\":\"").Append(JsonUtil.Escape(e.KName))
                   .Append("\",\"origin\":\"").Append(JsonUtil.Escape(e.Origin)).Append("\"}");
            }
            sb.Append("],");
            sb.Append("\"journal\":[");
            List<JournalEvent> recent = EventJournal.Recent(60);
            for (int i = 0; i < recent.Count; i++)
            {
                JournalEvent e = recent[i];
                if (i > 0) sb.Append(",");
                sb.Append("{\"d\":").Append(e.Day)
                   .Append(",\"w\":\"").Append(JsonUtil.Escape(e.Weight))
                   .Append("\",\"t\":\"").Append(JsonUtil.Escape(e.Topic))
                   .Append("\",\"text\":\"").Append(JsonUtil.Escape(e.Text))
                   .Append("\",\"pawns\":\"").Append(JsonUtil.Escape(e.Pawns))
                   .Append("\",\"c\":\"").Append(JsonUtil.Escape(e.Category))
                   .Append("\",\"g\":\"").Append(JsonUtil.Escape(DirectorCodex.MatchFirst(e.Text)))
                   // 双时间 + 标记（第 14 轮）：r=现实 Unix ms（0=旧存档无记录）；y/q/dq=年/季/季内日；
                   // src 仅回档点/加载点标记条目携带（普通事件不带，省流）
                   .Append("\",\"r\":").Append(e.RealMs)
                   .Append(",\"y\":").Append(e.Year)
                   .Append(",\"q\":").Append(e.Quadrum)
                   .Append(",\"dq\":").Append(e.DayOfQuadrum);
                // ck=条目登记时的历法布局（第 15 轮）：仅非原版条目携带（省流；
                // 缺省 0=原版，旧存档条目天然兼容）。跨历法读档旧条目按登记时历法解读。
                if (e.CalKind != 0) sb.Append(",\"ck\":").Append(e.CalKind);
                if (e.Source == "rewind" || e.Source == "load")
                    sb.Append(",\"src\":\"").Append(e.Source).Append("\"");
                sb.Append("}");
            }
            sb.Append("],");

            // ── 常识库 ──
            sb.Append("\"knowledge\":[");
            List<KnowledgeEntry> items = ColonyKnowledge.Items;
            for (int i = 0; i < items.Count; i++)
            {
                KnowledgeEntry e = items[i];
                bool faded = e.Decay != KDecay.Scar && !e.Pinned && (day - e.LastDay) > ColonyKnowledge.ArchiveDays;
                if (i > 0) sb.Append(",");
                sb.Append("{\"text\":\"").Append(JsonUtil.Escape(e.Text))
                   .Append("\",\"first\":").Append(e.FirstDay)
                   .Append(",\"last\":").Append(e.LastDay)
                   .Append(",\"topic\":\"").Append(JsonUtil.Escape(e.Topic))
                   .Append("\",\"policy\":\"").Append(e.Policy)
                   .Append("\",\"decay\":\"").Append(e.Decay)
                   .Append("\",\"rein\":").Append(e.Reinforce)
                   .Append(",\"ment\":").Append(e.Mentions)
                   .Append(",\"m\":").Append(e.Merged)
                   .Append(",\"kc\":\"").Append(JsonUtil.Escape(e.KCat))
                   .Append("\",\"kn\":\"").Append(JsonUtil.Escape(e.KName))
                   .Append("\",\"origin\":\"").Append(JsonUtil.Escape(e.Origin))
                   .Append("\",\"src\":\"").Append(JsonUtil.Escape(e.SrcEvent))
                   .Append("\",\"corr\":").Append(e.Corrected ? "true" : "false")
                   .Append(",\"hid\":").Append(e.Hidden ? "true" : "false")
                   .Append(",\"pin\":").Append(e.Pinned ? "true" : "false")
                   .Append(",\"pnd\":").Append(e.Pending ? "true" : "false")
                   .Append(",\"sc\":").Append(e.Scope)
                   .Append(",\"mod\":\"").Append(JsonUtil.Escape(e.ModId)).Append("\"")
                   // 第 21 轮：工坊 ID 副键 + 人可读 mod 名（在场才带 mn，省流；卸载后前端回退 mod 键+ws）
                   .Append(",\"ws\":\"").Append(JsonUtil.Escape(e.WsId)).Append("\"");
                if (!string.IsNullOrEmpty(e.ModId) && e.ModId != "core")
                {
                    string mn = ModGate.NameOf(e.ModId);
                    if (!string.IsNullOrEmpty(mn))
                        sb.Append(",\"mn\":\"").Append(JsonUtil.Escape(mn)).Append("\"");
                }
                sb.Append(",\"faded\":").Append(faded ? "true" : "false").Append("}");
            }
            sb.Append("],");

            // ── 评论史 ──
            sb.Append("\"comments\":[");
            for (int i = 0; i < _commentHistory.Count; i++)
            {
                if (i > 0) sb.Append(",");
                sb.Append("\"").Append(JsonUtil.Escape(_commentHistory[i])).Append("\"");
            }
            sb.Append("],");

            // ── 记忆质量自评（会话级）：注入 N 条 / 命中 M 条（AI 回复真的提到）──
            int injT, hitT, recC;
            ColonyKnowledge.Stats(out injT, out hitT, out recC);
            sb.Append("\"kstats\":{\"inj\":").Append(injT)
               .Append(",\"hit\":").Append(hitT)
               .Append(",\"recall\":").Append(recC).Append("},");

            // ── 命令回执（ack 协议）：acks 数组按插入序（旧→新）回传最近 32 条，
            //    前端按 seq 精确对账；ack 单条字段保留最新一条（旧版前端兼容）。 ──
            sb.Append("\"acks\":[");
            int ackStart = (_ackRingPos - _ackCount + AckRingSize) % AckRingSize;
            for (int i = 0; i < _ackCount; i++)
            {
                AckEntry e = _ackRing[(ackStart + i) % AckRingSize];
                if (i > 0) sb.Append(",");
                sb.Append("{\"seq\":").Append(e.Seq)
                   .Append(",\"ok\":").Append(e.Ok ? "true" : "false")
                   .Append(",\"reason\":\"").Append(JsonUtil.Escape(e.Reason)).Append("\"}");
            }
            sb.Append("],");
            if (_ackCount > 0)
            {
                AckEntry last = _ackRing[(ackStart + _ackCount - 1) % AckRingSize];
                sb.Append("\"ack\":{\"seq\":").Append(last.Seq)
                   .Append(",\"ok\":").Append(last.Ok ? "true" : "false")
                   .Append(",\"reason\":\"").Append(JsonUtil.Escape(last.Reason)).Append("\"},");
            }
            else
            {
                sb.Append("\"ack\":{\"seq\":-1,\"ok\":true,\"reason\":\"\"},");
            }

            // ── mod 设置（网页可读；可写子集走 set 命令——白名单在 ApplySetting）──
            sb.Append("\"settings\":{");
            if (s != null)
            {
                sb.Append("\"globalCooldownMinSec\":").Append(s.globalCooldownMinSec)
                   .Append(",\"globalCooldownSec\":").Append(s.globalCooldownSec)
                   .Append(",\"sameEventCooldownMin\":").Append(s.sameEventCooldownMin)
                   .Append(",\"ambientIntervalSec\":").Append(s.ambientIntervalSec)
                   .Append(",\"attentionToPawns\":").Append(s.attentionToPawns)
                   .Append(",\"enableAmbient\":").Append(s.enableAmbient ? "true" : "false")
                   .Append(",\"enableMetaComments\":").Append(s.enableMetaComments ? "true" : "false")
                   .Append(",\"enableKnowledge\":").Append(s.enableKnowledge ? "true" : "false")
                   .Append(",\"enableKnowledgeAi\":").Append(s.enableKnowledgeAi ? "true" : "false")
                   .Append(",\"enableTts\":").Append(s.enableTts ? "true" : "false")
                   .Append(",\"debugMode\":").Append(s.debugMode ? "true" : "false")
                   .Append(",\"narratorMode\":").Append(s.narratorMode)
                   .Append(",\"displayMode\":").Append(s.displayMode)
                   .Append(",\"enableDialogue\":").Append(s.enableDialogue ? "true" : "false")
                   .Append(",\"enablePet\":").Append(s.enablePet ? "true" : "false")
                   .Append(",\"useCustomApi\":").Append(s.useCustomApi ? "true" : "false")
                   .Append(",\"customName\":\"").Append(JsonUtil.Escape(s.customName)).Append("\"")
                   .Append(",\"customPersonality\":\"").Append(JsonUtil.Escape(s.customPersonality)).Append("\"")
                   .Append(",\"greetMorning\":\"").Append(JsonUtil.Escape(s.greetMorning)).Append("\"")
                   .Append(",\"greetNoon\":\"").Append(JsonUtil.Escape(s.greetNoon)).Append("\"")
                   .Append(",\"greetEvening\":\"").Append(JsonUtil.Escape(s.greetEvening)).Append("\"")
                   .Append(",\"outputLang\":\"").Append(JsonUtil.Escape(s.outputLang)).Append("\"")
                   .Append(",\"showCustomPersonality\":").Append(s.showCustomPersonality ? "true" : "false")
                   // TTS 区（网页 07 页镜像：音量/语速/云端引擎；密钥只发「是否已配置」布尔，原文不出游戏）
                   .Append(",\"ttsVolume\":").Append(s.ttsVolume.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture))
                   .Append(",\"ttsRateOffset\":").Append(s.ttsRateOffset)
                   .Append(",\"cloudTtsEnabled\":").Append(s.cloudTtsEnabled ? "true" : "false")
                   .Append(",\"cloudEndpoint\":\"").Append(JsonUtil.Escape(s.cloudEndpoint)).Append("\"")
                   .Append(",\"cloudVoiceId\":\"").Append(JsonUtil.Escape(s.cloudVoiceId)).Append("\"")
                   .Append(",\"cloudKeySet\":").Append(string.IsNullOrEmpty(s.CloudApiKeyGet()) ? "false" : "true")
                   // 自定义 API 区（端点/模型可镜像可写；密钥同样只发布尔）
                   .Append(",\"customApiEndpoint\":\"").Append(JsonUtil.Escape(s.customApiEndpoint)).Append("\"")
                   .Append(",\"customApiModel\":\"").Append(JsonUtil.Escape(s.customApiModel)).Append("\"")
                   .Append(",\"customApiKeySet\":").Append(string.IsNullOrEmpty(s.CustomApiKeyGet()) ? "false" : "true")
                   // 游戏叙事者只读镜像（PERSONA 分区 mode 0/1 显示：名字+简介原文）
                   .Append(",\"detectedNarrator\":\"").Append(JsonUtil.Escape(_detectedNarrator)).Append("\"")
                   .Append(",\"storytellerDesc\":\"").Append(JsonUtil.Escape(GetStorytellerDesc())).Append("\"");
            }
            // 语言诱导预览（只读）：人格标记（诱导=改这个标记）+ 请求末尾的诱导规则原文
            sb.Append(",\"langRule\":\"").Append(JsonUtil.Escape(
                "人格语言标记：" + OutputLanguage.EffectiveMarker()
                + "\n" + OutputLanguage.ReplyRule().TrimStart())).Append("\"");
            sb.Append("}");
            // ── 诊断结果槽（网页 07 页 DIAGNOSTICS 分区：config/test/flow 三命令的结果回传）──
            sb.Append(",\"diag\":{\"kind\":\"").Append(JsonUtil.Escape(_diagKind))
               .Append("\",\"ok\":").Append(_diagOk ? "true" : "false")
               .Append(",\"text\":\"").Append(JsonUtil.Escape(_diagText))
               .Append("\",\"at\":").Append(_diagAtMs)
               .Append(",\"testing\":").Append(_diagTestReq != null ? "true" : "false")
               .Append(",\"flowing\":").Append(_flowWatch ? "true" : "false").Append("}");
            // ── 语义过滤词（网页设置页可读可写——EventSemantics 分类三组规则，semset 命令写回）──
            sb.Append(",\"sem\":").Append(EventSemantics.BuildJson());

            // ── 次元壁 v2（网页 06 页）：两边状态 + 小约定 + 墙外发言 + 隔窗聊天（全部会话内）──
            sb.Append(",\"wall\":{");
            sb.Append("\"real\":\"").Append(DateTime.Now.ToString("HH:mm")).Append("\",");
            sb.Append("\"sessMin\":").Append((int)(DateTime.Now - _sessionStartRealTime).TotalMinutes).Append(",");
            sb.Append("\"presence\":\"").Append(_presence).Append("\",");
            sb.Append("\"presPause\":").Append(_presencePaused ? "true" : "false").Append(",");
            sb.Append("\"perm\":").Append(s != null ? s.wallPermeability : 3).Append(",");
            sb.Append("\"metaOn\":").Append(s != null && s.enableMetaComments ? "true" : "false").Append(",");
            sb.Append("\"metaMuted\":").Append(MutedChannels.Contains("meta") ? "true" : "false").Append(",");
            // 作息面板（她的导演安排上墙）：今天已发的问候段 + 时长提醒已到档
            string greetDone = "";
            string today = DateTime.Now.ToString("yyyyMMdd");
            foreach (string k in _metaGreetDone)
            {
                if (!k.StartsWith(today, StringComparison.Ordinal)) continue;
                greetDone += (greetDone == "" ? "" : "|") + k.Substring(today.Length + 1);
            }
            sb.Append("\"greetDone\":\"").Append(greetDone).Append("\",");
            sb.Append("\"playMile\":").Append(_lastPlaytimeMilestone).Append(",");
            sb.Append("\"reminders\":[");
            for (int i = 0; i < _reminders.Count; i++)
            {
                WallReminder r = _reminders[i];
                if (i > 0) sb.Append(",");
                sb.Append("{\"id\":").Append(r.Id)
                   .Append(",\"tx\":\"").Append(JsonUtil.Escape(r.Text))
                   .Append("\",\"min\":").Append((int)Math.Max(0, (r.Due - DateTime.Now).TotalMinutes))
                   .Append(",\"fired\":").Append(r.Fired ? "true" : "false").Append("}");
            }
            sb.Append("],\"mlog\":[");
            for (int i = _wallLog.Count - 1; i >= 0; i--) // 最新在前（与其余列表同向）
            {
                if (i < _wallLog.Count - 1) sb.Append(",");
                sb.Append("{\"t\":\"").Append(JsonUtil.Escape(_wallLog[i].Time))
                   .Append("\",\"k\":\"").Append(JsonUtil.Escape(_wallLog[i].Kind))
                   .Append("\",\"tx\":\"").Append(JsonUtil.Escape(_wallLog[i].Text)).Append("\"}");
            }
            sb.Append("],\"chat\":[");
            for (int i = _wallChat.Count - 1; i >= 0; i--) // 最新在前；前端反转为时间正序气泡
            {
                if (i < _wallChat.Count - 1) sb.Append(",");
                sb.Append("{\"t\":\"").Append(JsonUtil.Escape(_wallChat[i].Time))
                   .Append("\",\"w\":\"").Append(JsonUtil.Escape(_wallChat[i].Who))
                   .Append("\",\"g\":").Append(_wallChat[i].Game ? "true" : "false")
                   .Append(",\"tx\":\"").Append(JsonUtil.Escape(_wallChat[i].Text)).Append("\"}");
            }
            sb.Append("],\"whispers\":[");
            for (int i = _whispers.Count - 1; i >= 0; i--) // 最新在前
            {
                if (i < _whispers.Count - 1) sb.Append(",");
                sb.Append("{\"t\":\"").Append(JsonUtil.Escape(_whispers[i].Time))
                   .Append("\",\"f\":\"").Append(JsonUtil.Escape(_whispers[i].From))
                   .Append("\",\"r\":").Append(_whispers[i].Read ? "true" : "false")
                   .Append(",\"tx\":\"").Append(JsonUtil.Escape(_whispers[i].Text)).Append("\"}");
            }
            sb.Append("]}");
            sb.Append("}");
            return sb.ToString();
        }

        /// <summary>
        /// 沉默诊断：「他为什么还不说话」——paused/busy/muted/cooldown/idle。
        /// 只读计算（无副作用），不动 CanSendNow 的记账字段。
        /// </summary>
        private string BuildSilenceJson(int curTick, RimTalkWatcherSettings s)
        {
            string reason = "idle";
            float remainSec = 0f;
            if (SpeechPaused) reason = "paused";
            else if (UserReplyQuiet.IsQuiet(curTick))
            {
                reason = "userreply"; // 玩家刚说过话：强压制/冷场中（先让 AI 回复说完）
                remainSec = UserReplyQuiet.QuietRemainSec(curTick);
            }
            else if (_isAiBusy || _pendingAsyncResult != null) reason = "busy";
            else if (MutedChannels.Contains("narrator"))
                reason = "muted"; // 事件评论通道被导演台单独静音——冷却表再满也说不出口
            else
            {
                int minSec = Math.Max(1, s != null ? s.globalCooldownMinSec : 20);
                int maxSec = Math.Max(minSec, s != null ? s.globalCooldownSec : 60);
                float interestT = Math.Min(1f, CurrentInterest() / InterestMaxScore);
                int globalCd = (int)((minSec + (maxSec - minSec) * (1f - interestT)) * 60f);
                if (globalCd < MinCooldownTicks) globalCd = MinCooldownTicks;
                globalCd = (int)(globalCd * UserReplyQuiet.RecoverFactor(curTick)); // 与 CanSendNow 同一口径
                int since = curTick - _lastCommentTick;
                if (since < globalCd)
                {
                    reason = "cooldown";
                    remainSec = (globalCd - since) / 60f;
                }
                else if (_consecutiveCount >= 3 && since < globalCd * 2)
                {
                    reason = "cooldown";
                    remainSec = (globalCd * 2 - since) / 60f;
                }
            }
            int pop = CarePopulation();
            int prisoners = CarePrisoners();
            int desens = (int)(StressDesensitizer.Pressure(curTick, pop, prisoners) * 100f + 0.5f);
            int desensShort = (int)(StressDesensitizer.ShortPressure(curTick, pop, prisoners) * 100f + 0.5f);
            int desensLearn = (int)(StressDesensitizer.Baseline() * 100f + 0.5f);
            return "{\"reason\":\"" + reason + "\",\"remainSec\":"
                + remainSec.ToString("F0", System.Globalization.CultureInfo.InvariantCulture)
                + ",\"desens\":" + desens + ",\"desensShort\":" + desensShort
                + ",\"desensLearn\":" + desensLearn + "}";
        }

        /// <summary>导演台命令队列消费（主线程执行——读写游戏状态只在主线程）。</summary>
        private void ProcessDirectorCommands()
        {
            string raw;
            while (DirectorServer.TryDequeue(out raw))
            {
                try { ExecuteDirectorCommand(raw); }
                catch (Exception ex) { Log.Warning("[RimTalkWatcher] 导演台命令执行失败：" + ex.Message); }
            }
        }

        /// <summary>记一条命令回执（ack 协议）：写入环形数组，快照以 acks 数组回传，前端按 seq 对账；
        /// 同时唤醒 MCP watcher_command 的真实回执等待器（若在等）。</summary>
        private void Ack(int seq, bool ok, string reason)
        {
            _ackRing[_ackRingPos] = new AckEntry { Seq = seq, Ok = ok, Reason = reason ?? "" };
            _ackRingPos = (_ackRingPos + 1) % AckRingSize;
            if (_ackCount < AckRingSize) _ackCount++;
            DirectorServer.CompleteAck(seq, ok, reason);
        }

        /// <summary>从命令 JSON 里取前端自增序号（旧客户端没有 seq 时回 -1，ack 只当最后一次结果看）。</summary>
        private static int AckSeq(string raw)
        {
            int seq;
            if (!int.TryParse(ExtractJsonField(raw, "seq"), out seq)) return -1;
            return seq;
        }

        private void ExecuteDirectorCommand(string raw)
        {
            string cmd = ExtractJsonField(raw, "cmd");
            if (string.IsNullOrEmpty(cmd))
            {
                Ack(AckSeq(raw), false, "缺少 cmd 字段");
                return;
            }
            if (IsDebug()) Log.Message("[RimTalkWatcher] 导演台命令：" + cmd);
            // 可拓展分发：命令体全部在 RegisterBuiltinCommands 注册（新指令 = 一行 Register）。
            // 处理器返回 null = 成功；非 null = 拒绝/失败原因（回传给前端，不再假成功）。
            string reason;
            try { reason = DirectorCommands.TryDispatch(cmd, this, raw); }
            catch (Exception ex)
            {
                reason = "执行异常：" + ex.Message;
                Log.Warning("[RimTalkWatcher] 导演台命令执行异常：" + ex.Message);
            }
            if (reason != null && IsDebug()) Log.Message("[RimTalkWatcher] 导演台命令被拒：" + cmd + "（" + reason + "）");
            Ack(AckSeq(raw), reason == null, reason);
        }

        /// <summary>导演提示消费（一次性、可定向：target=any 全通道可吃；event/ambient 只被对应通道吃）。</summary>
        private string ConsumeDirectorHint(string channel)
        {
            if (_directorHint == null) return null;
            string t = _directorHintTarget ?? "any";
            if (t != "any" && t != channel) return null;
            string h = _directorHint;
            _directorHint = null;
            return h;
        }

        /// <summary>
        /// 内置命令注册表（导演系统可拓展性的挂接点——新指令一行 Register，分发器零改动）。
        /// 手动点名（say/ambient）越过暂停与通道静音：那是导演的主动行为，不是叙事者自说自话。
        /// 每个处理器返回 null = 成功；字符串 = 拒绝原因（随 ack 回传网页）。
        /// </summary>
        private static void RegisterBuiltinCommands()
        {
            DirectorCommands.Register("pause", "暂停叙事者全部发言（时间线与常识仍在记录）", (w, raw) => { SpeechPaused = true; return null; });

            DirectorCommands.Register("resume", "恢复叙事者发言", (w, raw) => { SpeechPaused = false; return null; });

            // 通道级静音（精准手术刀）：{channel:"narrator|battle|ambient|meta", on:"true|false"}
            DirectorCommands.Register("chmute", "通道级静音：channel=narrator|battle|ambient|meta, on=true|false", (w, raw) =>
            {
                string ch = ExtractJsonField(raw, "channel");
                if (ch != "narrator" && ch != "battle" && ch != "ambient" && ch != "meta")
                    return "未知通道：" + ch;
                if (ExtractJsonField(raw, "on") == "true") MutedChannels.Add(ch);
                else MutedChannels.Remove(ch);
                return null;
            });

            DirectorCommands.Register("ambient", "立即触发一条环境闲聊（AI 忙碌时拒绝）", (w, raw) =>
            {
                if (w._isAiBusy || w._pendingAsyncResult != null)
                    return "AI 忙碌中（评论/结算在飞），点名稍后再试";
                bool ap = SpeechPaused, am = MutedChannels.Contains("ambient");
                SpeechPaused = false; MutedChannels.Remove("ambient");
                w.StartAmbientComment();
                SpeechPaused = ap;
                if (am) MutedChannels.Add("ambient");
                return null;
            });

            DirectorCommands.Register("say", "点名评论：title=事件类型 desc=细节（AI 忙碌时拒绝）", (w, raw) =>
            {
                if (w._isAiBusy || w._pendingAsyncResult != null)
                    return "AI 忙碌中（评论/结算在飞），点名稍后再试";
                string title = ExtractJsonField(raw, "title");
                if (string.IsNullOrEmpty(title)) title = "导演插话";
                string desc = ExtractJsonField(raw, "desc");
                bool sp = SpeechPaused, nm = MutedChannels.Contains("narrator");
                SpeechPaused = false; MutedChannels.Remove("narrator");
                w.StartNarratorComment(title,
                    string.IsNullOrEmpty(desc) ? "导演台点名要评一句" : desc, "");
                SpeechPaused = sp;
                if (nm) MutedChannels.Add("narrator");
                return null;
            });

            // 导演提示：{arg:文本, target:"any|event|ambient"}——target 限定哪条通道能消费
            DirectorCommands.Register("hint", "导演提示注入：arg=文本 target=any|event|ambient（一次性消费）", (w, raw) =>
            {
                string arg = ExtractJsonField(raw, "arg");
                if (string.IsNullOrEmpty(arg)) return "提示内容为空";
                _directorHint = arg;
                string target = ExtractJsonField(raw, "target");
                _directorHintTarget = (target == "event" || target == "ambient") ? target : "any";
                return null;
            });

            DirectorCommands.Register("clearhint", "清除挂起的导演提示", (w, raw) =>
            {
                _directorHint = null;
                _directorHintTarget = "any";
                return null;
            });

            DirectorCommands.Register("learn", "记入常识：arg=断言文本（≤60字） kcat=类别 kname=主体名", (w, raw) =>
            {
                string arg = ExtractJsonField(raw, "arg");
                if (string.IsNullOrEmpty(arg)) return "要记入的常识为空";
                string kname = ExtractJsonField(raw, "kname");
                // 主体名显式注册进实体表（2026-11-28）：否则网页记入的角色/势力名若从未在流水里
                // 出现过，就不在注册表 → UnionEntities 抽不到 → 该条 Entities 空 → AI 召回实体命中(+2)
                // 永远拿不到。注册后 Learn 内 UnionEntities(text) 自然把名字写进该条 Entities。低频操作。
                if (!string.IsNullOrEmpty(kname)) DirectorCurator.RegisterEntity(kname);
                try { ColonyKnowledge.LearnExternal(arg, ExtractJsonField(raw, "kcat"), kname); }
                catch { ColonyKnowledge.LearnExternal(arg); }
                return null;
            });

            // 带来源事件的解读记入（思考流：事件 → 你的解读 → 归入常识）；
            // kcat 缺省时按词条解释原文反查类别（词条归档自动打类别标签）
            DirectorCommands.Register("learnsrc", "带来源记入常识：arg=解读 src=来源事件原文 kcat=类别 kname=主体名", (w, raw) =>
            {
                string arg = ExtractJsonField(raw, "arg");
                string src = ExtractJsonField(raw, "src");
                if (string.IsNullOrEmpty(arg)) return "解读内容为空";
                string kcat = ExtractJsonField(raw, "kcat");
                if (string.IsNullOrEmpty(kcat)) kcat = DirectorCodex.CategoryByText(arg);
                string kname = ExtractJsonField(raw, "kname");
                if (string.IsNullOrEmpty(kname)) kname = DirectorCodex.TitleByText(arg);
                ColonyKnowledge.Learn(arg, KPolicy.Direct, KDecay.Normal, EventWeight.Normal, "web",
                    src, kcat, kname);
                return null;
            });

            DirectorCommands.Register("restore", "从回收站撤回：arg=断言原文（精确匹配）", (w, raw) =>
            {
                string arg = ExtractJsonField(raw, "arg");
                if (string.IsNullOrEmpty(arg)) return "要撤回的条目为空";
                if (!ColonyKnowledge.Restore(arg)) return "回收站里没有这条（可能已被清出）";
                if (w.IsDebug()) Log.Message("[RimTalkWatcher] 导演台撤回断言：" + arg);
                return null;
            });

            // 纠正断言措辞（保留强化/提及统计——玩家的口径覆盖机器的解读）
            DirectorCommands.Register("correct", "纠正断言措辞：old=原文 new=正确口径（保留强化统计）", (w, raw) =>
            {
                string old = ExtractJsonField(raw, "old");
                string nw = ExtractJsonField(raw, "new");
                if (!ColonyKnowledge.Correct(old, nw))
                    return "未找到与原文精确匹配的常识条目（可能已被删除）";
                if (w.IsDebug()) Log.Message("[RimTalkWatcher] 导演台纠正断言：" + old + " → " + nw);
                return null;
            });

            DirectorCommands.Register("forget", "删除常识：arg=精确匹配的断言原文", (w, raw) =>
            {
                string arg = ExtractJsonField(raw, "arg");
                if (string.IsNullOrEmpty(arg)) return "要删除的条目为空";
                if (!ColonyKnowledge.Remove(arg)) return "未找到要删除的条目（精确匹配失败）";
                return null;
            });

            // pin/hide/scope 开关（人机功效：隐藏≠删除、钉住=常驻注入不淡出；
            // scope=跨档范围切换：on=通用跨存档共用 / off=存档专属——第 18 轮 P1）
            DirectorCommands.Register("kflag", "条目标志：arg=断言原文 flag=pin|hide|scope on=true|false", (w, raw) =>
            {
                string arg = ExtractJsonField(raw, "arg");
                string flag = ExtractJsonField(raw, "flag");
                bool on = ExtractJsonField(raw, "on") == "true";
                if (string.IsNullOrEmpty(arg) || flag != "pin" && flag != "hide" && flag != "scope") return "参数缺失（arg/flag=pin|hide|scope/on）";
                if (!ColonyKnowledge.SetFlag(arg, flag, on)) return "未找到条目（精确匹配失败）";
                return null;
            });

            // AI 沉淀待审确认（草稿确认流）：ok=true 确认生效 / false 丢弃进回收站
            DirectorCommands.Register("kreview", "待审确认：arg=断言原文 ok=true|false", (w, raw) =>
            {
                string arg = ExtractJsonField(raw, "arg");
                if (string.IsNullOrEmpty(arg)) return "要审的条目为空";
                bool ok = ExtractJsonField(raw, "ok") != "false";
                bool done = ok ? ColonyKnowledge.ReviewOk(arg) : ColonyKnowledge.ReviewDrop(arg);
                if (!done) return "未找到待审条目（可能已确认/已删除）";
                if (w.IsDebug()) Log.Message("[RimTalkWatcher] 待审断言" + (ok ? "确认" : "丢弃") + "：" + arg);
                return null;
            });

            DirectorCommands.Register("settle", "手动结算今日流水为常识断言（需开启每日AI结算）", (w, raw) =>
            {
                RimTalkWatcherSettings s = w.GetSettings();
                if (s == null || !s.enableKnowledgeAi)
                    return "「常识·每日 AI 结算」未开启（Mod 设置里勾选后才能手动结算）";
                if (w._settlementPendingDay != -999)
                    return "已有一条结算待办（借 in-flight 槽位，AI 空闲即发）";
                try { w.ScheduleKnowledgeSettlement(RimWorld.GenDate.DaysPassed, force: true); } catch { }
                return null;
            });

            // 情绪直控：v 心情 0~1（低沉~愉悦）、a 紧张 0~1（松弛~紧绷）
            DirectorCommands.Register("mood", "情绪直控：v=心情0~1 a=紧张0~1（手动模式下同时重定基线）", (w, raw) =>
            {
                NarratorMood.Set(ToFloat01(ExtractJsonField(raw, "v"), 0.5f),
                                 ToFloat01(ExtractJsonField(raw, "a"), 0.5f));
                return null;
            });

            // 情绪超控：auto=交还大肥鱼（衰减回中性）；manual=导演手动（进入时设中性点为基线，
            // 事件仍智能牵动、衰减回归基线）。网页 DR.01 薄鱼锁外的超控按钮走这里。
            DirectorCommands.Register("moodmode", "情绪超控：mode=auto|manual（manual 进入时基线=中性点）", (w, raw) =>
            {
                string mode = ExtractJsonField(raw, "mode");
                if (mode == "manual")
                {
                    NarratorMood.Set(0.5f, 0.5f); // 进入手动先设中性点（用户定调）
                    NarratorMood.EnterManual();
                }
                else if (mode == "auto") NarratorMood.ExitManual();
                else return "mode 应为 auto|manual：" + mode;
                return null;
            });

            DirectorCommands.Register("mute", "话题静音：topic=Battle|Medical|Food|Apparel|Research|Social on=true|false", (w, raw) =>
            {
                string topic = ExtractJsonField(raw, "topic");
                if (TopicHeat.SetMuted(topic, ExtractJsonField(raw, "on") == "true")) return null;
                return "未知话题：" + topic;
            });

            DirectorCommands.Register("focus", "环境闲聊焦点：topic=话题名（Misc=跟随热度）", (w, raw) =>
            {
                string topic = ExtractJsonField(raw, "topic");
                if (TopicHeat.SetFocus(topic)) return null;
                return "未知话题：" + topic;
            });

            // ── 次元壁 v2（网页 06 页）：在场广播 / 隔窗聊天 / 小约定 ──
            DirectorCommands.Register("presence", "你的状态广播：status=here|away|meal|sleep（不在场她整个安静，回来只解除不在场静默）", (w, raw) =>
            {
                return w.SetPresence(ExtractJsonField(raw, "status"));
            });

            DirectorCommands.Register("wallchat", "隔窗说话（墙外频道）：arg=对她说的话（现实侧聊天，回复也走游戏内显示）", (w, raw) =>
            {
                string text = ExtractJsonField(raw, "arg");
                if (string.IsNullOrWhiteSpace(text)) return "说的话为空";
                if (text.Length > 500) text = text.Substring(0, 500);
                if (w._isAiBusy || w._pendingAsyncResult != null)
                    return "她正在忙（另一条回复在飞），稍等一下再说";
                return w.StartWallChat(text) ? null : "请求启动失败（AI 配置未就绪？）";
            });

            DirectorCommands.Register("remind", "小约定：minutes=分钟后 tx=提醒的事（现实时间；到点她主动敲墙，穿透暂停；会话内有效）", (w, raw) =>
            {
                int mins;
                if (!int.TryParse(ExtractJsonField(raw, "minutes"), out mins)) return "分钟数不对";
                if (mins < 1) mins = 1;
                if (mins > 720) mins = 720;
                string tx = ExtractJsonField(raw, "tx");
                if (string.IsNullOrWhiteSpace(tx)) return "提醒的事为空";
                if (tx.Length > 60) tx = tx.Substring(0, 60);
                return w.AddReminder(mins, tx);
            });

            DirectorCommands.Register("remindcancel", "取消小约定：id=约定编号", (w, raw) =>
            {
                int id;
                if (!int.TryParse(ExtractJsonField(raw, "id"), out id)) return "编号不对";
                return w.CancelReminder(id);
            });

            // ── 悄悄话（墙上的便签）：留言不触发即时回复；她读到（下条墙外请求注入）或以现实
            //    时间跨度偶尔贴一张回来。──
            DirectorCommands.Register("whisper", "贴悄悄话便签：arg=给她的悄悄话（不出声，她下次开口时会读到）", (w, raw) =>
            {
                string text = ExtractJsonField(raw, "arg");
                if (string.IsNullOrWhiteSpace(text)) return "悄悄话为空";
                if (text.Length > 200) text = text.Substring(0, 200);
                w.LeaveWhisper("me", text);
                return null;
            });

            DirectorCommands.Register("whisperread", "把「她贴给你的」悄悄话标为已读（页签打开时前端自动发）", (w, raw) =>
            {
                w.MarkWhispersRead();
                return null;
            });

            // 白名单式设置写入（键名不认识直接拒；密钥/端点类字段不在白名单）
            DirectorCommands.Register("set", "白名单写设置：key=键名 value=值（密钥/端点类不在白名单）", (w, raw) =>
            {
                RimTalkWatcherSettings s = w.GetSettings();
                string key = ExtractJsonField(raw, "key");
                string value = ExtractJsonField(raw, "value");
                if (ApplySetting(s, key, value))
                {
                    // 落盘合并：批量保存 ~12 条 set 曾每条立即 Write()=12 次 XML 写盘（主线程尖峰）。
                    // 改脏标记+1s 延迟统一落一次（FlushSettingsIfDue 搭 Root.Update 心跳车）。
                    // 内存值即时生效不受影响；1s 窗口内游戏崩溃最多丢这一秒的网页设置改动（可接受）。
                    if (!_settingsDirty) _settingsDirtyAtMs = Environment.TickCount;
                    _settingsDirty = true;
                    if (w.IsDebug()) Log.Message("[RimTalkWatcher] 导演台改设置：" + key + " = " + value);
                    return null;
                }
                return "被拒（未知键或取值不合法）：" + key;
            });
            DirectorCommands.Register("semset", "语义过滤词写回：world/sys/player=换行分隔词组（立即生效+原子写回 SemanticsRules.json）", (w, raw) =>
            {
                string[] SplitWords(string field)
                {
                    string v = ExtractJsonField(raw, field);
                    if (v == null) return null;   // 未带该组 → 保持不变
                    // 分隔符：换行 + 中英文分号（；/;）——同一条里也可逗号连写不打散
                    string[] parts = v.Split(new[] { '\n', '\r', '；', ';' }, StringSplitOptions.RemoveEmptyEntries);
                    List<string> list = new List<string>();
                    for (int i = 0; i < parts.Length; i++)
                    {
                        string p = parts[i].Trim();
                        if (p.Length > 0 && list.IndexOf(p) < 0) list.Add(p);   // trim 去空 + 去重
                    }
                    return list.ToArray();
                }
                return EventSemantics.SetRules(SplitWords("world"), SplitWords("sys"), SplitWords("player"));   // null=成功
            });

            // ── 诊断三件套（与游戏内「调试与测试」区同源）──────────────
            // ① 配置检测：复用游戏内 DiagnosticCheck（Key 已打码；自定义直连生效时检覆盖后实际值）
            DirectorCommands.Register("diagconfig", "检测当前生效的 AI 配置（RimTalk 原配置或自定义覆盖；Key 打码）", (w, raw) =>
            {
                string result = RimTalkWatcherSettings.DiagnosticCheck();
                bool ok = result.StartsWith("RimTalkWatcher.Settings.SuccessPrefix".Translate(), StringComparison.Ordinal);
                w.SetDiagResult("config", ok, result);
                return null;
            });

            // ② 接通测试：与游戏内「测试 AI」同路——独立异步请求，不占评论单 in-flight 槽
            DirectorCommands.Register("diagtest", "AI 接通测试（真实发一条测试请求；不占评论槽，结果稍后随快照回传）", (w, raw) =>
            {
                if (w._diagTestReq != null) return "已有一条接通测试在途，稍后再试";
                try
                {
                    RimSettingsReader.Refresh(); // 改完端点/密钥立即生效（与游戏内测试按钮同语义）
                    string system = "RimTalkWatcher.Settings.TestAiMessage".Translate();
                    string user = "RimTalkWatcher.Settings.TestAiScene".Translate();
                    object req = AICaller.StartQuery(system, user, 256);
                    if (req == null)
                    {
                        string why = "RimTalkWatcher.Settings.AiNotStarted".Translate();
                        string nd = AICaller.LastError;
                        if (!string.IsNullOrEmpty(nd)) why += "\n" + nd;
                        w.SetDiagResult("test", false, why);
                        return null;
                    }
                    w._diagTestReq = req;
                    w._diagTestSinceMs = Environment.TickCount;
                    w.SetDiagResult("test", true, "RimTalkWatcher.Settings.AiTesting".Translate());
                    return null;
                }
                catch (Exception ex) { return "测试启动异常：" + ex.Message; }
            });

            // ③ 全流程测试：真实触发一次事件评论——人格/态势/词条/常识召回/语言诱导全管线装填，
            //    走单 in-flight 槽（与真实事件同等待遇），完成/失败/超时由观察器回报。
            DirectorCommands.Register("diagflow", "全流程测试：触发一次真实 AI 评论（完整导演管线；AI 忙碌时拒绝）", (w, raw) =>
            {
                if (w._isAiBusy || w._pendingAsyncResult != null)
                    return "AI 忙碌中（评论/结算在飞），全流程测试稍后再试";
                if (w._flowWatch) return "已有一次全流程测试在途";
                w._flowWatch = true;
                w._flowWatchStarted = false;
                w._flowWatchSinceMs = Environment.TickCount;
                w.SetDiagResult("flow", true, "⏳ 全流程测试：正在组装导演管线并发起真实评论请求…");
                // 与 say 同纪律：导演主动行为越过暂停与通道静音（测的就是「能不能说出口」）
                bool sp = SpeechPaused, nm = MutedChannels.Contains("narrator");
                SpeechPaused = false; MutedChannels.Remove("narrator");
                try
                {
                    w.StartNarratorComment("全流程测试",
                        "导演台发起了一次全流程测试：请观察当前殖民地态势，用你的口吻自然评论一句（这是测试，但请当作真实事件认真回复）。", "");
                }
                finally
                {
                    SpeechPaused = sp;
                    if (nm) MutedChannels.Add("narrator");
                }
                if (!w._flowWatchStarted)
                {
                    // 请求没发起（启动异常等）——观察器撤下，给出原因。
                    // 话题静音不会走到这：测试事件文本不含分类关键词，恒归 Misc（不受话题静音）。
                    w._flowWatch = false;
                    string why = AICaller.LastError;
                    w.SetDiagResult("flow", false, "❌ 评论请求未发起"
                        + (string.IsNullOrEmpty(why) ? "（启动异常——看 Player.log）" : "：" + why));
                }
                return null;
            });
        }

        /// <summary>诊断结果槽（快照 diag 块回传网页；同时写日志便于排障）。</summary>
        private void SetDiagResult(string kind, bool ok, string text)
        {
            _diagKind = kind; _diagOk = ok;
            // 限长防快照膨胀（异常堆栈/超长回复截断；正常结果都在几百字内）
            string t = text ?? "";
            _diagText = t.Length > 1200 ? t.Substring(0, 1200) + "…（截断）" : t;
            _diagAtMs = Environment.TickCount;
            if (IsDebug()) Log.Message("[RimTalkWatcher] 诊断[" + kind + "] " + (ok ? "OK" : "FAIL") + "：" + _diagText);
        }

        /// <summary>接通测试轮询（DirectorPulse 每帧调用；40s 超时与游戏内测试按钮同阈值）。</summary>
        private void PollDiagTest()
        {
            if (_diagTestReq == null) return;
            bool done = ((System.IAsyncResult)_diagTestReq).IsCompleted;
            bool timedOut = Environment.TickCount - _diagTestSinceMs > 40000;
            if (!done && !timedOut) return;
            if (done)
            {
                string reply = AICaller.FinishQuery(_diagTestReq);
                if (string.IsNullOrEmpty(reply))
                {
                    string why = "RimTalkWatcher.Settings.AiEmptyResult".Translate();
                    string nd = AICaller.LastError;
                    if (!string.IsNullOrEmpty(nd)) why += "\n" + nd;
                    SetDiagResult("test", false, why);
                }
                else SetDiagResult("test", true, "RimTalkWatcher.Settings.SuccessPrefix".Translate() + reply);
            }
            else SetDiagResult("test", false, "RimTalkWatcher.Settings.AiTimeout".Translate());
            _diagTestReq = null;
        }

        /// <summary>全流程观察器：真实评论请求完成/失败/超时各路径调用（只回报一次）。</summary>
        private void FlowWatchReport(bool ok, string text)
        {
            if (!_flowWatch) return;
            _flowWatch = false;
            SetDiagResult("flow", ok, text);
        }

        /// <summary>全流程观察器超时兜底（DirectorPulse 每帧；请求在飞 60s 游戏 tick 超时由主管线处理，
        /// 这里用真实时间 75s 兜底——暂停时 tick 不走，观察器不能永远挂着）。</summary>
        private void PollFlowWatch()
        {
            if (!_flowWatch) return;
            if (Environment.TickCount - _flowWatchSinceMs > 75000)
                FlowWatchReport(false, "❌ 全流程测试超时（75 秒无结果——网络/端点不可达，或游戏长时间暂停）");
        }

        /// <summary>
        /// 设置白名单写入器（网页 set 命令的唯一入口）：
        /// 键名显式列出，越权/未知键一律拒绝；数值全部夹紧；密钥/端点类字段**不在**白名单。
        /// 最短/最长间隔写入后交叉校验（min > max 自动抬另一端，防出「最短 100 秒、最长 60 秒」的矛盾配置）。
        /// </summary>
        private static bool ApplySetting(RimTalkWatcherSettings s, string key, string val)
        {
            if (s == null || string.IsNullOrEmpty(key)) return false;
            switch (key)
            {
                case "globalCooldownMinSec":
                    s.globalCooldownMinSec = ClampInt(val, 1, 3600, 20);
                    if (s.globalCooldownMinSec > s.globalCooldownSec) s.globalCooldownSec = s.globalCooldownMinSec;
                    return true;
                case "globalCooldownSec":
                    s.globalCooldownSec = ClampInt(val, 1, 7200, 60);
                    if (s.globalCooldownSec < s.globalCooldownMinSec) s.globalCooldownMinSec = s.globalCooldownSec;
                    return true;
                case "sameEventCooldownMin": s.sameEventCooldownMin = ClampInt(val, 1, 120, 5); return true;
                case "ambientIntervalSec": s.ambientIntervalSec = ClampInt(val, 30, 7200, 300); return true;
                case "attentionToPawns": s.attentionToPawns = ClampInt(val, 0, 100, 40); return true;
                case "enableAmbient": s.enableAmbient = val == "true"; return true;
                case "enableMetaComments": s.enableMetaComments = val == "true"; return true;
                case "wallPermeability": s.wallPermeability = ClampInt(val, 0, 3, 3); return true;
                case "greetMorning": return ApplyGreetWindow(val, () => s.greetMorning, v => s.greetMorning = v);
                case "greetNoon": return ApplyGreetWindow(val, () => s.greetNoon, v => s.greetNoon = v);
                case "greetEvening": return ApplyGreetWindow(val, () => s.greetEvening, v => s.greetEvening = v);
                case "outputLang":
                {
                    string v = val ?? "auto";
                    if (OutputLanguage.Find(v) == null) return false;
                    s.outputLang = v;
                    return true;
                }
                case "enableKnowledge": s.enableKnowledge = val == "true"; return true;
                case "enableKnowledgeAi": s.enableKnowledgeAi = val == "true"; return true;
                case "enableTts":
                {
                    bool was = s.enableTts;
                    s.enableTts = val == "true";
                    // 与游戏内设置同语义：关闭时打断当前播放并清队列
                    if (was && !s.enableTts) Tts.TtsManager.StopAll();
                    return true;
                }
                case "ttsVolume": s.ttsVolume = ToFloat01(val, s.ttsVolume); return true;
                case "ttsRateOffset": s.ttsRateOffset = ClampInt(val, -50, 30, -6); return true;
                case "cloudTtsEnabled": s.cloudTtsEnabled = val == "true"; return true;
                case "cloudEndpoint": s.cloudEndpoint = TrimCap(val, 300); return true;
                case "cloudVoiceId": s.cloudVoiceId = TrimCap(val, 200); return true;
                case "useCustomApi":
                {
                    bool was = s.useCustomApi;
                    s.useCustomApi = val == "true";
                    // 与游戏内 checkbox 翻转同语义：当场 Refresh，不等重进世界
                    if (was != s.useCustomApi) RimSettingsReader.Refresh();
                    return true;
                }
                case "customApiEndpoint": s.customApiEndpoint = TrimCap(val, 300); return true;
                case "customApiModel": s.customApiModel = TrimCap(val, 120); return true;
                // 密钥类：只写不读——网页输入原文经 127.0.0.1 进来，DPAPI 加密落盘；
                // 快照仍只发「是否已配置」布尔，密文/明文都不回网页（输入框不回显，再输=覆盖）
                case "cloudApiKey": s.CloudApiKeySet(val); return true;
                case "customApiKey":
                    s.CustomApiKeySet(val);
                    AICaller.InvalidatePlayer2Cache(); // 清空/覆盖密钥→旧握手缓存作废（Player2 重登录场景）
                    RimSettingsReader.Refresh(); // 与游戏内输入同语义：密钥当场生效
                    return true;
                case "debugMode": s.debugMode = val == "true"; return true;
                // 叙事者模式（网页可写，与游戏内单选同值同语义）：0 自动识别 / 1 自定义名+自动人格 /
                // 2 完全自定义 / 3 默认大肥鱼·全自动·无游戏内叙事者。夹紧 0-3，非法值拒。
                case "narratorMode":
                {
                    int m;
                    if (!int.TryParse(val, out m) || m < 0 || m > 3) return false;
                    s.narratorMode = m;
                    return true;
                }
                // 「编辑人格描述」勾选（网页 PERSONA 锁罩的开关，与游戏内 checkbox 同值）
                case "showCustomPersonality": s.showCustomPersonality = val == "true"; return true;
                case "customName":
                    s.customName = (val ?? "").Trim();
                    if (s.customName.Length > 40) s.customName = s.customName.Substring(0, 40);
                    return true;
                case "customPersonality":
                    s.customPersonality = val ?? "";
                    if (s.customPersonality.Length > 2000) s.customPersonality = s.customPersonality.Substring(0, 2000);
                    return true;
                default: return false;
            }
        }

        private static int ClampInt(string val, int min, int max, int fallback)
        {
            int v;
            if (!int.TryParse(val, out v)) return fallback;
            if (v < min) return min;
            if (v > max) return max;
            return v;
        }

        /// <summary>字符串设置写入：去首尾空白+限长（端点/音色ID/模型名共用；密钥不走这里）。</summary>
        private static string TrimCap(string val, int max)
        {
            string v = (val ?? "").Trim();
            return v.Length > max ? v.Substring(0, max) : v;
        }

        private static float ToFloat01(string val, float fallback)
        {
            float v;
            if (!float.TryParse(val, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out v)) return fallback;
            if (v < 0f) return 0f;
            if (v > 1f) return 1f;
            return v;
        }

        /// <summary>极简 JSON 字段提取（唯一实现在 JsonUtil.ExtractField——本壳保留避免改散调用点）。</summary>
        private static string ExtractJsonField(string json, string field)
        {
            return JsonUtil.ExtractField(json, field);
        }

        // ══════════════════════════════════════════════
        //  对话频道（方案 B）+ 玩家对话入口
        // ══════════════════════════════════════════════

        /// <summary>按现有设置推导对话频道列表（不新增频道配置）。</summary>
        public List<DialogueChannel> BuildChannels()
        {
            var result = new List<DialogueChannel>();
            RimTalkWatcherSettings s = GetSettings();
            int mode = s != null ? s.narratorMode : 0;
            string customName = s != null ? s.customName : "";
            string customPersonality = EffectivePersonality(s);
            string intro = mode <= 1 ? NarratorHelper.GetAutoIntro() : "";

            bool hasCustom = !string.IsNullOrEmpty(customName);
            // mode 3（默认大肥鱼·全自动·无游戏内叙事者）：游戏叙事者频道不参与——
            // 对话频道只有大肥鱼一个，名字/人格都与 Find.Storyteller 无关。
            bool hasNarrator = mode != 3 && !string.IsNullOrEmpty(_detectedNarrator) && _detectedNarrator != customName;

            if (hasCustom)
            {
                // 自定义频道：名字 + 性格说明（mode 1/2/3 都注入——人格设定统一由 BuildSystemPrompt 处理）
                string personality = (mode >= 2)
                    ? NarratorHelper.BuildSystemPrompt(mode, customName, customPersonality, "")
                    : NarratorHelper.BuildSystemPrompt(1, customName, customPersonality, intro);
                result.Add(new DialogueChannel { Id = "custom", Name = customName, Personality = personality });
            }
            if (hasNarrator)
            {
                // 叙事者频道也注入玩家自定义性格（之前传空——自定义人设没进对话）
                string personality = NarratorHelper.BuildSystemPrompt(0, _detectedNarrator, customPersonality, intro);
                result.Add(new DialogueChannel { Id = "narrator", Name = _detectedNarrator, Personality = personality });
            }
            if (result.Count == 0)
            {
                // 兜底频道：mode 3 不读游戏叙事者（GetAutoIntro 会读 Find.Storyteller），用 mode 2 同构
                int fbMode = mode == 3 ? 2 : 0;
                string fbIntro = mode == 3 ? "" : NarratorHelper.GetAutoIntro();
                result.Add(new DialogueChannel
                {
                    Id = "default",
                    Name = "RimTalkWatcher.Settings.DefaultName".Translate(),
                    Personality = NarratorHelper.BuildSystemPrompt(fbMode, "", customPersonality, fbIntro)
                });
            }
            return result;
        }

        /// <summary>玩家对话入口：输入文本 → 桥/自直连，回复显示名 = 频道名。</summary>
        public void StartDialogue(string channelId, string inputText)
        {
            if (string.IsNullOrEmpty(inputText)) return;
            // v0.6.28：被拦下的话也留交接卡——网页「我发的」能看到「这句没送到 AI」，
            // 否则玩家只看到字幕里自己说了、导演台却毫无痕迹，无从追溯。
            if (_isAiBusy)
            {
                HandoffTrace.BeginPlayer(null, inputText, "", 0, "未发出（AI 忙）");
                return;
            }

            // 对话用独立轻冷却（不被评论全局冷却吞掉；不推进评论防刷计数）
            int curTick = Find.TickManager.TicksGame;
            if (curTick - _lastDialogueTick < DialogueCooldownTicks)
            {
                HandoffTrace.BeginPlayer(null, inputText, "", 0, "未发出（冷却中）");
                return;
            }
            _lastDialogueTick = curTick;

            var channels = BuildChannels();
            DialogueChannel channel = null;
            for (int i = 0; i < channels.Count; i++)
                if (channels[i].Id == channelId) { channel = channels[i]; break; }
            if (channel == null && channels.Count > 0) channel = channels[0];
            if (channel == null) return;

            _isAiBusy = true;
            try
            {
                ColonySnapshot snap = _cachedSnapshot;
                if (!_hasCachedSnapshot)
                {
                    snap = ColonySnapshot.Collect();
                    _cachedSnapshot = snap;
                    _hasCachedSnapshot = true;
                }

                RimTalkWatcherSettings s = GetSettings();
                string identityDesc = s != null ? s.playerIdentityDesc : "";
                string playerName = string.IsNullOrEmpty(RimSettingsReader.PlayerName) ? "玩家" : RimSettingsReader.PlayerName;
                string sysPrompt = NarratorHelper.BuildDialogueSystem(channel.Name, channel.Personality, playerName, identityDesc);
                string userMsg = inputText + "\n\n当前殖民地态势：\n" + BuildSnapshotContext(snap, 2, inputText); // 2=对话全维度档案（玩家可能问人/任务）
                if (RimContextReader.HasValidConfig)
                {
                    string history = RimContextReader.GetRecentHistory(3);
                    if (!string.IsNullOrEmpty(history))
                        userMsg += "\n\n最近对话记录：\n" + history;
                }

                // 同题续说：玩家提到的人/事也进同一条话题串（短时窗口内再次提到→带旧输出）
                string threadKey = TopicHeat.ThreadKey(inputText, TopicHeat.Classify(inputText));
                string threadLine = TopicHeat.BuildThreadLine(threadKey, inputText);
                if (!string.IsNullOrEmpty(threadLine)) userMsg += "\n\n" + threadLine;

                // v0.6.28：桥/自直连统一先开交接卡（此前只有自直连留痕，桥路径在网页上完全消失）
                _traceEntry = HandoffTrace.BeginPlayer(channel.Name, inputText, userMsg, sysPrompt.Length, null);

                // v0.6.7 验收 A：覆盖生效时对话也走自直连——桥进的是 RimTalk 自己的管道，覆盖不生效
                if (!RimSettingsReader.CustomApiActive && RimTalkAIBridge.TryStart(sysPrompt, userMsg))
                {
                    _usingBridge = true;
                    if (_traceEntry != null) _traceEntry.Route = "桥接";
                    UserReplyQuiet.Begin(Find.TickManager.TicksGame, RequestTimeoutTicks + 600);
                    _pendingAsyncResult = null;
                    _pendingNarratorName = channel.Name;
                    _pendingThreadKey = threadKey;
                    TopicHeat.NoteThreadSelection(threadKey);
                    _requestStartTick = Find.TickManager.TicksGame;
                    return;
                }

                object req = AICaller.StartQuery(sysPrompt, userMsg, 400);
                if (req == null)
                {
                    _isAiBusy = false;
                    _lastDialogueTick = -99999; // 失败：立即允许重试
                    if (_traceEntry != null) HandoffTrace.Complete(_traceEntry, null, "未发出（请求失败）");
                    _traceEntry = null;
                    return;
                }

                if (_traceEntry != null) _traceEntry.Route = "自直连";
                UserReplyQuiet.Begin(Find.TickManager.TicksGame, RequestTimeoutTicks + 600);
                _pendingAsyncResult = req;
                _pendingNarratorName = channel.Name;
                _pendingThreadKey = threadKey;
                TopicHeat.NoteThreadSelection(threadKey);
                _requestStartTick = Find.TickManager.TicksGame;
            }
            catch (Exception ex)
            {
                Log.Error("[RimTalkWatcher] 对话启动异常：" + ex.Message);
                _isAiBusy = false;
                _lastDialogueTick = -99999; // 异常：立即允许重试
                if (_traceEntry != null) HandoffTrace.Complete(_traceEntry, null, "未发出（异常）");
                _traceEntry = null;
            }
        }

        // ══════════════════════════════════════════════
        //  频率控制
        // ══════════════════════════════════════════════

        /// <summary>叙事者自动跟随（性能良好）：每帧只比较 Find.Storyteller.def 引用是否变化，
        /// 变了才重读 label 更新 _detectedNarrator（网页镜像 + 对话频道随之自动跟随更换）。
        /// 引用比较零分配、无字符串操作；def 不变时直接返回，开销可忽略。
        /// DirectorPulse（暂停时仍跑）与 WorldComponentTick 都调用，双保险。</summary>
        private void RefreshDetectedNarrator()
        {
            try
            {
                StorytellerDef def = (Find.Storyteller != null) ? Find.Storyteller.def : null;
                if (def == _lastStorytellerDef) return; // 没换叙事者：零成本返回
                _lastStorytellerDef = def;
                if (def != null)
                {
                    _detectedNarrator = def.label;
                    if (IsDebug()) Log.Message("[RimTalkWatcher] 叙事者自动跟随 → " + _detectedNarrator);
                }
            }
            catch { }
        }

        /// <summary>当前游戏叙事者的简介原文（def.description，只读；网页 PERSONA 分区镜像显示）。
        /// 读不到返回空串——前端显示「未检测到」占位。快照 0.5s 一次，读 def 字段零成本。</summary>
        private static string GetStorytellerDesc()
        {
            try
            {
                if (Find.Storyteller != null && Find.Storyteller.def != null)
                    return Find.Storyteller.def.description ?? "";
            }
            catch { }
            return "";
        }

        private RimTalkWatcherSettings GetSettings()
        {
            if (RimTalkWatcherMod.Instance == null) return null;
            return RimTalkWatcherMod.Instance.Settings;
        }

        /// <summary>
        /// 生效人格（单一事实源，网页锁罩语义与运行时严格一致）：
        /// 只有「编辑人格描述」勾选（showCustomPersonality）时自定义人格才参与提示词；
        /// 未勾选 → 返回空串，BuildSystemPrompt 按模式回退（mode 0 游戏叙事者简介 / 1+2 观察者）。
        /// 修复：此前 6 个调用点直读 s.customPersonality，取消勾选后旧人格文本（含大肥鱼默认人格）
        /// 仍被注入——「游戏内关闭」在运行时并未真正生效。网页 applyLocks 的锁罩分档与此同语义。
        /// </summary>
        private static string EffectivePersonality(RimTalkWatcherSettings s)
        {
            return (s != null && s.showCustomPersonality) ? (s.customPersonality ?? "") : "";
        }

        private bool IsDebug()
        {
            RimTalkWatcherSettings s = GetSettings();
            return s != null && s.debugMode;
        }

        private bool SameEventReady(string key)
        {
            RimTalkWatcherSettings s = GetSettings();
            int cdTicks = s != null ? s.sameEventCooldownMin * 60 * 60 : 300 * 60;
            return SameEventReadyTicks(key, cdTicks);
        }

        /// <summary>重要事件同类冷却（崩溃/感染/疾病等敏感信件——比普通短，防「同类连发被吞」）。</summary>
        private bool SameEventReadyImportant(string key)
        {
            return SameEventReadyTicks(key, SameEventCooldownImportant);
        }

        /// <summary>紧急事件同类冷却（决策弹框/急救/行为级——最短冷却）。</summary>
        private bool SameEventReadyUrgent(string key)
        {
            return SameEventReadyTicks(key, SameEventCooldownUrgent);
        }

        private bool SameEventReadyTicks(string key, int cdTicks)
        {
            if (string.IsNullOrEmpty(key)) return true;
            if (cdTicks <= 0) return true;

            int curTick = Find.TickManager.TicksGame;
            if (_lastSameEventTick.Count >= 300) PurgeSameEventTable(curTick);

            int last;
            if (_lastSameEventTick.TryGetValue(key, out last) && curTick - last < cdTicks)
                return false;

            _lastSameEventTick[key] = curTick;
            return true;
        }

        /// <summary>清理同类冷却表中早已过期的条目（防长会话下字典无界增长）。</summary>
        private void PurgeSameEventTable(int curTick)
        {
            List<string> dead = null;
            foreach (KeyValuePair<string, int> kv in _lastSameEventTick)
            {
                if (curTick - kv.Value > 300000)
                {
                    if (dead == null) dead = new List<string>();
                    dead.Add(kv.Key);
                }
            }
            if (dead != null)
                for (int i = 0; i < dead.Count; i++) _lastSameEventTick.Remove(dead[i]);
        }

        /// <summary>玩家回复压制中（请求在飞/冷场）：兴趣驱动的自动发言统一过闸。</summary>
        private static bool QuietNow()
        {
            return UserReplyQuiet.IsQuiet(Find.TickManager.TicksGame);
        }

        // ── 伤病脱敏（v0.6.30）：人口/囚犯数来自现成快照，不额外遍历地图 ──
        private int CarePopulation() { return _hasCachedSnapshot ? _cachedSnapshot.population : 0; }
        private int CarePrisoners() { return _hasCachedSnapshot ? _cachedSnapshot.prisoners : 0; }

        private bool CanSendNow()
        {
            RimTalkWatcherSettings s = GetSettings();
            if (s == null) return false;
            if (_pendingAsyncResult != null) return false;
            if (_isAiBusy) return false;
            // v0.6.29：玩家刚说过话 → 先让她把回复说完，冷场期也不抢话（兴趣分照记）
            if (QuietNow()) return false;

            // 兴趣浮动：在 [最短间隔, 最长间隔] 之间按发言欲望取点
            // 欲望 = 事件轻重累积（Major+3/Normal+2/Minor+1，时间衰减）+ 活跃警报微量加成
            // （警报降权：常驻待办不该持续抬高发言欲，8 条常驻警报曾带来 +4 兴趣把间隔压满）
            int minSec = s.globalCooldownMinSec;
            if (minSec < 1) minSec = 1;
            int maxSec = s.globalCooldownSec;
            if (maxSec < minSec) maxSec = minSec;

            int curTick = Find.TickManager.TicksGame;
            float interestT = Math.Min(1f, CurrentInterest() / InterestMaxScore);
            int globalCd = (int)((minSec + (maxSec - minSec) * (1f - interestT)) * 60f);
            if (globalCd < MinCooldownTicks) globalCd = MinCooldownTicks;
            // 缓动恢复：冷场结束后冷却从 1.6× 平滑降回原值（不是一放开就爆豆子）
            globalCd = (int)(globalCd * UserReplyQuiet.RecoverFactor(curTick));

            int sinceComment = curTick - _lastCommentTick;
            if (sinceComment < globalCd) return false;
            if (_consecutiveCount >= 3 && sinceComment < globalCd * 2) return false;

            _lastCommentTick = curTick;
            _consecutiveCount++;
            return true;
        }

        /// <summary>事件发生时累积兴趣分（Major+3 / Normal+2 / Minor+1，随时间衰减）。
        /// scale = 伤病脱敏系数（v0.6.30，默认 1 不影响既有调用）。</summary>
        private void AddInterest(EventWeight w, float scale = 1f)
        {
            float pts = 1f;
            if (w == EventWeight.Normal) pts = 2f;
            else if (w == EventWeight.Major) pts = 3f;
            pts *= scale;
            if (pts <= 0f) return;

            int curTick = Find.TickManager.TicksGame;
            float decay = Math.Max(0f, 1f - ((float)(curTick - _lastInterestTick) / InterestDecayTicks));
            _interestScore = _interestScore * decay + pts;
            if (_interestScore > InterestMaxScore) _interestScore = InterestMaxScore;
            _lastInterestTick = curTick;
        }

        /// <summary>当前兴趣分（衰减后 + 活跃警报微量加成，封顶满值）。</summary>
        private float CurrentInterest()
        {
            int curTick = Find.TickManager.TicksGame;
            float decay = Math.Max(0f, 1f - ((float)(curTick - _lastInterestTick) / InterestDecayTicks));
            float score = _interestScore * decay;
            // 警报降权：常驻待办只是背景存在，0.5→0.1/条 且封顶 4 条（原实现 8 条警报 = 永久 +4 兴趣）
            score += Math.Min(AlertTracker.ActiveCount(), 4) * 0.1f;
            if (score > InterestMaxScore) score = InterestMaxScore;
            return score;
        }

        // ══════════════════════════════════════════════
        //  打破次元壁（本机现实时间感知）
        // ══════════════════════════════════════════════

        /// <summary>
        /// 现实时间感知：早中晚问候 + 游戏时长提醒（直接对屏幕前的玩家说话，打破第四面墙）。
        /// System.DateTime.Now = .NET 本机现实时间（进游戏时会话开始时刻记录）。低频检查，开销极小。
        /// </summary>
        private void CheckRealtimeMeta()
        {
            RimTalkWatcherSettings s = GetSettings();
            if (s == null) return;

            // 现实时间节流：先用游戏 tick 粗门控（~4 秒一次），过门才取 DateTime.Now
            // （原实现每 tick 都取系统时钟——单次几百 ns，纯属白花；tick 门控后开销归零）
            int metaTick = Find.TickManager.TicksGame;
            if (metaTick - _lastMetaCheckTick < 250) return;
            _lastMetaCheckTick = metaTick;

            // 约定检查最优先：玩家亲自托付的事——穿透暂停/静音/不在场（不在场自动顺延，回来补提）
            CheckReminders();

            // ── 以下是她「自己想说的」墙外话的闸门链 ──
            if (ChannelOff("meta")) return;  // 导演台：总暂停或单独静音破次元壁通道
            if (_presence != "here") return; // 你不在，她不对着空气问候
            if (!s.enableMetaComments) return; // 她自己的墙外问候总开关（约定不受它管）

            DateTime now = DateTime.Now;
            if ((now - _lastMetaCheckAt).TotalSeconds < MetaCheckIntervalSeconds) return;
            _lastMetaCheckAt = now;

            try
            {
                // 时段问候（同一天同一时段只一次，去重 key = 日期+时段）；
                // 三个时段窗口玩家可在网页作息面板点击修改（设置 greetMorning/Noon/Evening，默认 5-11/11-14/17-23）
                string seg = "";
                int hour = now.Hour;
                if (InGreetWindow(s.greetMorning, hour)) seg = "morning";
                else if (InGreetWindow(s.greetNoon, hour)) seg = "noon";
                else if (InGreetWindow(s.greetEvening, hour)) seg = "evening";
                // 关键：必须与已问候集合比对（v2：HashSet 记全部日期_时段——作息面板要显示今天发了哪些段）
                string dayKey = now.ToString("yyyyMMdd") + "_" + seg;
                if (seg != "" && !_metaGreetDone.Contains(dayKey)
                    && (now - _lastMetaSentAt).TotalSeconds >= MetaSendCooldownSeconds)
                {
                    // 集合防膨胀：只留今天的键
                    _metaGreetDone.RemoveWhere(k => !k.StartsWith(now.ToString("yyyyMMdd"), StringComparison.Ordinal));
                    StartMetaGreeting(seg, dayKey);
                }

                // 游戏时长提醒（2 小时起，每 2 小时一档：2h/4h/6h…）
                double hours = (now - _sessionStartRealTime).TotalHours;
                int milestone = (int)(hours / 2.0);
                if (milestone >= 1 && milestone > _lastPlaytimeMilestone
                    && (now - _lastMetaSentAt).TotalSeconds >= MetaSendCooldownSeconds)
                {
                    StartMetaPlaytime(milestone * 2, milestone);
                }

                // 悄悄话（墙上便签，不出声）：最低优先级——问候/时长提醒都让路后才轮到她「写点东西给你」
                CheckWhisper();
            }
            catch { }
        }

        /// <summary>早中晚问候：对玩家说一句现实日常的话（打破第四面墙）。</summary>
        private void StartMetaGreeting(string seg, string dayKey)
        {
            if (_isAiBusy || _pendingAsyncResult != null) return;
            _isAiBusy = true;

            try
            {
                string segDesc = seg == "morning" ? "早上" : (seg == "noon" ? "中午" : "晚上");
                double withMin = (DateTime.Now - _sessionStartRealTime).TotalMinutes;
                bool accepted = SendMetaComment("时段问候",
                    "现在是" + segDesc + "，请对玩家本人说一句这个时段的日常问候"
                    + "（吃饭、休息、生活关心之类，打破第四面墙，像朋友一样自然）。"
                    + "不肉麻不啰嗦，不超过 25 字。",
                    "现实时间：" + DateTime.Now.ToString("HH:mm") + "（" + segDesc + "）"
                    + " · 本次会话她已经陪了你约 " + (int)(withMin / 60.0) + " 小时");
                if (accepted) _metaGreetDone.Add(dayKey); // 受理成功才记账（失败/AI 忙不记账→下轮重试不丢）
            }
            catch (Exception ex)
            {
                Log.Warning("[RimTalkWatcher] 时段问候启动异常：" + ex.Message);
                _isAiBusy = false;
            }
        }

        /// <summary>游戏时长提醒：连续玩 X 小时了，关心玩家休息。</summary>
        private void StartMetaPlaytime(int hours, int milestone)
        {
            if (_isAiBusy || _pendingAsyncResult != null) return;
            _isAiBusy = true;

            try
            {
                bool accepted = SendMetaComment("时长提醒",
                    "玩家已经连续游玩约 " + hours + " 小时了，请提醒他休息"
                    + "（起身活动、喝水、活动眼睛，打破第四面墙，关心但不啰嗦）。"
                    + "不超过 25 字。",
                    "连续游玩时间：" + hours + " 小时");
                if (accepted) _lastPlaytimeMilestone = milestone; // 受理成功才记账
            }
            catch (Exception ex)
            {
                Log.Warning("[RimTalkWatcher] 时长提醒启动异常：" + ex.Message);
                _isAiBusy = false;
            }
        }

        /// <summary>欢迎回来：离开 ≥10 分钟回归，她会提一句你离开了多久（AI 忙碌时静默跳过）。</summary>
        private void TryWelcomeBack(double awayMin)
        {
            if (_isAiBusy || _pendingAsyncResult != null) return;
            _isAiBusy = true;
            try
            {
                string dur = awayMin >= 60
                    ? ((int)(awayMin / 60) + " 个多小时" + (awayMin % 60 >= 10 ? "零" + ((int)awayMin % 60) + " 分" : ""))
                    : ((int)awayMin + " 分钟");
                SendMetaComment("欢迎回来",
                    "玩家刚刚离开了约 " + dur + "，现在回来了。请对玩家本人说一句欢迎回来——"
                    + "像朋友一样自然，可以顺口说一句你这段时间一个人看着殖民地的感受，"
                    + "不肉麻不啰嗦，不超过 25 字。",
                    "玩家离开时长：约 " + dur);
                // 不记账——她主动开口，失败就算了（不重试，避免一回来就被补课轰炸）
            }
            catch (Exception ex)
            {
                Log.Warning("[RimTalkWatcher] 欢迎回来启动异常：" + ex.Message);
                _isAiBusy = false;
            }
        }

        /// <summary>晚安：玩家广播「我去睡了」时道一声晚安（说完整个人安静下来——SetPresence 负责暂停）。</summary>
        private void TryGoodnight()
        {
            if (_isAiBusy || _pendingAsyncResult != null) return;
            _isAiBusy = true;
            try
            {
                double withMin = (DateTime.Now - _sessionStartRealTime).TotalMinutes;
                SendMetaComment("晚安",
                    "玩家去睡了。请对玩家本人道一声晚安——像朋友一样，可以顺口提一句今晚陪了他多久，"
                    + "不肉麻不啰嗦，不超过 20 字。",
                    "现实时间：" + DateTime.Now.ToString("HH:mm") + " · 本次会话已陪了约 " + (int)(withMin / 60.0) + " 小时");
            }
            catch (Exception ex)
            {
                Log.Warning("[RimTalkWatcher] 晚安启动异常：" + ex.Message);
                _isAiBusy = false;
            }
        }

        /// <summary>破次元壁消息发送：系统提示 + 对玩家说话指令 → 桥/自直连双路。受理成功返回 true（调用方记账）。
        /// kind = 元评论种类（时段问候/时长提醒/欢迎回来/晚安/约定提醒）——回复落地后进「墙外发言记录」。</summary>
        private bool SendMetaComment(string kind, string promptExtra, string userMsg)
        {
            RimTalkWatcherSettings s = GetSettings();
            int mode = s != null ? s.narratorMode : 0;
            string customName = s != null ? s.customName : "观察者";
            string customPersonality = EffectivePersonality(s);
            string displayName = NarratorHelper.GetDisplayName(mode, customName, _detectedNarrator);
            string intro = mode <= 1 ? NarratorHelper.GetAutoIntro() : "";
            string sysPrompt = NarratorHelper.BuildSystemPrompt(mode, customName, customPersonality, intro);

            string metaPrompt = sysPrompt
                + "\n\n现在你要打破第四面墙，直接对现实中的玩家本人说话"
                + "（不是游戏内角色，是对电脑屏幕前的人）。"
                + promptExtra
                + OutputLanguage.ReplyRule();  // v0.6.6：最终末位锁回复语言

            // B 方案：自发消息不进 RimTalk 单飞槽（防抑制本体聊天），一律自直连
            object req = AICaller.StartQuery(metaPrompt, userMsg, 300);
            if (req == null)
            {
                _isAiBusy = false;
                return false;
            }

            _traceEntry = HandoffTrace.Begin("次元壁问候", kind, "", userMsg, metaPrompt.Length, null);
            _pendingAsyncResult = req;
            _pendingNarratorName = displayName;
            _requestStartTick = Find.TickManager.TicksGame;
            _pendingMetaKind = kind; // 回复落地 → 墙外发言记录（FinishPendingRequest 消费）
            return true;
        }

        // ══════════════════════════════════════════════
        //  次元壁 v2（网页 06 页）：在场状态 / 小约定 / 隔窗聊天
        // ══════════════════════════════════════════════

        /// <summary>你的状态广播（网页 06 页）：here/away/meal/sleep。返回 null=成功，非 null=拒绝原因。</summary>
        private string SetPresence(string status)
        {
            if (status != "here" && status != "away" && status != "meal" && status != "sleep")
                return "未知状态：" + status;
            if (status == _presence) return null; // 幂等：重复广播不重复响应
            string prev = _presence;
            double prevMin = (DateTime.Now - _presenceSince).TotalMinutes;
            _presence = status;
            _presenceSince = DateTime.Now;

            // 状态广播进墙史（她知道你在不在、离开了多久）
            bool wasGone = prev == "away" || prev == "meal" || prev == "sleep";
            if (status == "here" && wasGone && prevMin >= 1)
                WallLogAdd("状态", "你回来了（离开了 " + HumanMinutes(prevMin) + "）");
            else if (status == "here") WallLogAdd("状态", "你在场");
            else if (status == "away") WallLogAdd("状态", "你离开了");
            else if (status == "meal") WallLogAdd("状态", "你去吃饭了");
            else WallLogAdd("状态", "你去睡了");

            if (status == "sleep")
            {
                TryGoodnight();      // 先道晚安（AI 忙就算了——静默更要紧）
                PresencePause();     // 说完/无论说完与否，她整个安静下来等你回来
            }
            else if (status == "away" || status == "meal")
            {
                PresencePause();     // 离开/吃饭：安静（时间线与常识照记）
            }
            else // here
            {
                PresenceResume();    // 只解除「不在场静默」——导演台手按的暂停不碰
                if (wasGone && prevMin >= WelcomeBackMinMinutes)
                    TryWelcomeBack(prevMin);
                // 你不在时到期的约定：CheckReminders 下一轮（~4 秒内）自动补提
            }
            return null;
        }

        /// <summary>不在场静默：她整个安静下来（区别于导演台手按——你回来只解除这一份）。</summary>
        private void PresencePause()
        {
            if (!SpeechPaused) { SpeechPaused = true; _presencePaused = true; }
        }

        /// <summary>回归：只解除不在场静默；导演台手按的暂停保持原样（导演意图优先）。</summary>
        private void PresenceResume()
        {
            if (_presencePaused) { SpeechPaused = false; _presencePaused = false; }
        }

        /// <summary>分钟数的口语表达（“3 分钟”/“2 小时 15 分”）。</summary>
        private static string HumanMinutes(double minutes)
        {
            if (minutes >= 60) return (int)(minutes / 60) + " 小时 " + (int)minutes % 60 + " 分";
            return (int)minutes + " 分钟";
        }

        /// <summary>小约定到点检查（~4 秒粒度）：到点且你在场 → 她主动敲墙提醒；不在场顺延；AI 忙下轮再试（不丢）。</summary>
        /// <summary>时段窗口解析（"开始-结束" 现实小时，如 "5-11"）：hour ∈ [开始, 结束) 才算在窗。
        /// 解析失败/越界一律 false（防御：设置串来自网页，坏值静默回退默认窗口由 ApplySetting 拦截）。</summary>
        private static bool InGreetWindow(string window, int hour)
        {
            int st, en;
            if (!TryParseGreetWindow(window, out st, out en)) return false;
            return hour >= st && hour < en;
        }

        /// <summary>"开始-结束" 解析（容忍 – — 两种横线与空格）：0≤开始&lt;结束≤24，规范串 = "开始-结束"。</summary>
        private static bool TryParseGreetWindow(string val, out int start, out int end)
        {
            start = 0; end = 0;
            if (string.IsNullOrWhiteSpace(val)) return false;
            System.Text.RegularExpressions.Match m = System.Text.RegularExpressions.Regex.Match(
                val.Trim(), @"^(\d{1,2})\s*[-–—]\s*(\d{1,2})$");
            if (!m.Success) return false;
            start = int.Parse(m.Groups[1].Value);
            end = int.Parse(m.Groups[2].Value);
            return start >= 0 && start <= 23 && end >= 1 && end <= 24 && start < end;
        }

        /// <summary>时段问候窗口设置写入（ApplySetting 的三个 greet 键共用）：坏值保持原值不生效。</summary>
        private static bool ApplyGreetWindow(string val, Func<string> old, Action<string> set)
        {
            int st, en;
            if (!TryParseGreetWindow(val, out st, out en)) return false;
            string normalized = st + "-" + en;
            if (normalized != old()) set(normalized); // 幂等：同值不落盘
            return true;
        }

        private void CheckReminders()
        {
            if (_reminders.Count == 0) return;
            DateTime now = DateTime.Now;
            for (int i = 0; i < _reminders.Count; i++)
            {
                WallReminder r = _reminders[i];
                if (r.Fired || r.Due > now) continue;
                if (_presence != "here") return;            // 对空椅子提醒没有意义——等你回来再提
                if (_isAiBusy || _pendingAsyncResult != null) return; // 单 in-flight，下轮再试（不丢）
                r.Fired = FireReminder(r, (now - r.Due).TotalMinutes >= 1.0);
            }
        }

        /// <summary>兑现一条小约定：她主动开口提醒（穿透暂停/静音——那是玩家亲自托付的事）。受理成功返回 true。</summary>
        private bool FireReminder(WallReminder r, bool overdue)
        {
            if (_isAiBusy || _pendingAsyncResult != null) return false;
            _isAiBusy = true;
            try
            {
                bool accepted = SendMetaComment("约定提醒",
                    "这是你和玩家之前的小约定：到点提醒他「" + r.Text + "」。"
                    + (overdue ? "约定时间其实已经过了一点——你等到他回来才提，顺口提一句你记着这事等了一会儿。" : "")
                    + "像朋友兑现承诺一样自然，不啰嗦，不超过 30 字。",
                    "小约定：「" + r.Text + "」· 托付于 " + r.Created.ToString("HH:mm"));
                return accepted;
            }
            catch (Exception ex)
            {
                Log.Warning("[RimTalkWatcher] 约定提醒启动异常：" + ex.Message);
                _isAiBusy = false;
                return false;
            }
        }

        /// <summary>托付一条小约定（网页 06 页）。返回 null=成功，非 null=拒绝原因。</summary>
        private string AddReminder(int minutes, string text)
        {
            // 上限管理：满了先让位已兑现的（会话内列表，FIFO 兜底）
            while (_reminders.Count >= ReminderMax)
            {
                int idx = _reminders.FindIndex(x => x.Fired);
                if (idx < 0) idx = 0;
                _reminders.RemoveAt(idx);
            }
            _reminderSeq++;
            _reminders.Add(new WallReminder
            {
                Id = _reminderSeq,
                Text = text,
                Created = DateTime.Now,
                Due = DateTime.Now.AddMinutes(minutes)
            });
            WallLogAdd("约定", "你托付：「" + text + "」（" + minutes + " 分钟后提醒你）");
            return null;
        }

        /// <summary>取消一条小约定（未兑现的才能取消）。返回 null=成功，非 null=拒绝原因。</summary>
        private string CancelReminder(int id)
        {
            WallReminder r = _reminders.Find(x => x.Id == id);
            if (r == null) return "没有这条约定（可能已兑现）";
            if (r.Fired) return "这条已经提醒过了";
            _reminders.Remove(r);
            WallLogAdd("约定", "你取消了：「" + r.Text + "」");
            return null;
        }

        /// <summary>墙外发言记录（环形）：她的问候/提醒/晚安 + 你的状态广播。</summary>
        private void WallLogAdd(string kind, string text)
        {
            string t;
            try { t = DateTime.Now.ToString("HH:mm"); } catch { t = ""; }
            _wallLog.Add(new WallLogEntry { Time = t, Kind = kind ?? "", Text = text ?? "" });
            while (_wallLog.Count > WallLogMax) _wallLog.RemoveAt(0);
        }

        /// <summary>隔窗聊天记录（环形）：墙外频道双方的消息。game=这句被本地判定在聊游戏（聊标 🎮）。</summary>
        private void WallChatAdd(string who, string text, bool game = false)
        {
            string t;
            try { t = DateTime.Now.ToString("HH:mm"); } catch { t = ""; }
            _wallChat.Add(new WallChatMsg { Time = t, Who = who, Text = text ?? "", Game = game });
            while (_wallChat.Count > WallChatMax) _wallChat.RemoveAt(0);
        }

        // ══════════════════════════════════════════════
        //  悄悄话（墙上的便签）：你贴给她 / 她贴给你——双向留言，不出声
        // ══════════════════════════════════════════════

        /// <summary>留一张悄悄话便签（from=me/her；环形 12，新的把最旧的挤掉）。会话内有效。</summary>
        private void LeaveWhisper(string from, string text)
        {
            string t;
            try { t = DateTime.Now.ToString("HH:mm"); } catch { t = ""; }
            _whispers.Add(new WallWhisper { Time = t, From = from, Text = text ?? "", Read = from != "her" });
            while (_whispers.Count > WhisperMax) _whispers.RemoveAt(0);
        }

        /// <summary>取全部未读的「他贴给你的」便签，拼成注入段（读到即标已读），没有则返回 null。
        /// 注入点：隔窗聊天 + 她的主动悄悄话——他写的话她都会读到。</summary>
        private string TakeUnreadWhispers()
        {
            List<WallWhisper> unread = new List<WallWhisper>();
            for (int i = 0; i < _whispers.Count; i++)
                if (_whispers[i].From == "me" && !_whispers[i].Read) unread.Add(_whispers[i]);
            if (unread.Count == 0) return null;
            string text = "他贴在墙上的悄悄话（便签，写给你的——自然地回应或记住，别假装没看见，别复述「便签」这个词）：";
            for (int i = 0; i < unread.Count; i++)
            {
                text += "\n· " + unread[i].Text + "（" + unread[i].Time + "）";
                unread[i].Read = true; // 读到即标已读
            }
            return text;
        }

        /// <summary>把「她贴给玩家的」未读便签标为已读（网页页签打开时前端发 whisperread）。</summary>
        private void MarkWhispersRead()
        {
            for (int i = 0; i < _whispers.Count; i++)
                if (_whispers[i].From == "her") _whispers[i].Read = true;
        }

        /// <summary>
        /// 她的主动悄悄话检查（挂 CheckRealtimeMeta 的 10 现实分钟门控）——
        /// 以现实人类时间的跨度偶尔留一张：≥90 现实分钟一张 + 触发器评分过线才留。
        /// 触发器（borrow AstrBot 陪伴插件候选池思路）：夜深/陪得久/她的情绪极端（NarratorMood）/
        /// 兴趣高涨/记忆回响（常识库断言）。悄悄话是「写的」——不出声、不进游戏显示。
        /// </summary>
        private void CheckWhisper()
        {
            if (_presence != "here") return;                 // 你不在，她把话留到见面
            RimTalkWatcherSettings st = GetSettings();
            if (st == null || !st.enableMetaComments) return; // 她自己的墙外主动发言总开关
            if (ChannelOff("meta")) return;
            DateTime now = DateTime.Now;
            if ((now - _lastWhisperAt).TotalSeconds < WhisperMinIntervalSeconds) return;
            if (_isAiBusy || _pendingAsyncResult != null) return; // 单 in-flight，下个窗口再看

            // ── 触发器评分（候选池）──
            double sessH = (now - _sessionStartRealTime).TotalHours;
            int score = 0;
            bool lateNight = now.Hour >= 23 || now.Hour < 5;
            bool longSession = sessH >= 3.0;
            float mv = NarratorMood.Valence, ma = NarratorMood.Arousal;
            bool moodExtreme = Math.Abs(mv - 0.5f) >= 0.25f || Math.Abs(ma - 0.5f) >= 0.3f;
            if (lateNight) score += 3;      // 夜深了——最想留话的时候
            if (longSession) score += 2;    // 陪你够久了——惦记现实里的你
            if (moodExtreme) score += 2;    // 她自己有情绪——想说说自己
            if (CurrentInterest() >= InterestMaxScore * 0.75f) score += 1; // 墙内热闹——想分享
            if (score < 2) return;          // 没什么想说的——沉默也是陪伴

            // 记忆回响（30% 概率带一条旧事进便签底稿——「刚才想起一件事」）
            string recall = null;
            if (score < 5 && (now.Second % 10) < 3)
            {
                try { recall = DirectorCurator.BuildRecall(lateNight ? "夜晚" : longSession ? "陪伴" : "日常"); } catch { }
                if (!string.IsNullOrEmpty(recall)) score += 1;
            }
            if (score < 2) return;

            _isAiBusy = true;
            try
            {
                string triggerDesc = lateNight ? "现在很晚了（夜深）"
                    : (longSession ? "这次已经陪玩家约 " + (int)sessH + " 小时了" : "日常时刻");
                if (moodExtreme) triggerDesc += "；你此刻的心情" + (mv < 0.5f ? "偏低落" : "偏轻快") + (ma > 0.6f ? "、有点不平静" : ma < 0.4f ? "、很平静" : "");
                string notes = TakeUnreadWhispers(); // 他有没读的便签 → 借这次读到
                string userMsg = "触发：" + triggerDesc
                    + (recall != null ? "\n你刚想起的旧事（可以化进便签里，不要整段复述）：" + recall : "")
                    + (notes != null ? "\n\n" + notes : "");
                string prompt = "你要写一张悄悄话便签贴在墙上——不出声、不打断游戏，是留给玩家本人的知心话。"
                    + "用你的口吻，像深夜贴在显示器边的一张便利贴。40 字以内，不落款。"
                    + "这不是游戏评论，不要提殖民地数据；如果提墙内的事，只作为你情感的由头。"
                    + OutputLanguage.ReplyRule();
                object req = AICaller.StartQuery(prompt, userMsg, 300);
                if (req == null) { _isAiBusy = false; return; }
                _traceEntry = HandoffTrace.Begin("次元壁悄悄话", lateNight ? "夜深" : longSession ? "陪伴" : "情绪", "", userMsg, prompt.Length, null);
                _pendingAsyncResult = req;
                RimTalkWatcherSettings s2 = GetSettings();
                _pendingNarratorName = NarratorHelper.GetDisplayName(s2 != null ? s2.narratorMode : 0,
                    s2 != null ? s2.customName : "观察者", _detectedNarrator);
                _requestStartTick = Find.TickManager.TicksGame;
                _pendingKind = 4; // 回复落进悄悄话墙（FinishPendingRequest 消费）
                _lastWhisperAt = now; // 受理成功即节流（生成失败也不重试到刷屏——下个窗口再说）
            }
            catch (Exception ex)
            {
                Log.Warning("[RimTalkWatcher] 悄悄话启动异常：" + ex.Message);
                _isAiBusy = false;
            }
        }

        /// <summary>
        /// 隔窗说话（网页 06 页 · 墙外频道）：玩家对「她本人」说话，她以人格口吻回答。
        /// 墙的纪律（渗透四档，wallPermeability）：3=自动（默认）——本地话题判断（词表+实体名）
        /// 这句在聊游戏才带态势一眼，聊现实纯墙外；0=纯墙外——永远不带；1=磨砂窗（手动）——可以
        /// 顺口提一句刚看到的（不带数据）；2=敞开——每句带态势。
        /// 回复除网页聊天记录外也走游戏内显示（她的嘴在游戏里，耳朵在网页）。
        /// 返回 true=受理成功（AI 空闲才受理——单 in-flight）。
        /// </summary>
        private bool StartWallChat(string text)
        {
            _isAiBusy = true;
            try
            {
                RimTalkWatcherSettings s = GetSettings();
                int mode = s != null ? s.narratorMode : 0;
                string customName = s != null ? s.customName : "观察者";
                string customPersonality = EffectivePersonality(s);
                string intro = mode <= 1 ? NarratorHelper.GetAutoIntro() : "";
                string sysPrompt = NarratorHelper.BuildSystemPrompt(mode, customName, customPersonality, intro);

                // 渗透四档（wallPermeability）：3=自动（默认，本地话题判断）/ 0=纯墙外 / 1=磨砂窗（手动）
                // / 2=敞开。磨砂窗（手动）语义 = 她可以顺口提一句刚看到的（不带数据）——自动档的开/关窗
                // 则完全由这句的话题决定。
                int perm = s != null ? s.wallPermeability : 3;
                bool gameTopic = IsGameTopicText(text);
                bool autoMode = perm == 3;
                bool openWindow = perm == 2 || (autoMode && gameTopic);
                string permRule;
                if (perm == 0)
                    permRule = "墙的纪律（纯墙外）：这里只有你们两个人。殖民地里发生的事一句都不提——"
                        + "就算玩家问起游戏，也只轻轻接一句就把话题带回现实这边。";
                else if (autoMode && openWindow)
                    permRule = "墙的纪律（自动·开窗）：他这句话在聊游戏——可以接游戏话题，"
                        + "下面的态势只是一眼背景，别复述精确数字；他要是把话题带回现实，就跟着回现实。";
                else if (autoMode)
                    permRule = "墙的纪律（自动·关窗）：他这句话在聊现实——这里只有你们两个人，"
                        + "殖民地里发生的事一句都不提。";
                else if (openWindow)
                    permRule = "墙的纪律（敞开·手动）：游戏和现实都可以聊。下面的态势只是一眼背景，别复述精确数字。";
                else
                    permRule = "墙的纪律（磨砂窗·手动）：你刚才一直隔着屏幕看殖民地，可以顺口提一句你刚看到的事"
                        + "（用你自己的口吻，不带任何数据），但话题的主场是玩家的现实。";

                string wallPrompt = sysPrompt
                    + "\n\n现在你要打破第四面墙，和现实中的玩家本人隔窗聊天（不是游戏内角色）。"
                    + "像朋友微信聊天那样口语化、有来有回，一次不超过 60 字，别一口气说三句。"
                    + "\n" + permRule
                    + OutputLanguage.ReplyRule();

                StringBuilder user = new StringBuilder();
                user.Append(text);
                int take = Math.Min(6, _wallChat.Count);
                if (take > 0)
                {
                    user.Append("\n\n你们刚才在墙边聊的（接着聊，别重复）：");
                    for (int i = _wallChat.Count - take; i < _wallChat.Count; i++)
                        user.Append("\n").Append(_wallChat[i].Who == "me" ? "玩家：" : "你：").Append(_wallChat[i].Text);
                }
                // 他贴在墙上的悄悄话（未读的）：他留给你的话——自然地回应或记住，别假装没看见
                string notes = TakeUnreadWhispers();
                if (notes != null) user.Append("\n\n").Append(notes);
                if (openWindow)
                {
                    ColonySnapshot snap = _hasCachedSnapshot ? _cachedSnapshot : ColonySnapshot.Collect();
                    user.Append("\n\n殖民地态势（一眼）：\n").Append(BuildSnapshotContext(snap, 0));
                }

                object req = AICaller.StartQuery(wallPrompt, user.ToString(), 400);
                if (req == null) { _isAiBusy = false; return false; }

                _traceEntry = HandoffTrace.Begin("次元壁聊天", gameTopic ? "隔窗·游戏" : "隔窗·现实", text, user.ToString(), wallPrompt.Length, null);
                _pendingAsyncResult = req;
                _pendingNarratorName = NarratorHelper.GetDisplayName(mode, customName, _detectedNarrator);
                _requestStartTick = Find.TickManager.TicksGame;
                _pendingKind = 3; // 回复落进墙外聊天记录（FinishPendingRequest 消费）
                WallChatAdd("me", text, gameTopic); // 玩家这句先落账（受理成功才记）
                return true;
            }
            catch (Exception ex)
            {
                Log.Warning("[RimTalkWatcher] 墙外聊天启动异常：" + ex.Message);
                _isAiBusy = false;
                return false;
            }
        }

        // ══════════════════════════════════════════════
        //  战斗解说（袭击时的实时播报）
        // ══════════════════════════════════════════════

        /// <summary>
        /// 战斗独立张力分（衰减后）——与全局「兴趣分」互不污染：
        /// 长窗口 ~16.7 分钟衰减（比全局 8.3min 更长），战斗余波中平滑回归平常。
        /// 我方伤亡是即时事实，不走这个衰减（见调用处 casualties 加分）。
        /// </summary>
        private float BattleTension()
        {
            if (_battleTensionScore <= 0f) return 0f;
            int curTick = Find.TickManager.TicksGame;
            float decay = Math.Max(0f, 1f - ((float)(curTick - _lastBattleTensionTick) / BattleTensionDecayTicks));
            float score = _battleTensionScore * decay;
            if (score < 0f) score = 0f;
            return score;
        }

        /// <summary>
        /// 战场统计（单次遍历采集，性能专项修复）：
        /// 原实现门控+解说各算各的，同一 tick 最多 7~10 次全图 Pawn 扫描；
        /// 现一次 AllPawnsSpawned 遍历产出全部字段，门控与解说共用同一份结果。
        /// 列表字段惰性分配（无人开火 = 不分配 = 零 GC）。
        /// </summary>
        private struct BattleStats
        {
            public int hostileAlive;                 // 敌方存活未倒地
            public int hostileDowned;                // 敌方倒地（90 秒超时内）
            public int colonistsDowned;              // 我方倒地
            public int colonistsCritical;            // 我方濒危（血线 <30%）
            public int breakImminent;                // 我方濒临精神崩溃
            public List<string> ourFiring;           // 我方开火名单（null=无）
            public List<string> enemyFiring;         // 敌方开火名单（null=无）
            public string focused;                   // 被集火提示（null=无）
            public bool AnyEnemy { get { return hostileAlive > 0 || hostileDowned > 0; } }
        }

        /// <summary>单次遍历采集战场统计（见 BattleStats）。</summary>
        private BattleStats CollectBattleStats()
        {
            BattleStats st = new BattleStats();
            Map map = Find.CurrentMap;
            if (map == null) return st;

            int curTick = Find.TickManager.TicksGame;
            Dictionary<Pawn, int> aimCounts = null;   // 集火计数（惰性分配）

            foreach (Pawn p in map.mapPawns.AllPawnsSpawned)
            {
                if (p == null || p.Dead || p.RaceProps == null) continue;

                // 敌方分支（俘虏/奴隶/非当前敌对 = 不算敌人）
                if (IsEnemyPawn(p, _battleFaction))
                {
                    if (p.Downed)
                    {
                        int firstSeen;
                        if (!_downedEnemyFirstSeen.TryGetValue(p, out firstSeen))
                        {
                            _downedEnemyFirstSeen[p] = curTick;
                            firstSeen = curTick;
                        }
                        if (curTick - firstSeen <= DownedEnemyTimeoutTicks) st.hostileDowned++;
                    }
                    else
                    {
                        st.hostileAlive++;
                        if (IsFiring(p))
                        {
                            if (st.enemyFiring == null) st.enemyFiring = new List<string>();
                            st.enemyFiring.Add(NamedWithWeapon(p));
                        }
                        // 集火侦查：敌人在瞄准谁
                        LocalTargetInfo t;
                        try { t = p.TargetCurrentlyAimingAt; } catch { t = LocalTargetInfo.Invalid; }
                        if (t.IsValid && t.HasThing)
                        {
                            Pawn target = t.Thing as Pawn;
                            if (target != null && target.Faction == Faction.OfPlayer)
                            {
                                if (aimCounts == null) aimCounts = new Dictionary<Pawn, int>();
                                int c;
                                aimCounts.TryGetValue(target, out c);
                                aimCounts[target] = c + 1;
                            }
                        }
                    }
                    continue;
                }

                // 我方分支（殖民者+奴隶；俘虏不算——不参战）
                if (p.Faction == Faction.OfPlayer && !p.IsPrisonerOfColony)
                {
                    if (p.Downed)
                    {
                        st.colonistsDowned++;
                        continue;
                    }
                    try
                    {
                        if (p.health != null && p.health.summaryHealth != null
                            && p.health.summaryHealth.SummaryHealthPercent < 0.3f)
                            st.colonistsCritical++;
                    }
                    catch { }
                    if (p.mindState != null && p.mindState.mentalBreaker != null)
                    {
                        try
                        {
                            if (p.mindState.mentalBreaker.BreakExtremeIsImminent
                                || p.mindState.mentalBreaker.BreakMajorIsImminent)
                                st.breakImminent++;
                        }
                        catch { }
                    }
                    if (IsFiring(p))
                    {
                        if (st.ourFiring == null) st.ourFiring = new List<string>();
                        st.ourFiring.Add(NamedWithWeapon(p));
                    }
                }
            }

            // 倒地敌人跟踪表清理：已死/已离场/已非倒地不再跟踪（防字典无限增长）
            List<Pawn> stale = null;
            foreach (KeyValuePair<Pawn, int> kv in _downedEnemyFirstSeen)
            {
                Pawn dp = kv.Key;
                if (dp == null || dp.Dead || !dp.Spawned || !dp.Downed)
                {
                    if (stale == null) stale = new List<Pawn>();
                    stale.Add(dp);
                }
            }
            if (stale != null)
                for (int i = 0; i < stale.Count; i++) _downedEnemyFirstSeen.Remove(stale[i]);

            // 集火：被 ≥2 名敌人瞄准的我方小人，只报最惨的一个
            if (aimCounts != null)
            {
                Pawn worst = null;
                int worstCount = 0;
                foreach (KeyValuePair<Pawn, int> kv in aimCounts)
                {
                    if (kv.Value > worstCount) { worstCount = kv.Value; worst = kv.Key; }
                }
                if (worst != null && worstCount >= 2)
                    st.focused = NaturalDesc.FocusedOn(worstCount, worst.LabelShort);
            }
            return st;
        }

        /// <summary>小人名字（带武器名——「张三（链式霰弹枪）」；无武器只报名字）。</summary>
        private static string NamedWithWeapon(Pawn p)
        {
            try
            {
                if (p.equipment != null && p.equipment.Primary != null)
                    return p.LabelShort + "（" + p.equipment.Primary.LabelCap + "）";
            }
            catch { }
            return p.LabelShort;
        }

        /// <summary>
        /// 敌人判定：必须是「当前敌对」对象（HostileTo 玩家）——有攻击性才叫敌人。
        /// 防误判：上次袭击派系的人再登场（商队/访客/同盟）不算敌人；已俘虏的不算敌人。
        /// 有锚时在敌对基础上再按派系收窄（区分「这场袭击的敌人」vs 野兽/敌对动物）。
        /// </summary>
        private bool IsEnemyPawn(Pawn p, Faction enemyFaction)
        {
            // 俘虏/奴隶不是战斗敌人（派系虽敌对但已在我方控制下）——防「俘虏被误算成交火中敌人」
            if (p.IsPrisonerOfColony || p.IsSlaveOfColony) return false;
            if (!p.HostileTo(Faction.OfPlayer)) return false;
            if (enemyFaction != null) return p.Faction == enemyFaction;
            return true;
        }

        /// <summary>我方目前关押的俘虏数。</summary>
        private int CountPrisoners()
        {
            Map map = Find.CurrentMap;
            if (map == null) return 0;
            try { return map.mapPawns.PrisonersOfColonyCount; }
            catch { return 0; }
        }

        /// <summary>
        /// 开火判定：小人是否正在执行战斗动作（远程射击/近战攻击——Stance_Busy 持有 verb）。
        /// 与 RimTalk PawnUtil.IsInCombat 同款判定（stances.curStance is Stance_Busy && verb != null），
        /// 但更严格：必须真的在攻击（有 target 且正在瞄/正在打）——站着没开火不算。
        /// </summary>
        private static bool IsFiring(Pawn p)
        {
            if (p == null || p.Dead || p.Downed) return false;
            if (p.stances == null || p.stances.curStance == null) return false;

            Stance stance = p.stances.curStance;
            if (stance is Stance_Busy)
            {
                Stance_Busy busy = (Stance_Busy)stance;
                if (busy.verb == null) return false;
                // 本地判断：攻击类 verb 才算开火——RimWorld 自带分类（反射验证存在）：
                //   verb.verbProps.Ranged     = 远程射击（枪械/弓弩——mod 武器自动覆盖）
                //   verb.verbProps.IsMeleeAttack = 近战攻击（肉搏白刃）
                // 比词库准：mod 武器也自动归类；站着围观/移动中的 Stance_Busy（非攻击 verb）不算
                if (busy.verb.verbProps != null
                    && (busy.verb.verbProps.Ranged || busy.verb.verbProps.IsMeleeAttack))
                    return true;
            }

            return false;
        }

        /// <summary>作战态势摘要（自然语言：我方开火/敌方开火/局面判断/集火提示）。复用单次遍历的统计结果。</summary>
        private string BuildBattleSituation(BattleStats st)
        {
            int ourFiring = st.ourFiring != null ? st.ourFiring.Count : 0;
            int enemyFiring = st.enemyFiring != null ? st.enemyFiring.Count : 0;

            string text = "作战态势（现场判断）：\n";
            if (ourFiring > 0)
                text += "  我方开火：" + ourFiring + " 人（" + string.Join("、", st.ourFiring.ToArray()) + "）\n";
            else
                text += "  我方开火：暂无（机动/躲掩体中）\n";
            if (enemyFiring > 0)
                text += "  敌方开火：" + enemyFiring + " 人（" + string.Join("、", st.enemyFiring.ToArray()) + "）\n";
            else
                text += "  敌方开火：暂无（被压制/逃窜中）\n";
            text += "  局面：" + NaturalDesc.Situation(ourFiring, enemyFiring, st.colonistsDowned, st.colonistsCritical) + "\n";
            if (!string.IsNullOrEmpty(st.focused))
                text += "  集火：" + st.focused + "\n";
            return text;
        }

        /// <summary>战斗解说：跳过全局 CD（紧急时刻快速说话），仍受单 in-flight 串行保护。
        /// 复用门控扫描的 BattleStats（性能专项：不再二次遍历全图）。</summary>
        private void StartBattleComment(BattleStats st)
        {
            if (ChannelOff("battle")) return; // 导演台：总暂停或单独静音战斗通道
            if (_pendingAsyncResult != null) return;
            if (TopicHeat.IsMuted(CommentTopic.Battle)) return; // 导演台静音战斗话题：解说也不开
            if (_pendingAsyncResult != null) return;
            if (_isAiBusy) return;
            _isAiBusy = true;

            try
            {
                ColonySnapshot snap = _cachedSnapshot;
                if (!_hasCachedSnapshot)
                {
                    snap = ColonySnapshot.Collect();
                    _cachedSnapshot = snap;
                    _hasCachedSnapshot = true;
                }

                RimTalkWatcherSettings s = GetSettings();
                int mode = s != null ? s.narratorMode : 0;
                string customName = s != null ? s.customName : "观察者";
                string customPersonality = EffectivePersonality(s);
                string displayName = NarratorHelper.GetDisplayName(mode, customName, _detectedNarrator);
                string intro = mode <= 1 ? NarratorHelper.GetAutoIntro() : "";
                string sysPrompt = NarratorHelper.BuildSystemPrompt(mode, customName, customPersonality, intro);

                string battlePrompt = sysPrompt
                    + "\n\n现在是战况解说：殖民地正在交火。"
                    + "像体育解说员一样实时播报战况：敌人在交火的有几个、倒地被俘虏的有几个、"
                    + "我方有没有人倒地或濒死、俘虏了几个。"
                    + "短促有力，像现场解说。" + OutputLanguage.LengthRule(40, 25);

                // 导演台情绪基调（战斗时紧张度通常被事件自发拉高——解说会越来越紧）
                string battleMood = NarratorMood.PromptFragment();
                if (battleMood != null) battlePrompt += "\n" + battleMood;
                battlePrompt += OutputLanguage.ReplyRule();  // v0.6.6：最终末位锁回复语言

                // 敌我数量状态 + 当前速度（仅中立描述——不把速度当紧迫信号！
                // 玩家可能常年 1 倍速，速度无法区分战斗与日常；紧迫由现场判断（敌方存在）判定）
                int prisoners = CountPrisoners();

                string userMsg = "当前战况：\n"
                    + "  敌方交战：" + st.hostileAlive + "（来犯约 " + _battleInitialCount + "）\n"
                    + "  敌方倒地（可俘虏/可能再起）：" + st.hostileDowned + "\n"
                    + "  我方倒地（待急救）：" + st.colonistsDowned + "\n"
                    + "  我方濒危（血线低，可能倒下）：" + st.colonistsCritical + "\n"
                    + "  我方濒临崩溃（征兆状态，可能随时精神崩溃）：" + st.breakImminent + "\n"
                    + "  我方已俘虏：" + prisoners + "\n"
                    + "  游戏速度：" + Find.TickManager.CurTimeSpeed + "\n";

                // ①作战态势（新增：「哪些小人在开火」——现场判断，自然语言描述）
                string battleSituation = BuildBattleSituation(st);
                if (!string.IsNullOrEmpty(battleSituation))
                    userMsg += "\n" + battleSituation + "\n";

                userMsg += "\n当前殖民地态势：\n" + BuildSnapshotContext(snap, 1);

                // 轻量上下文缓存：AI 自己说过的话（保持连贯，防前后互搏）
                string battleHist = BuildCommentHistoryText();
                if (!string.IsNullOrEmpty(battleHist))
                    userMsg += "\n\n" + battleHist;

                // B 方案：战斗解说不进 RimTalk 单飞槽，一律自直连
                object req = AICaller.StartQuery(battlePrompt, userMsg, 150);
                if (req == null)
                {
                    _isAiBusy = false;
                    return;
                }

                _traceEntry = HandoffTrace.Begin("战斗解说", "战斗", "", userMsg, battlePrompt.Length, null);
                _pendingAsyncResult = req;
                _pendingNarratorName = displayName;
                _requestStartTick = Find.TickManager.TicksGame;
            }
            catch (Exception ex)
            {
                Log.Warning("[RimTalkWatcher] 战斗解说启动异常：" + ex.Message);
                _isAiBusy = false;
            }
        }

        // ══════════════════════════════════════════════
        //  环境评论（非阻塞）
        // ══════════════════════════════════════════════

        private void StartAmbientComment()
        {
            if (ChannelOff("ambient")) return; // 导演台：总暂停或单独静音环境闲聊
            _isAiBusy = true;

            try
            {
                ColonySnapshot snap = _cachedSnapshot;
                if (!_hasCachedSnapshot)
                {
                    snap = ColonySnapshot.Collect();
                    _cachedSnapshot = snap;
                    _hasCachedSnapshot = true;
                }

                RimTalkWatcherSettings s = GetSettings();
                int mode = s != null ? s.narratorMode : 0;
                string customName = s != null ? s.customName : "观察者";
                string customPersonality = EffectivePersonality(s);
                string displayName = NarratorHelper.GetDisplayName(mode, customName, _detectedNarrator);
                string intro = mode <= 1 ? NarratorHelper.GetAutoIntro() : "";
                string sysPrompt = NarratorHelper.BuildSystemPrompt(mode, customName, customPersonality, intro);

                string ambientPrompt = sysPrompt
                    + "\n\n当前没有大事发生。请根据殖民地现况随口说一句话，"
                    + "像是自言自语。调侃天气、日常、动物等都可以。"
                    + OutputLanguage.LengthRule(50, 30);

                // 导演焦点：有热度主题时优先聊「最近有故事的方向」——
                // 同主题涉事人定向瞥 + 故事线一句提示（追溯），不再纯随机。
                // 无焦点（都凉了）→ 原随机好奇心通道保持不变。
                // 导演台焦点覆盖：网页台指了方向就先聊那个（未被静音时）。
                CommentTopic hotTopic = TopicHeat.EffectiveFocus();
                Pawn hotPawn = TopicHeat.PickTopicPawn(hotTopic);
                int pawnMode = 0;
                string focusHint = null;
                if (hotTopic != CommentTopic.Misc)
                {
                    // 故事线提示独立于瞥人：主题有热度但涉事人不在场/已死/已冷却时，
                    // 仍可就事论事提起这条线（否则方向感白丢）
                    string story = TopicHeat.BuildStoryLine(hotTopic, null);
                    if (!string.IsNullOrEmpty(story))
                        focusHint = "最近这条线有点故事（可自然提起，不要复述）：" + story;
                    if (hotPawn != null)
                    {
                        pawnMode = 1; // 瞥人走原有冷却/登记通道，但候选定向（见 BuildSnapshotContext）
                        _directorFocusPawn = hotPawn;
                    }
                }
                if (pawnMode == 0 && s != null && s.attentionToPawns > 0 && Rand.Chance(s.attentionToPawns / 100f))
                {
                    pawnMode = 1;
                }
                string userMsg;
                try
                {
                    userMsg = "当前殖民地态势：\n" + BuildSnapshotContext(snap, pawnMode);
                }
                finally
                {
                    _directorFocusPawn = null; // 异常路径也不残留（防下次战斗/对话瞥人误定向）
                }
                if (!string.IsNullOrEmpty(focusHint))
                    userMsg += "\n\n" + focusHint;

                // 免疫趋势「发言预知」（第 23 轮）：环境闲聊时若医疗方向正热，
                // 顺手把记名人的病情诊断备好——AI 不必等谁病危才知情。
                // 严格限定 hotTopic==Medical：其他主题一次读都不做（冷主题零成本）。
                // D5 修复：HottestTopic 不查静音（只有焦点覆盖分支查）——环境侧必须自查，
                // 否则网页台静音医疗后环境闲聊仍注入诊断，违反「闭嘴」指挥棒。
                if (hotTopic == CommentTopic.Medical && !TopicHeat.IsMuted(hotTopic))
                {
                    string diag = BuildHealthTrendBlock();
                    if (!string.IsNullOrEmpty(diag))
                        userMsg += "\n\n" + diag;
                }

                if (RimContextReader.HasValidConfig)
                {
                    string history = RimContextReader.GetRecentHistory(3);
                    if (!string.IsNullOrEmpty(history))
                        userMsg += "\n\n最近对话记录：\n" + history;
                }

                // 导演台提示（网页注入，一次性消费，可定向）：环境闲聊也吃提示（导演想聊的方向）
                string aHint = ConsumeDirectorHint("ambient");
                if (!string.IsNullOrEmpty(aHint))
                    userMsg += "\n\n导演提示（可顺着这个方向闲聊）： " + aHint;

                // 轻量上下文缓存：AI 自己说过的话（保持连贯，防前后互搏）
                string ambientHist = BuildCommentHistoryText(3); // 导演 token 纪律：环境闲聊也限 3 条
                if (!string.IsNullOrEmpty(ambientHist))
                    userMsg += "\n\n" + ambientHist;

                // 同题续说：环境闲聊又选中同一人/方向时，带上刚才的几句（静音方向不串）
                string ambientThreadKey = TopicHeat.IsMuted(hotTopic) ? null
                    : (hotPawn != null ? TopicHeat.ThreadKey(hotPawn.LabelShort, hotTopic)
                                       : TopicHeat.ThreadKeyOfTopic(hotTopic));
                string ambientThread = TopicHeat.BuildThreadLine(ambientThreadKey, null);
                if (!string.IsNullOrEmpty(ambientThread))
                    userMsg += "\n\n" + ambientThread;

                // 导演台情绪基调
                string ambMood = NarratorMood.PromptFragment();
                if (ambMood != null) ambientPrompt += "\n" + ambMood;

                // 读档回溯感知（若本条是读档后第一条评论）
                string reweave = ConsumeReweaveHint();
                if (reweave != null)
                    ambientPrompt += reweave;
                ambientPrompt += OutputLanguage.ReplyRule();  // v0.6.6：reweave 之后追加，保证末位锁语言

                // B 方案：环境评论不进 RimTalk 单飞槽，一律自直连
                object req = AICaller.StartQuery(ambientPrompt, userMsg, 200);
                if (req == null)
                {
                    _isAiBusy = false;
                    return;
                }

                _traceEntry = HandoffTrace.Begin("环境闲聊", "闲聊", "", userMsg, ambientPrompt.Length, null);
                _pendingAsyncResult = req;
                _pendingNarratorName = displayName;
                _pendingThreadKey = ambientThreadKey;
                TopicHeat.NoteThreadSelection(ambientThreadKey);
                _requestStartTick = Find.TickManager.TicksGame;
            }
            catch (Exception ex)
            {
                Log.Warning("[RimTalkWatcher] 环境评论启动异常：" + ex.Message);
                _isAiBusy = false;
            }
        }

        // ══════════════════════════════════════════════
        //  事件评论（非阻塞）
        // ══════════════════════════════════════════════

        private void StartNarratorComment(string eventType, string description, string extraContext)
        {
            // 网页导演台暂停/静音：事件已进时间线/常识（入口旁挂），只是叙事者不开口
            if (ChannelOff("narrator")) return;

            // 待决信件：正文/选项里的「袭击 / 攻打」是接受之后的假设后果，不是正在发生的战斗。
            // 纪律行在这里一次性注入（核心区，永不被预算砍），且不走战斗词条/武备取材。
            bool pendingLetter = ChoiceLetterGuard.IsPending(eventType, description, extraContext);
            if (pendingLetter)
                extraContext = string.IsNullOrEmpty(extraContext)
                    ? ChoiceLetterGuard.Discipline
                    : ChoiceLetterGuard.Discipline + "\n" + extraContext;

            // 事件语义纠偏（对抗张冠李戴）：系统反馈/玩家操作注入专属纪律行——
            // 「这不是殖民地里发生的事」，防"玩家点蓝图报错 → 叙事者讲成有人盖"式误读
            string disciplined = EventSemantics.ApplyDiscipline(eventType, description, extraContext);
            if (!ReferenceEquals(disciplined, extraContext)) extraContext = disciplined;

            // 导演台话题静音：被静音方向的事件不开口（时间线/常识照记——闭嘴 ≠ 失忆）
            CommentTopic evTopic = pendingLetter ? CommentTopic.Social
                : TopicHeat.Classify(eventType + " " + description);
            if (evTopic != CommentTopic.Misc && TopicHeat.IsMuted(evTopic)) return;

            // P0 修复：单 in-flight 期间不再丢弃事件——最新事件入队，请求完成后补发
            if (_pendingAsyncResult != null || _isAiBusy)
            {
                _queuedTitle = eventType;
                _queuedDesc = description;
                _queuedCtx = extraContext;
                _hasQueuedEvent = true;
                return;
            }
            _isAiBusy = true;

            try
            {
                ColonySnapshot snap = _cachedSnapshot;
                if (!_hasCachedSnapshot)
                {
                    snap = ColonySnapshot.Collect();
                    _cachedSnapshot = snap;
                    _hasCachedSnapshot = true;
                }

                RimTalkWatcherSettings s = GetSettings();
                int mode = s != null ? s.narratorMode : 0;
                string customName = s != null ? s.customName : "观察者";
                string customPersonality = EffectivePersonality(s);
                string displayName = NarratorHelper.GetDisplayName(mode, customName, _detectedNarrator);
                string intro = mode <= 1 ? NarratorHelper.GetAutoIntro() : "";
                string sysPrompt = NarratorHelper.BuildSystemPrompt(mode, customName, customPersonality, intro);

                // 导演台提示（网页注入，一次性消费，可定向）——必须在 BuildUserMessage **之前**
                // 消费（hint 要进 extraContext → 进 prompt；旧顺序在组装之后消费，提示被静默丢弃）
                string dHint = ConsumeDirectorHint("event");
                if (!string.IsNullOrEmpty(dHint))
                    extraContext = string.IsNullOrEmpty(extraContext)
                        ? "导演提示：" + dHint
                        : extraContext + "\n导演提示：" + dHint;

                // 同题续说：本事件主体键（人名优先，退主题）；旧输出注入由 BuildUserMessage 完成
                string threadKey = TopicHeat.ThreadKey(eventType + " " + description, evTopic);
                string userMsg = BuildUserMessage(eventType, description, extraContext, snap, threadKey);

                // 导演台情绪基调（事件自发牵动 + 网页滑杆；接近中性时不注入省 token）
                string evMood = NarratorMood.PromptFragment();
                if (evMood != null) sysPrompt += "\n" + evMood;

                // 导演词条库：机制解释 + 势力背景（匹配到才注入——叙事者解释"为什么"的依据）。
                // 待决信件只按标记查（不拿正文里的「袭击」去命中武备/威胁词条，否则等于换个渠道催防御）。
                string codexQuery = pendingLetter ? ChoiceLetterGuard.Marker : (eventType + " " + description);
                var codexDetail = DirectorCodex.MatchDetailed(codexQuery);
                List<string> codexTriggers = new List<string>();
                List<string> codexHits = new List<string>();
                foreach (KeyValuePair<string, string> p in codexDetail)
                {
                    codexTriggers.Add(p.Key);
                    codexHits.Add(p.Value);
                }
                string codexBlock = DirectorCodex.MatchBlock(codexQuery);
                if (!string.IsNullOrEmpty(codexBlock))
                    userMsg += "\n\n" + codexBlock;
                if (evTopic == CommentTopic.Battle || evTopic == CommentTopic.Social)
                {
                    string facLine = DirectorCodex.FactionsLine();
                    if (!string.IsNullOrEmpty(facLine))
                        userMsg += "\n\n" + facLine;
                }

                // 免疫趋势诊断（第 23 轮）：**只在医疗主题**取数——兴趣选中才算，
                // 冷主题一次读都不做；且只查 TopicHeat 记名的 1~4 人，不遍历全殖民地。
                // 引擎给原料（净变化率/免疫进度），结论（在加重还是好转、来不来得及）我们算。
                if (evTopic == CommentTopic.Medical)
                {
                    string diag = BuildHealthTrendBlock();
                    if (!string.IsNullOrEmpty(diag))
                        userMsg += "\n\n" + diag;
                }

                // 读档回溯感知（若本条是读档后第一条评论）
                string reweave = ConsumeReweaveHint();
                if (reweave != null)
                    sysPrompt += reweave;
                sysPrompt += OutputLanguage.ReplyRule();  // v0.6.6：事件评论最终末位锁回复语言

                if (s != null && s.debugMode)
                    Log.Message("[RimTalkWatcher Debug] 事件=" + eventType + " 模式=" + mode + " 名称=" + displayName);

                // B 方案：事件评论不进 RimTalk 单飞槽，一律自直连
                object req = AICaller.StartQuery(sysPrompt, userMsg, 300);
                if (req == null)
                {
                    _isAiBusy = false;
                    return;
                }

                _traceEntry = HandoffTrace.Begin("事件评论", eventType, description, userMsg, sysPrompt.Length, codexHits, codexTriggers);
                _pendingAsyncResult = req;
                _pendingNarratorName = displayName;
                _pendingThreadKey = threadKey;
                TopicHeat.NoteThreadSelection(threadKey);
                _requestStartTick = Find.TickManager.TicksGame;
                if (_flowWatch) _flowWatchStarted = true; // 全流程测试：请求真的发起了
            }
            catch (Exception ex)
            {
                Log.Error("[RimTalkWatcher] 评论启动异常：" + ex.Message);
                _isAiBusy = false;
            }
        }

        // 免疫趋势诊断的复用缓冲（避免每次评论都分配 List；主线程独占，无并发）
        private static readonly List<Pawn> _trendPawnBuf = new List<Pawn>(4);

        /// <summary>
        /// 组装免疫趋势诊断块。只查医疗主题记名人（现成 TopicHeat.Pawns），
        /// 无记名人时**直接返回 null 不取数**——绝不为了凑内容去遍历全殖民地。
        /// 失败一律 null（fail-open，注入退回静态词条句）。
        /// </summary>
        private static string BuildHealthTrendBlock()
        {
            try
            {
                TopicHeat.FillTopicPawns(CommentTopic.Medical, _trendPawnBuf);
                if (_trendPawnBuf.Count == 0) return null;
                return HealthTrend.DiagnosisBlock(_trendPawnBuf);
            }
            catch { return null; }
            finally { _trendPawnBuf.Clear(); }   // 不持 Pawn 引用跨事件（防已销毁对象滞留）
        }

        private string BuildUserMessage(string eventType, string description, string extraContext, ColonySnapshot snap,
            string threadKey)
        {
            // 策展层接管（DirectorCurator）：态势/瞥人/召回/资源取材/预算组装全在策展层，
            // 这里只传评论史 + 同题续说旧输出 + 捕获注入清单（使用反馈对账随本请求保存）
            string threadLine = TopicHeat.BuildThreadLine(threadKey, eventType + " " + description);
            string msg = DirectorCurator.BuildEventUserMessage(
                eventType, description, extraContext, snap, BuildCommentHistoryText(3), threadLine);
            // 任务簿（v0.6.34）：只在相关/值得注意时注入短背景——不塞完整清单，不催接。
            try
            {
                int nowTick = Find.TickManager != null ? Find.TickManager.TicksGame : 0;
                string questCtx = QuestLedger.BuildContext(
                    eventType + " " + description + " " + extraContext, nowTick, 4);
                if (!string.IsNullOrEmpty(questCtx)) msg += "\n\n" + questCtx;
            }
            catch { }
            _pendingInjectedRecall = DirectorCurator.SnapshotInjected();
            _pendingRecallDetail = DirectorCurator.SnapshotRecallDetail();
            return msg;
        }


        private static string CleanComment(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return null;
            string text = raw.Trim();
            if (text.StartsWith("```"))
            {
                int i = text.IndexOf('\n');
                if (i >= 0) text = text.Substring(i + 1);
                int e = text.LastIndexOf("```");
                if (e >= 0) text = text.Substring(0, e);
                text = text.Trim();
            }
            // 结构归一：无论 AI 返回 {"text":"…"}（我方约定）还是
            // [{"name":"…","text":"…"}]（RimTalk 预设/服务端结构化输出格式），
            // 统一提取 text 字段拼成纯评论，防原始 JSON 直接上屏。
            string extracted = ExtractCommentJson(text);
            if (extracted != null) return extracted;
            if (text.StartsWith("{"))
            {
                int s = text.IndexOf('"');
                if (s >= 0) text = text.Substring(s);
            }
            if (text.StartsWith("\"") && text.EndsWith("\""))
                text = text.Substring(1, text.Length - 2);
            string[] prefixes = { "\"content\":\"", "\"reply\":\"", "评论：", "观察者：", "Watcher: ", "Narrator: " };
            foreach (string p in prefixes)
            {
                if (text.StartsWith(p))
                {
                    text = text.Substring(p.Length);
                    break;
                }
            }
            if (text.EndsWith("\"")) text = text.Substring(0, text.Length - 1);
            text = text.Trim();
            return string.IsNullOrEmpty(text) ? null : text;
        }

        /// <summary>
        /// 从 JSON 评论中提取纯文本：支持 {"text":"…"} 单对象与
        /// [{"name":"…","text":"…"},…] 数组（RimTalk 预设输出格式/服务端结构化输出）。
        /// 非 JSON 或无 text 字段返回 null（走原有清洗兜底）。手写扫描，net48/net10 通用。
        /// </summary>
        private static string ExtractCommentJson(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            text = text.Trim();
            if (!text.StartsWith("{") && !text.StartsWith("[")) return null;

            var parts = new List<string>();
            int i = 0;
            while (i < text.Length)
            {
                // 找下一个 "text" 键（跳过字符串值内部的同名文本）
                int key = JsonUtil.IndexOfKey(text, "text", i);
                if (key < 0) break;
                int colon = text.IndexOf(':', key + 6);
                if (colon < 0) break;
                int q = colon + 1;
                while (q < text.Length && char.IsWhiteSpace(text[q])) q++;
                if (q >= text.Length || text[q] != '"') { i = key + 6; continue; }
                string val = JsonUtil.ReadJsonString(text, ref q);
                if (!string.IsNullOrEmpty(val)) parts.Add(val.Trim());
                i = q;
            }
            if (parts.Count == 0) return null;
            string joined = string.Join(" ", parts.ToArray());
            return string.IsNullOrEmpty(joined) ? null : joined;
        }

        private static string FormatIncidentContext(IncidentParms parms)
        {
            if (parms == null) return "";
            string info = "";
            if (parms.target != null) info += "地点：" + parms.target.GetType().Name + "  ";
            if (parms.faction != null) info += "派系：" + parms.faction.Name + "(" + parms.faction.def.defName + ")  ";
            // P2 修复：威胁值档位化（不报精确点数——演出不精确量化）
            if (parms.points > 0) info += "来犯规模：" + ThreatTierOf(parms.points) + "  ";
            if (parms.pawnCount > 0) info += "敌人数：" + parms.pawnCount;
            return info;
        }

        /// <summary>来袭规模档位（按威胁点数）：<300小股骚扰 / <1000中等威胁 / ≥1000大举入侵。</summary>
        private static string ThreatTierOf(float points)
        {
            if (points < 300f) return "小股骚扰";
            if (points < 1000f) return "中等威胁";
            return "大举入侵";
        }

        /// <summary>导演焦点 Pawn（环境评论定向瞥人用；仅 StartAmbientComment 内瞬态赋值）。</summary>
        private Pawn _directorFocusPawn;

        /// <summary>殖民地态势 4 行（评论与对话共用）。</summary>
        private string BuildSnapshotContext(ColonySnapshot snap, int pawnMode, string playerText = null)
        {
            // pawnMode: 0=纯全局（环境评论·无好奇心） / 1=短档案1人（环境评论·瞥一眼某人） / 2=对话全维度
            string result = "  人口：" + snap.population + "  囚犯：" + snap.prisoners
                + "  驯服动物：" + snap.tamedAnimals + "  野生动物：" + snap.wildAnimals
                + "  武装小人：" + snap.armedPawns + "\n"
                // P2 修复：财富/食物档位化（演出不精确量化——不报银币数、不报「营养总量当天数」的假天数）
                + "  经济水平：" + snap.wealthTier
                + "  食物储备：" + snap.foodTier + "\n"
                // 季节/温度 = 背景层：在场但不主动提供话题（防「锁死话题」——别每句都引到温度/季节）
                // 温度用自然语言（「冷得发抖」而不是「-6.4°C」——演出不精确量化）
                + "  背景：季节" + snap.season + "，" + NaturalDesc.Temperature(snap.temperature)
                + "（仅作背景参考，除非与当前讨论直接相关，不要主动提起）";

            // 关键人物——按模式附带（附过的人进 EventMemory 冷却，冷却内不重复附 = 注意力自然游移）
            if (pawnMode > 0 && snap.keyPawns != null && snap.keyPawns.Count > 0 && RimContextReader.HasValidConfig)
            {
                // 未冷却候选；全冷却则随机 1 人轻度回望（既不无视，也不反复盯）
                List<Pawn> candidates = new List<Pawn>();
                for (int i = 0; i < snap.keyPawns.Count; i++)
                {
                    if (!EventMemory.IsOnCooldown(snap.keyPawns[i].LabelShort))
                        candidates.Add(snap.keyPawns[i]);
                }
                if (candidates.Count == 0)
                    candidates.Add(snap.keyPawns[Rand.RangeInclusive(0, snap.keyPawns.Count - 1)]);

                if (pawnMode == 1)
                {
                    // 短档案：只 1 人，一行 [名字（职称）：正在做X，心情Y]
                    // 导演焦点优先（最近有故事的人）；无焦点或焦点已冷却 → 随机
                    Pawn pick = (_directorFocusPawn != null && candidates.Contains(_directorFocusPawn))
                        ? _directorFocusPawn
                        : candidates[Rand.RangeInclusive(0, candidates.Count - 1)];
                    string shortCtx = RimContextReader.GetPawnContextShort(pick);
                    if (!string.IsNullOrEmpty(shortCtx))
                    {
                        // 「一瞥：」——活动读取与画面有走动/时间差，AI 不得当既定事实断言（防态势不准）
                        result += "\n一瞥：" + shortCtx;
                        EventMemory.Register(pick.LabelShort, EventWeight.Minor);
                    }
                }
                else
                {
                    // 对话全维度：随机取 ≤2 人（Fisher 式乱序，避免永远是前几个）
                    int take = Math.Min(2, candidates.Count);
                    for (int n = 0; n < take; n++)
                    {
                        int idx = Rand.RangeInclusive(n, candidates.Count - 1);
                        Pawn swap = candidates[n];
                        candidates[n] = candidates[idx];
                        candidates[idx] = swap;
                    }
                    for (int n = 0; n < take && n < candidates.Count; n++)
                    {
                        string pawnCtx = RimContextReader.GetPawnContext(candidates[n]);
                        if (!string.IsNullOrEmpty(pawnCtx))
                        {
                            result += "\n" + pawnCtx;
                            EventMemory.Register(candidates[n].LabelShort, EventWeight.Minor);
                        }
                    }
                }
            }

            // 回望池：最近重大事件（偶尔提及，不反复）
            string recallText = EventMemory.BuildRecallText();
            if (!string.IsNullOrEmpty(recallText))
                result += "\n" + recallText + "\n";

            // 当前警报快照（食物不足/缺御寒衣物/缺研究项目等，≤3 条）——RimWorld Alert 实时状态
            string alertSnap = AlertTracker.Snapshot();
            if (!string.IsNullOrEmpty(alertSnap))
                result += "\n" + alertSnap;

            // 任务簿（v0.6.34）：玩家问「任务/委托」或点名任务、或有值得注意的任务时才附短背景；
            // 普通寒暄不塞清单（BuildContext 内部沉默），避免每句话都被任务簿带跑。
            if (pawnMode == 2)
            {
                try
                {
                    int nowTick = Find.TickManager != null ? Find.TickManager.TicksGame : 0;
                    string questCtx = QuestLedger.BuildContext(playerText ?? "", nowTick, 3);
                    if (!string.IsNullOrEmpty(questCtx)) result += "\n\n" + questCtx;
                }
                catch { }
            }

            return result;
        }

        /// <summary>①状态级去重签名：态势数字串（没实质变化 = 不反复评价环境）。ColonySnapshot 是 struct。</summary>
        private static string BuildAmbientStatusKey(ColonySnapshot snap)
        {
            return snap.population + "|" + snap.prisoners + "|" + snap.tamedAnimals + "|" + snap.wildAnimals
                + "|" + snap.armedPawns + "|" + snap.wealth.ToString("F0") + "|" + snap.foodDays.ToString("F1")
                + "|" + snap.season + "|" + snap.hour + "|" + snap.temperature.ToString("F0");
        }
    }
}
