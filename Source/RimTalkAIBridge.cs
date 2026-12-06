using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using RimWorld;
using Verse;

namespace RimTalkWatcher
{
    /// <summary>
    /// RimTalk AI 管道桥（段 H2）：
    /// 优先走 RimTalk.Service.AIService.Query&lt;TalkResponse&gt;，获得 RimTalk 的重试、
    /// ApiHistory、配额统计与多格式解析；反射调用，不编译期依赖 RimTalk.dll。
    /// 单槽回调安全：桥外由 WorldComp 保证单 in-flight（_isAiBusy），
    /// 失败 / 不可用 → 调用方回退 AICaller 自直连。
    /// 注意：RimTalk 管道反序列化 TalkResponse 需要 AI 输出 JSON，因此桥会
    /// 在 system 提示尾部追加 JSON 输出约束（{"text":"评论"}）。
    /// </summary>
    public static class RimTalkAIBridge
    {
        // 单槽：后台线程写，主线程 Tick 读（null=未完成；""=已完成但无文本）
        public static volatile string PendingReplyText;

        private static bool _available;
        private static MethodInfo _queryMethod;          // AIService.Query<T>
        private static MethodInfo _isBusyMethod;         // AIService.IsBusy()（让路闸门）
        private static ConstructorInfo _talkRequestCtor; // TalkRequest(string, Pawn, Pawn, TalkType)
        private static PropertyInfo _contextProp;        // TalkRequest.Context
        private static object _talkTypeOther;

        static RimTalkAIBridge()
        {
            try { Setup(); }
            catch { _available = false; }
        }

        public static bool IsAvailable
        {
            get { return _available && _queryMethod != null && _talkRequestCtor != null; }
        }

        private static void Setup()
        {
            Type aiService = GenTypes.GetTypeInAnyAssembly("RimTalk.Service.AIService");
            Type talkRequest = GenTypes.GetTypeInAnyAssembly("RimTalk.Data.TalkRequest");
            Type talkResponse = GenTypes.GetTypeInAnyAssembly("RimTalk.Data.TalkResponse");
            if (aiService == null || talkRequest == null || talkResponse == null) return;

            MethodInfo query = aiService.GetMethod("Query", BindingFlags.Public | BindingFlags.Static);
            if (query == null || !query.IsGenericMethodDefinition) return;
            _queryMethod = query.MakeGenericMethod(talkResponse);

            _isBusyMethod = aiService.GetMethod("IsBusy",
                BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);

            foreach (ConstructorInfo ci in talkRequest.GetConstructors(
                BindingFlags.Public | BindingFlags.Instance))
            {
                if (ci.GetParameters().Length == 4)
                {
                    _talkRequestCtor = ci;
                    break;
                }
            }
            if (_talkRequestCtor == null) return;

            _contextProp = talkRequest.GetProperty("Context", BindingFlags.Public | BindingFlags.Instance);

            Type talkType = GenTypes.GetTypeInAnyAssembly("RimTalk.Source.Data.TalkType");
            if (talkType != null)
                _talkTypeOther = Enum.Parse(talkType, "Other", true);

            _available = true;
        }

        /// <summary>
        /// 发起一条 RimTalk 管道请求；false=不可用/启动失败（调用方回退自直连）。
        /// 仅限玩家主动对话使用。Watcher 自发评论一律走 AICaller 自直连（B 方案）：
        /// RimTalk 全局单飞 _busy，TalkType.Other 占槽且无抢占权，会三重抑制本体聊天
        /// （GenerateTalk 拒绝 / 聊天冷却每 tick 被重置 / Interaction 请求被丢弃），
        /// 即使发前查 IsBusy 让路，自身 in-flight 的几秒仍会卡住本体——故彻底不进槽。
        /// </summary>
        public static bool TryStart(string system, string user)
        {
            if (!IsAvailable) return false;
            // 玩家对话保留让路闸门：本体正忙时不挤占（返回 false → 调用方自直连）。
            if (RimTalkIsBusy()) return false;
            try
            {
                string sys = system
                    + "\n\n你只能输出一个 JSON 对象：{\"text\":\"你的评论\"}。不要输出任何其他内容。";

                // TalkRequest 需要非 null Initiator（RimTalk ApiHistory 会访问 Initiator.LabelShort）
                Pawn initiator = GetInitiatorPawn();
                if (initiator == null) return false; // 无地图/无殖民者 → 回退自直连

                object request = _talkRequestCtor.Invoke(new object[] { user, initiator, null, _talkTypeOther });
                if (request == null) return false;
                if (_contextProp != null) _contextProp.SetValue(request, sys, null);

                Task task = (Task)_queryMethod.Invoke(null, new object[] { request });
                if (task == null) return false;

                task.ContinueWith(t =>
                {
                    string text = null;
                    try
                    {
                        if (!t.IsFaulted && !t.IsCanceled)
                        {
                            object result = t.GetType().GetProperty("Result").GetValue(t, null);
                            if (result != null)
                            {
                                PropertyInfo textProp = result.GetType().GetProperty("Text",
                                    BindingFlags.Public | BindingFlags.Instance);
                                if (textProp != null) text = textProp.GetValue(result, null) as string;
                            }
                        }
                        else if (t.Exception != null)
                        {
                            Log.Warning("[RimTalkWatcher] RimTalk AIService 请求异常：" +
                                t.Exception.GetBaseException().Message);
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Warning("[RimTalkWatcher] 桥结果读取失败：" + ex.Message);
                    }
                    PendingReplyText = text ?? "";
                }, System.Threading.Tasks.TaskScheduler.Default);

                return true;
            }
            catch (Exception ex)
            {
                Log.Warning("[RimTalkWatcher] 桥启动失败（已回退自直连）：" + ex.Message);
                return false;
            }
        }

        /// <summary>RimTalk 管道是否正忙（含本体聊天/玩家对话）。反射失败按忙处理（保守让路）。</summary>
        private static bool RimTalkIsBusy()
        {
            if (_isBusyMethod == null) return true;
            try
            {
                return (bool)_isBusyMethod.Invoke(null, null);
            }
            catch
            {
                return true;
            }
        }

        /// <summary>主线程轮询：null=未完成/不可用；""=已完成但无文本。</summary>
        public static string Poll()
        {
            return PendingReplyText;
        }

        /// <summary>
        /// 取一个当前地图的自由殖民者作为 TalkRequest 发言者（仅用于 RimTalk 日志标记）。
        /// 若地图不存在或无殖民者，返回 null → 桥回退自直连。
        /// </summary>
        private static Pawn GetInitiatorPawn()
        {
            try
            {
                if (Find.CurrentMap != null && Find.CurrentMap.mapPawns != null)
                {
                    List<Pawn> colonists = Find.CurrentMap.mapPawns.FreeColonists;
                    if (colonists != null && colonists.Count > 0) return colonists[0];
                }
            }
            catch { }
            return null;
        }

        /// <summary>取走槽（完成消费后调用，避免反复轮询同一条）。</summary>
        public static void Consume()
        {
            PendingReplyText = null;
        }

        /// <summary>超时/重置时清槽。</summary>
        public static void Reset()
        {
            PendingReplyText = null;
        }
    }
}