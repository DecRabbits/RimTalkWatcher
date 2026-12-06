using System;
using Verse;

namespace RimTalkWatcher
{
    /// <summary>
    /// 叙事者情绪两轴（记忆插件逆向笔记功能卡⑦「情绪三轴」的轻量版）：
    ///   valence 心情（0 低沉 ~ 1 愉悦）、arousal 紧张度（0 松弛 ~ 1 紧绷）。
    /// 两个来源：
    ///   ① 事件自发牵动（Memorize 旁挂：Major 袭击抬紧张、死亡压心情、研究完成提心情）；
    ///   ② 网页导演台滑杆直控（导演手段：想让叙事者「今天状态不对劲」就拨一下）。
    /// 以 0.5 为中性，按 ~1 游戏日线性拉回中性（情绪总会平复）。
    /// 注入方式：PromptFragment() 拼进叙事者 system prompt——「自然融入措辞，不要直说心情」。
    /// 不持久化：情绪本来就是暂态，读档回中性天经地义。
    /// </summary>
    public static class NarratorMood
    {
        private static float _valence = 0.5f;
        private static float _arousal = 0.5f;
        private static int _lastTick = -1;

        // ── 手动超控模式（网页 DR.01「超控手动」）──
        // 自动=大肥鱼接管：事件牵动+缓回中性 0.5；手动=导演设基线：事件仍智能牵动，
        // 但衰减回归导演设的基线而非恒中性（「基于此进行智能调整」）。不持久化（暂态）。
        private static bool _manual = false;
        private static float _baseV = 0.5f, _baseA = 0.5f;

        /// <summary>是否手动超控中（快照镜像给网页锁态）。</summary>
        public static bool Manual { get { return _manual; } }
        public static float BaseV { get { return _baseV; } }
        public static float BaseA { get { return _baseA; } }

        /// <summary>进入手动超控：当前情绪定格为基线（进入时前端先 Set 中性点=基线中性）。</summary>
        public static void EnterManual()
        {
            _manual = true;
            _baseV = _valence; _baseA = _arousal;
            TouchTick();
        }

        /// <summary>交还自动：清基线，衰减目标回中性 0.5（大肥鱼重新接管）。</summary>
        public static void ExitManual()
        {
            _manual = false;
            _baseV = 0.5f; _baseA = 0.5f;
            TouchTick();
        }

        /// <summary>事件自发牵动（dv/da = 增量，正负皆可；手动模式下同样生效=智能调整）。</summary>
        public static void Stir(float dv, float da)
        {
            _valence = Clamp(_valence + dv);
            _arousal = Clamp(_arousal + da);
        }

        /// <summary>网页直控（0~1，防抖交给前端；两端留 0.02 余量防死区）。
        /// 手动模式下直控同时重定基线（导演拨到哪，智能调整就围绕哪）。</summary>
        public static void Set(float v, float a)
        {
            _valence = Clamp(v);
            _arousal = Clamp(a);
            if (_manual) { _baseV = _valence; _baseA = _arousal; }
            TouchTick();
        }

        /// <summary>向目标衰减（自动=中性 0.5；手动=导演基线）。WorldComp 发布节奏调用，增量按 elapsed 折算。</summary>
        public static void Decay()
        {
            int now = 0;
            try { now = Find.TickManager != null ? Find.TickManager.TicksGame : 0; } catch { }
            if (_lastTick < 0) { TouchTick(); return; }
            float elapsed = Math.Max(0, now - _lastTick);
            TouchTick();
            if (elapsed <= 0) return;
            // 1 游戏日（60000 tick）线性走完一半距离
            float f = Math.Min(1f, elapsed / 60000f);
            float tv = _manual ? _baseV : 0.5f;
            float ta = _manual ? _baseA : 0.5f;
            _valence += (tv - _valence) * f;
            _arousal += (ta - _arousal) * f;
        }

        /// <summary>当前（衰减后）心情。</summary>
        public static float Valence
        {
            get
            {
                Decay();
                return _valence;
            }
        }

        /// <summary>当前（衰减后）紧张度。</summary>
        public static float Arousal
        {
            get
            {
                Decay();
                return _arousal;
            }
        }

        /// <summary>语气基调片段（接近目标返回 null——不白占 token）。
        /// 目标=自动中性 0.5 / 手动基线：手动基线偏离中性时即使情绪已回归基线也持续注入
        /// （导演要的就是「今天状态不对劲」的持续基调）。</summary>
        public static string PromptFragment()
        {
            float v = Valence;
            float a = Arousal;
            float tv = _manual ? _baseV : 0.5f;
            float ta = _manual ? _baseA : 0.5f;
            if (Math.Abs(v - tv) < 0.06f && Math.Abs(a - ta) < 0.06f
                && Math.Abs(tv - 0.5f) < 0.06f && Math.Abs(ta - 0.5f) < 0.06f) return null;

            string mood;
            if (v < 0.3f) mood = "低沉压抑";
            else if (v < 0.45f) mood = "略带忧虑";
            else if (v <= 0.6f) mood = "平静";
            else if (v <= 0.75f) mood = "轻快";
            else mood = "愉悦";

            string energy;
            if (a < 0.3f) energy = "松弛慵懒";
            else if (a < 0.45f) energy = "松弛";
            else if (a <= 0.6f) energy = "平静";
            else if (a <= 0.75f) energy = "紧绷";
            else energy = "紧张兴奋";

            return "语气基调（自然融入措辞，不要直接报告心情）：你此刻心情偏「" + mood
                + "」，状态偏「" + energy + "」。";
        }

        private static float Clamp(float x)
        {
            if (x < 0.02f) return 0.02f;
            if (x > 0.98f) return 0.98f;
            return x;
        }

        private static void TouchTick()
        {
            try { _lastTick = Find.TickManager != null ? Find.TickManager.TicksGame : 0; } catch { }
        }
    }
}
