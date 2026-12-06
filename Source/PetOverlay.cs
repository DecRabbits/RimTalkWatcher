using UnityEngine;
using Verse;

namespace RimTalkWatcher
{
    /// <summary>
    /// 桌宠（Pet）覆盖层：多图集状态机动画。
    ///
    /// 图集由 Tools/pet_sheet_repack.py 预处理：检测每帧真实 bbox，
    /// 统一底边对齐重排到规整网格（343x338/格），帧间零漂移零串帧；
    /// 全部图集以 pet_walk 角色身高为基准归一化，状态切换不跳变。
    /// 全部 5 列 x 3 行 = 15 帧，行优先（第 0 帧 = 左上角）。
    ///
    /// 状态与图集（Textures/Pet/ 下，可选素材缺失时自动跳过对应状态）：
    ///   pet_walk      走路（循环 + 屏幕内左右巡逻）      [必须]
    ///   pet_idle_1~3  站立待机（呼吸/眨眼，循环，3 张轮换）[可选，缺省时由 Walk 兼任待机]
    ///   pet_sit       蹲下犯困（前 10 帧，一次性）        [必须]
    ///   pet_sleep     睡觉（循环）                       [必须]
    ///   pet_wake      无独立图：sit 后 5 帧「揉眼惊醒」   [必须，随 sit]
    ///   pet_greet     打招呼（一次性，点击摸摸时播）      [可选]
    ///   pet_alert     受惊闪躲（一次性，大事件时播）      [可选]
    ///   pet_flee      惊吓逃跑（源图朝右；奔跑循环 + 到边缘后减速站定）[可选，缺省时用 walk 加速凑合]
    ///
    /// 行为流：
    ///   Wake → Idle(有) / Walk(无 idle 图)
    ///   Idle 计时到 → Sit(50%) / Walk(50%)
    ///   Walk 计时到 → Idle(有) / Sit(35%) / 继续走(65%)
    ///   Sit 播完 → Sleep → 计时到 → Wake → ...
    ///   点击摸摸：Sleep/Sit → Wake；其余 → Greet(有) / 原地重播
    ///   大事件（Major 袭击/信件）→ Alert 一次性（10s 冷却），播完回原状态
    ///   子弹飞过 → Flee：奔跑帧循环冲向屏幕边缘 → 到位后播减速站定帧并躲藏
    ///
    /// 性能：无 Tick 逻辑，纯 OnGUI + 实时时间驱动（暂停也动画）；
    /// 每个绘制事件仅 1 次 UV 计算 + 1 次 DrawTextureWithTexCoords。
    /// 活动区域：巡逻/逃跑/拖拽都避开屏幕底部 160px 命令条（BottomUIReserve），
    /// 且命令条区域内的点击不拦截——桌宠永远不会挡住小人技能按钮。
    /// </summary>
    public class PetOverlay : MapComponent
    {
        // ── 图集（懒加载；路径相对 Textures/ 目录） ──
        private static Texture2D _walkTex, _sitTex, _sleepTex, _greetTex, _alertTex, _fleeTex;
        private static Texture2D[] _idleTexs;   // 待机 3 张轮换
        private static bool _texAttempted;
        private static bool _texMissing;   // 必须素材缺失 → 整体不显示

        private const string TexPathWalk = "Pet/pet_walk";
        private const string TexPathIdle1 = "Pet/pet_idle_1";
        private const string TexPathIdle2 = "Pet/pet_idle_2";
        private const string TexPathIdle3 = "Pet/pet_idle_3";
        private const string TexPathSit = "Pet/pet_sit";
        private const string TexPathSleep = "Pet/pet_sleep";
        private const string TexPathGreet = "Pet/pet_greet";
        private const string TexPathAlert = "Pet/pet_alert";
        private const string TexPathFlee = "Pet/pet_flee";

        private const int Cols = 5;
        private const int Rows = 3;
        private const int FrameCount = Cols * Rows; // 15
        private const int SitSettleFrames = 10;     // sit 前 10 帧：蹲下犯困
        private const int WakeStartFrame = 10;      // sit 后 5 帧：揉眼惊醒
        private const int FleeRunFrames = 7;        // flee 前 7 帧：奔跑循环（源图朝右）

        // ── 状态机 ──
        private enum PetState { Idle, Walk, Sit, Sleep, Wake, Greet, Alert, Flee }
        private PetState _state = PetState.Walk;
        private PetState _stateBeforeAlert = PetState.Walk; // Alert 播完回去
        private static int _idleSheet;       // 当前待机图集序号（每次进 Idle 随机换）
        private float _stateEnterTime = -1f;
        private float _idleDuration = 20f;
        private float _walkDuration = 12f;
        private float _sleepDuration = 45f;

        // 帧率（帧/秒）——整体偏慢才自然：15 帧图 3s 播完一圈
        private const float FpsIdle = 4f;
        private const float FpsWalk = 5f;
        private const float FpsSit = 6f;
        private const float FpsSleep = 3f;
        private const float FpsWake = 5f;
        private const float FpsGreet = 8f;
        private const float FpsAlert = 8f;

        // ── 巡逻移动（仅 Walk 状态）──
        private float _walkDir = 1f;
        // 每个走路循环（15 帧）前进的距离 = 0.6 倍身宽（约两步），由动画节奏反推速度，
        // 保证脚落地与位移同步、不滑步。速度随 petScale 等比缩放。
        private const float StridePerCycle = 0.6f;

        // ── 世界反应（低频采样，性能开销微秒级）──
        // 每 SampleInterval 把桌宠屏幕位置经相机反查为地图格子，扫半径 DangerRadius 的
        // 格子圈：发现 Projectile → 吓跑（Flee）；发现走动的小人 → 让路（瞬移侧跳）。
        private float _sampleTimer;
        private float _dodgeCooldown;
        private float _fleeDir = -1f;        // 逃跑方向：-1 左 / 1 右（朝最近屏幕边缘）
        private float _fleeHideStart = -1f;  // 冲到边缘后开始躲藏的时刻
        private const float SampleInterval = 0.25f;  // 采样周期（现实秒）
        private const float DangerRadius = 3f;       // 子弹警戒半径（格）
        private const float PawnRadius = 2f;         // 小人让路半径（格）
        private const float DodgeCooldownSec = 2.5f; // 让路冷却
        private const float DodgeShift = 110f;       // 让路位移（px）
        private const float FleeSpeedMult = 4f;      // 逃跑速度倍率
        private const float FleeHideSec = 4f;        // 冲到边缘后的躲藏时长
        private const float FpsFlee = 9f;            // 逃跑腿速

        // ── 大事件冷却 ──
        private static float _lastAlertTime = -999f;
        private const float AlertCooldown = 10f;

        // ── 布局/交互 ──
        private Rect _petRect = Rect.zero;
        private bool _dragging;
        private bool _dragMoved;
        private Vector2 _dragOffset;
        private const float DragThreshold = 6f;

        // 底部 UI 预留高度：RimWorld 底部命令条（选中小人的技能/指令按钮等）所在区域。
        // 桌宠巡逻/逃跑/被拖拽都不会进入这条带，也不会拦截落在这条带里的鼠标点击，
        // 否则走到按钮上方会挡住玩家点技能。
        private const float BottomUIReserve = 160f;

        // 绘制尺寸：图集格尺寸 x scale（重排后角色约占格 90%）
        private const float FallbackCellW = 343f;
        private const float FallbackCellH = 338f;

        private static float CellW
        {
            get { return _walkTex != null ? _walkTex.width / (float)Cols : FallbackCellW; }
        }
        private static float CellH
        {
            get { return _walkTex != null ? _walkTex.height / (float)Rows : FallbackCellH; }
        }
        private static float DrawW(float scale) { return CellW * scale; }
        private static float DrawH(float scale) { return CellH * scale; }

        private static PetOverlay _current;
        public static PetOverlay Current { get { return _current; } }

        private static RimTalkWatcherSettings Settings
        {
            get
            {
                RimTalkWatcherMod m = RimTalkWatcherMod.Instance;
                return m != null ? m.Settings : null;
            }
        }

        public PetOverlay(Map map) : base(map)
        {
            _current = this;
        }

        public override void MapRemoved()
        {
            base.MapRemoved();
            if (_current == this) _current = null;
        }

        // ══════════════════════════════════════════════
        //  外部事件入口
        // ══════════════════════════════════════════════

        /// <summary>大事件（Major 袭击/信件）→ 惊讶一拍。由 WorldComp 调用，10s 冷却。</summary>
        public static void NotifyAlert()
        {
            PetOverlay p = _current;
            if (p == null || !_texAttempted || _texMissing || _alertTex == null) return;
            float now = Time.unscaledTime;
            if (now - _lastAlertTime < AlertCooldown) return;
            if (p._state == PetState.Sleep || p._state == PetState.Sit) return; // 睡觉不被吵醒
            _lastAlertTime = now;
            p._stateBeforeAlert = p._state;
            p.SetState(PetState.Alert);
        }

        // ══════════════════════════════════════════════
        //  状态机
        // ══════════════════════════════════════════════

        private static Texture2D TexOf(PetState st)
        {
            switch (st)
            {
                case PetState.Idle: return IdleTex;
                case PetState.Walk: return _walkTex;
                case PetState.Sleep: return _sleepTex;
                case PetState.Greet: return _greetTex;
                case PetState.Alert: return _alertTex;
                case PetState.Flee: return _fleeTex != null ? _fleeTex : _walkTex; // 逃跑缺图时用走路图加速播
                default: return _sitTex; // Sit / Wake 共用坐姿图集
            }
        }

        /// <summary>Flee 是否使用专属奔跑图集（朝向与 walk 相反：源图朝右）。</summary>
        private static bool FleeDedicated { get { return _fleeTex != null; } }

        /// <summary>当前待机图集（3 张轮换；全缺时返回 null）。</summary>
        private static Texture2D IdleTex
        {
            get
            {
                if (_idleTexs == null) return null;
                for (int i = 0; i < _idleTexs.Length; i++)
                {
                    Texture2D t = _idleTexs[(_idleSheet + i) % _idleTexs.Length];
                    if (t != null) return t;
                }
                return null;
            }
        }

        /// <summary>该状态是否可用（可选素材缺失时降级）。</summary>
        private static bool StateAvailable(PetState st)
        {
            switch (st)
            {
                case PetState.Idle: return _idleTexs != null && IdleTex != null;
                case PetState.Greet: return _greetTex != null;
                case PetState.Alert: return _alertTex != null;
                default: return true; // Walk/Sit/Sleep/Wake 必须素材，缺失已在 EnsureTextures 拦截
            }
        }

        /// <summary>待机等价态：有站姿用站姿，否则走路巡逻兼任。</summary>
        private PetState RestState()
        {
            return StateAvailable(PetState.Idle) ? PetState.Idle : PetState.Walk;
        }

        private void SetState(PetState s)
        {
            _state = s;
            _stateEnterTime = Time.unscaledTime;
            switch (s)
            {
                case PetState.Idle:
                    _idleSheet = Random.Range(0, 3); // 每次待机随机换一张图集，45 帧素材轮着看
                    _idleDuration = Random.Range(15f, 35f);
                    break;
                case PetState.Walk: _walkDuration = Random.Range(8f, 20f); break;
                case PetState.Sleep: _sleepDuration = Random.Range(30f, 75f); break;
            }
        }

        private float FpsOf(PetState s)
        {
            switch (s)
            {
                case PetState.Idle: return FpsIdle;
                case PetState.Walk: return FpsWalk;
                case PetState.Sleep: return FpsSleep;
                case PetState.Wake: return FpsWake;
                case PetState.Greet: return FpsGreet;
                case PetState.Alert: return FpsAlert;
                case PetState.Flee: return FpsFlee;
                default: return FpsSit;
            }
        }

        /// <summary>当前应绘制的帧序号（0..14）。</summary>
        private int CurrentFrame()
        {
            float elapsed = Time.unscaledTime - _stateEnterTime;
            float fps = FpsOf(_state);
            int f = (int)(elapsed * fps);
            switch (_state)
            {
                case PetState.Idle:
                case PetState.Walk:
                case PetState.Sleep:
                    return f % FrameCount;                                     // 循环
                case PetState.Flee:
                    if (_fleeHideStart < 0f)
                        return f % FleeRunFrames;                              // 奔跑段循环
                    // 到边缘后：减速站定段播一遍，定格在末帧（惊魂未定站着）
                    int g = (int)((Time.unscaledTime - _fleeHideStart) * FpsFlee);
                    return FleeRunFrames + Mathf.Min(g, FrameCount - 1 - FleeRunFrames);
                case PetState.Sit:
                    return Mathf.Min(f, SitSettleFrames - 1);                  // 蹲下犯困
                case PetState.Wake:
                    return WakeStartFrame + Mathf.Min(f, FrameCount - 1 - WakeStartFrame); // 揉眼惊醒
                case PetState.Greet:
                case PetState.Alert:
                    return Mathf.Min(f, FrameCount - 1);                       // 一次性，播完停在末帧
            }
            return 0;
        }

        /// <summary>一次性状态的帧数（播完即跳转）；循环态返回 -1。</summary>
        private static int OneShotFrames(PetState s)
        {
            switch (s)
            {
                case PetState.Sit: return SitSettleFrames;
                case PetState.Wake: return FrameCount - WakeStartFrame;
                case PetState.Greet:
                case PetState.Alert: return FrameCount;
                default: return -1;
            }
        }

        /// <summary>状态推进与降级。</summary>
        private void AdvanceStateMachine()
        {
            float elapsed = Time.unscaledTime - _stateEnterTime;
            int oneShot = OneShotFrames(_state);
            float fps = FpsOf(_state);

            // 一次性动画播完
            if (oneShot > 0 && elapsed * fps >= oneShot)
            {
                switch (_state)
                {
                    case PetState.Sit: SetState(PetState.Sleep); return;
                    case PetState.Wake: SetState(RestState()); return;
                    case PetState.Greet: SetState(RestState()); return;
                    case PetState.Alert: SetState(StateAvailable(_stateBeforeAlert) ? _stateBeforeAlert : RestState()); return;
                }
            }

            switch (_state)
            {
                case PetState.Idle:
                    if (elapsed >= _idleDuration)
                        SetState(Random.value < 0.5f ? PetState.Sit : PetState.Walk);
                    break;
                case PetState.Walk:
                    if (elapsed >= _walkDuration)
                    {
                        if (StateAvailable(PetState.Idle)) SetState(PetState.Idle);
                        else if (Random.value < 0.35f) SetState(PetState.Sit);
                        else { _walkDuration = Random.Range(8f, 20f); } // 继续走
                    }
                    break;
                case PetState.Sleep:
                    if (elapsed >= _sleepDuration) SetState(PetState.Wake);
                    break;
                case PetState.Flee:
                {
                    // 冲到屏幕边缘后开始计时，躲够 FleeHideSec 再回来
                    if (_fleeHideStart < 0f)
                    {
                        float w = DrawW(Settings.petScale);
                        bool atEdge = (_fleeDir < 0f && Settings.petX <= 0.5f)
                                   || (_fleeDir > 0f && Settings.petX >= Verse.UI.screenWidth - w - 0.5f);
                        if (atEdge) _fleeHideStart = Time.unscaledTime;
                    }
                    else if (Time.unscaledTime - _fleeHideStart >= FleeHideSec)
                        SetState(RestState());
                    break;
                }
            }
        }

        private void Poke()
        {
            switch (_state)
            {
                case PetState.Sleep:
                case PetState.Sit:
                    SetState(PetState.Wake);
                    break;
                case PetState.Greet:
                case PetState.Alert:
                case PetState.Flee:
                    // 播放中忽略连点
                    break;
                default:
                    if (StateAvailable(PetState.Greet)) SetState(PetState.Greet);
                    else SetState(RestState()); // 重播待机/走路
                    break;
            }
        }

        // ══════════════════════════════════════════════
        //  绘制入口
        // ══════════════════════════════════════════════

        public override void MapComponentOnGUI()
        {
            if (Verse.Current.ProgramState != ProgramState.Playing) return;

            RimTalkWatcherMod mod = RimTalkWatcherMod.Instance;
            RimTalkWatcherSettings s = mod != null ? mod.Settings : null;
            if (s == null || !s.enablePet) return;

            EnsureTextures();
            if (_texMissing) return;

            if (_stateEnterTime < 0f) SetState(RestState());
            AdvanceStateMachine();
            LayoutPetRect(s);

            if (_state == PetState.Walk) PatrolMove(s);
            else if (_state == PetState.Flee) FleeMove(s);

            SampleWorld(s);
            HandleInput(s);
            DrawPet();
        }

        private static void EnsureTextures()
        {
            if (_texAttempted) return;
            _texAttempted = true;
            _walkTex = ContentFinder<Texture2D>.Get(TexPathWalk, false);
            _sitTex = ContentFinder<Texture2D>.Get(TexPathSit, false);
            _sleepTex = ContentFinder<Texture2D>.Get(TexPathSleep, false);
            _idleTexs = new Texture2D[]
            {
                ContentFinder<Texture2D>.Get(TexPathIdle1, false),
                ContentFinder<Texture2D>.Get(TexPathIdle2, false),
                ContentFinder<Texture2D>.Get(TexPathIdle3, false),
            };
            _greetTex = ContentFinder<Texture2D>.Get(TexPathGreet, false);
            _alertTex = ContentFinder<Texture2D>.Get(TexPathAlert, false);
            _fleeTex = ContentFinder<Texture2D>.Get(TexPathFlee, false);

            string missing = null;
            if (_walkTex == null) missing = Append(missing, "pet_walk");
            if (_sitTex == null) missing = Append(missing, "pet_sit");
            if (_sleepTex == null) missing = Append(missing, "pet_sleep");
            if (missing != null)
            {
                _texMissing = true;
                Log.Warning("[RimTalkWatcher] 桌宠必需贴图缺失（" + missing + "），桌宠不显示。");
            }
        }

        private static string Append(string list, string item)
        {
            return list == null ? item : list + "|" + item;
        }

        private void LayoutPetRect(RimTalkWatcherSettings s)
        {
            float w = DrawW(s.petScale), h = DrawH(s.petScale);
            if (s.petX < 0f || s.petY < 0f)
            {
                // 首次运行：左下角，但避开底部命令条
                s.petX = 24f;
                s.petY = Verse.UI.screenHeight - h - BottomUIReserve - 8f;
            }
            if (_petRect.width != w || _petRect.height != h
                || _petRect.x != s.petX || _petRect.y != s.petY)
                _petRect = new Rect(s.petX, s.petY, w, h);
            ClampPetRect(s);
        }

        private static void ClampPetRect(RimTalkWatcherSettings s)
        {
            float w = DrawW(s.petScale), h = DrawH(s.petScale);
            s.petX = Mathf.Clamp(s.petX, -w * 0.5f, Verse.UI.screenWidth - w * 0.5f);
            // 底部不允许越过命令条预留带（桌宠整个身体都在条带上方）
            float maxY = Mathf.Max(0f, Verse.UI.screenHeight - h - BottomUIReserve);
            s.petY = Mathf.Clamp(s.petY, 0f, maxY);
        }

        /// <summary>Walk 状态的巡逻移动（速度由走路动画节奏反推，脚步与位移同步不滑步）。</summary>
        private void PatrolMove(RimTalkWatcherSettings s)
        {
            float dt = Time.unscaledDeltaTime;
            if (dt <= 0f) return;
            float w = DrawW(s.petScale);
            // 速度 = 每循环位移(0.6 身宽) / 循环时长(15帧 / FpsWalk)
            float speed = w * StridePerCycle * FpsWalk / FrameCount;
            float nextX = s.petX + _walkDir * speed * dt;
            if (nextX < 0f) { nextX = 0f; _walkDir = 1f; }
            if (nextX > Verse.UI.screenWidth - w) { nextX = Verse.UI.screenWidth - w; _walkDir = -1f; }
            s.petX = nextX;
            _petRect.x = nextX;
        }

        /// <summary>Flee 状态的逃跑移动：高速冲向最近屏幕边缘，到达后躲着不动。</summary>
        private void FleeMove(RimTalkWatcherSettings s)
        {
            if (_fleeHideStart >= 0f) return; // 已到位，躲藏中
            float dt = Time.unscaledDeltaTime;
            if (dt <= 0f) return;
            float w = DrawW(s.petScale);
            float speed = w * StridePerCycle * FpsWalk / FrameCount * FleeSpeedMult;
            float nextX = s.petX + _fleeDir * speed * dt;
            if (nextX < 0f) nextX = 0f;
            if (nextX > Verse.UI.screenWidth - w) nextX = Verse.UI.screenWidth - w;
            s.petX = nextX;
            _petRect.x = nextX;
        }

        // ══════════════════════════════════════════════
        //  世界反应：低频采样地图，遇子弹逃跑 / 遇小人让路
        // ══════════════════════════════════════════════

        /// <summary>
        /// 每 SampleInterval（0.25s）把桌宠屏幕中心经相机反查为地图格子，
        /// 扫半径内格子找 Projectile（→ 吓跑）和 Pawn（→ 让路）。
        /// 一次采样约 40 次格子查询，微秒级；无 Tick 逻辑，游戏暂停时采样照跑但世界静止，结果一致。
        /// </summary>
        private void SampleWorld(RimTalkWatcherSettings s)
        {
            float dt = Time.unscaledDeltaTime;
            _sampleTimer -= dt;
            if (_dodgeCooldown > 0f) _dodgeCooldown -= dt;
            if (_sampleTimer > 0f) return;
            _sampleTimer = SampleInterval;

            Map map = base.map;
            if (map == null) return;

            // 屏幕坐标（UI 左上原点）→ 地图位置 → 格子（Verse.UI.UIToMapPosition，1.7 API）
            Vector3 mapPos = Verse.UI.UIToMapPosition(_petRect.center);
            IntVec3 cell = IntVec3.FromVector3(mapPos);
            if (!cell.InBounds(map)) return;

            bool danger = false;
            int pawnRelX = 0; // 小人相对桌宠的格差（<0 在左，>0 在右），用于让路方向
            CellRect rect = CellRect.CenteredOn(cell, (int)DangerRadius);
            foreach (IntVec3 c in rect.ClipInsideMap(map))
            {
                foreach (Thing t in c.GetThingList(map))
                {
                    if (t is Projectile) { danger = true; break; }
                    if (t is Pawn && !t.Destroyed && (float)(c.x - cell.x) * (c.x - cell.x) + (float)(c.z - cell.z) * (c.z - cell.z) <= PawnRadius * PawnRadius)
                        pawnRelX = c.x - cell.x;
                }
                if (danger) break;
            }

            // 子弹飞过：睡觉也会被吓醒，朝最近屏幕边缘跑
            if (danger)
            {
                if (_state != PetState.Flee)
                {
                    _fleeDir = s.petX < Verse.UI.screenWidth * 0.5f ? -1f : 1f;
                    _fleeHideStart = -1f;
                    SetState(PetState.Flee);
                }
                return;
            }

            // 小人走近：侧跳让路（睡觉不被打扰；Flee 中不叠加）
            if (pawnRelX != 0 && _dodgeCooldown <= 0f
                && _state != PetState.Flee && _state != PetState.Sleep)
            {
                // 往远离小人的方向跳；正对时往屏幕空侧跳
                float dir = pawnRelX < 0 ? 1f : pawnRelX > 0 ? -1f : (_walkDir > 0f ? -1f : 1f);
                s.petX = Mathf.Clamp(s.petX + dir * DodgeShift, 0f, Verse.UI.screenWidth - DrawW(s.petScale));
                _petRect.x = s.petX;
                _dodgeCooldown = DodgeCooldownSec;
            }
        }

        private void DrawPet()
        {
            Texture2D tex = TexOf(_state);
            if (tex == null) return;

            int f = CurrentFrame();
            int col = f % Cols;
            int row = f / Cols;

            // Unity UV 原点在左下；图集第 0 行在顶部 → v 翻转
            Rect uv = new Rect(
                col / (float)Cols,
                1f - (row + 1) / (float)Rows,
                1f / (float)Cols,
                1f / (float)Rows);

            // 源素材质朝左画：往右走时水平镜像（UV 宽度取负），否则会「太空步倒走」；
            // flee 专属图源图朝右，方向相反；flee 缺图借用 walk 时与 walk 同向
            bool mirror;
            if (_state == PetState.Flee)
                mirror = FleeDedicated ? _fleeDir < 0f : _fleeDir > 0f;
            else
                mirror = _state == PetState.Walk && _walkDir > 0f;
            if (mirror)
                uv = new Rect(uv.x + uv.width, uv.y, -uv.width, uv.height);

            GUI.DrawTextureWithTexCoords(_petRect, tex, uv, true);
        }

        // ══════════════════════════════════════════════
        //  交互：拖拽移动 + 点击摸摸
        // ══════════════════════════════════════════════

        private void HandleInput(RimTalkWatcherSettings s)
        {
            Event ev = Event.current;
            if (ev == null) return;

            switch (ev.type)
            {
                case EventType.MouseDown:
                    // 双保险：即使桌宠矩形与底部命令条重叠（极端缩放/布局过渡），
                    // 落在命令条区域内的点击也不拦截，让 RimWorld 正常处理技能按钮
                    if (ev.button == 0 && _petRect.Contains(ev.mousePosition)
                        && ev.mousePosition.y < Verse.UI.screenHeight - BottomUIReserve)
                    {
                        _dragging = true;
                        _dragMoved = false;
                        _dragOffset = ev.mousePosition - _petRect.position;
                        ev.Use();
                    }
                    break;

                case EventType.MouseDrag:
                    if (_dragging && ev.button == 0)
                    {
                        Vector2 next = ev.mousePosition - _dragOffset;
                        if (!_dragMoved && (next - _petRect.position).sqrMagnitude
                            > DragThreshold * DragThreshold)
                            _dragMoved = true;
                        if (_dragMoved)
                        {
                            s.petX = next.x;
                            s.petY = next.y;
                            ClampPetRect(s);
                            _petRect.position = new Vector2(s.petX, s.petY);
                            ev.Use();
                        }
                    }
                    break;

                case EventType.MouseUp:
                    if (_dragging && ev.button == 0)
                    {
                        _dragging = false;
                        if (_dragMoved)
                        {
                            s.Write(); // 位置持久化
                        }
                        else
                        {
                            Poke(); // 点击 = 摸摸
                        }
                        ev.Use();
                    }
                    break;
            }
        }
    }
}
