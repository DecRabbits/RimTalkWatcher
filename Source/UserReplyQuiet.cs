using System;

namespace RimTalkWatcher
{
    /// <summary>
    /// 玩家回复后的「兴趣收割压制」（v0.6.29，会话内、不入存档）：
    /// 玩家开口 → 导演先闭嘴，把 AI 回复让给他；回复落地后再冷场一段，最后缓动恢复原节奏。
    ///
    /// 只压「什么时候说」，不压「发生了什么」——事件登记、兴趣分、时间线、常识照常记录
    /// （与导演台静音同纪律：闭嘴 ≠ 失忆）。
    ///
    /// 纯 tick 状态机，不依赖 RimWorld 类型 → 可离线断言。硬截止 _quietUntil 同时兜底：
    /// 任何路径漏掉 End，最多压制一个请求超时+余量，绝不永久闭嘴。
    /// </summary>
    public static class UserReplyQuiet
    {
        /// <summary>回复落地后的冷场时长（3000 tick ≈ 50 秒 @1x，1.25 游戏小时）。</summary>
        public const int QuietAfterReplyTicks = 3000;

        /// <summary>缓动窗口（6000 tick ≈ 100 秒 @1x）：冷却从 1.6× 平滑降回 1×。</summary>
        public const int RecoverTicks = 6000;

        /// <summary>缓动期最多再加 60% 冷却（刚回完就爆豆子的反制）。</summary>
        public const float RecoverMaxBonus = 0.6f;

        private static bool _pending;
        private static int _quietUntil = int.MinValue;
        private static int _recoverUntil = int.MinValue;

        /// <summary>当前是否处于强压制/冷场期（所有兴趣驱动的自动发言闭嘴）。</summary>
        public static bool IsQuiet(int now)
        {
            return now < _quietUntil;
        }

        /// <summary>缓动系数：压制结束后从 1+RecoverMaxBonus 线性降到 1。</summary>
        public static float RecoverFactor(int now)
        {
            if (now >= _recoverUntil) return 1f;
            float t = (float)(_recoverUntil - now) / RecoverTicks;
            if (t > 1f) t = 1f;
            if (t < 0f) t = 0f;
            return 1f + RecoverMaxBonus * t;
        }

        /// <summary>玩家发信真的送出去了：立刻压制到请求结束（hardCapTicks 兜底）。</summary>
        public static void Begin(int now, int hardCapTicks)
        {
            _pending = true;
            _quietUntil = now + hardCapTicks;
            _recoverUntil = int.MinValue;
        }

        /// <summary>回复落地/失败/超时：进入冷场 + 缓动恢复（非对话请求调用无效）。</summary>
        public static void End(int now)
        {
            if (!_pending) return;
            _pending = false;
            _quietUntil = now + QuietAfterReplyTicks;
            _recoverUntil = _quietUntil + RecoverTicks;
        }

        /// <summary>压制剩余秒数（网页沉默诊断用；不在压制期返回 0）。</summary>
        public static int QuietRemainSec(int now)
        {
            return IsQuiet(now) ? (_quietUntil - now) / 60 : 0;
        }

        /// <summary>读档/换图重置（防跨存档、防 tick 回拨让旧截止落到未来）。</summary>
        public static void Reset()
        {
            _pending = false;
            _quietUntil = int.MinValue;
            _recoverUntil = int.MinValue;
        }
    }
}
