using System;
using System.Collections.Generic;

namespace DesktopAssistant
{
    /// <summary>
    /// Modular skill routing context passed to pluggable ISkillHandler instances.
    /// Keeps new feature modules decoupled from IntentRouter core orchestration.
    /// </summary>
    public sealed class SkillRouteContext
    {
        public string RawText { get; private set; }
        public string NormalizedText { get; private set; }
        public bool AllowLlm { get; private set; }
        public bool OfflineMode { get; private set; }
        public DateTime NowLocal { get; private set; }

        public SkillRouteContext(
            string rawText,
            string normalizedText,
            bool allowLlm,
            bool offlineMode,
            DateTime nowLocal)
        {
            RawText = rawText ?? "";
            NormalizedText = normalizedText ?? "";
            AllowLlm = allowLlm;
            OfflineMode = offlineMode;
            NowLocal = nowLocal;
        }
    }

    /// <summary>
    /// Contract for independent, pluggable skill handlers.
    /// Adding or removing a capability only requires registering or unregistering its handler.
    /// Return null only when no action was taken. SpokenText is the only opt-in speech output.
    /// </summary>
    public interface ISkillHandler
    {
        string SkillId { get; }
        int Priority { get; }
        bool Enabled { get; set; }
        RouteResult TryHandle(SkillRouteContext context);
    }

    /// <summary>
    /// Thread-safe registry for modular ISkillHandler instances, dispatched in ascending Priority order.
    /// </summary>
    public sealed class SkillRegistry
    {
        private readonly object syncLock = new object();
        private readonly List<ISkillHandler> handlers = new List<ISkillHandler>();

        public void Register(ISkillHandler handler)
        {
            if (handler == null) throw new ArgumentNullException("handler");
            if (String.IsNullOrWhiteSpace(handler.SkillId))
                throw new ArgumentException("SkillId cannot be empty.", "handler");

            lock (syncLock)
            {
                for (int i = handlers.Count - 1; i >= 0; i--)
                {
                    if (String.Equals(handlers[i].SkillId, handler.SkillId, StringComparison.OrdinalIgnoreCase))
                        handlers.RemoveAt(i);
                }
                handlers.Add(handler);
                handlers.Sort(delegate(ISkillHandler a, ISkillHandler b)
                {
                    int cmp = a.Priority.CompareTo(b.Priority);
                    if (cmp != 0) return cmp;
                    return String.Compare(a.SkillId, b.SkillId, StringComparison.OrdinalIgnoreCase);
                });
            }
        }

        public bool Unregister(string skillId)
        {
            if (String.IsNullOrWhiteSpace(skillId)) return false;
            lock (syncLock)
            {
                for (int i = handlers.Count - 1; i >= 0; i--)
                {
                    if (String.Equals(handlers[i].SkillId, skillId, StringComparison.OrdinalIgnoreCase))
                    {
                        handlers.RemoveAt(i);
                        return true;
                    }
                }
                return false;
            }
        }

        public bool SetEnabled(string skillId, bool enabled)
        {
            if (String.IsNullOrWhiteSpace(skillId)) return false;
            lock (syncLock)
            {
                for (int i = 0; i < handlers.Count; i++)
                {
                    if (String.Equals(handlers[i].SkillId, skillId, StringComparison.OrdinalIgnoreCase))
                    {
                        handlers[i].Enabled = enabled;
                        return true;
                    }
                }
                return false;
            }
        }

        public List<string> ListRegisteredIds()
        {
            lock (syncLock)
            {
                List<string> ids = new List<string>(handlers.Count);
                for (int i = 0; i < handlers.Count; i++)
                    ids.Add(handlers[i].SkillId);
                return ids;
            }
        }

        public RouteResult TryDispatch(SkillRouteContext context)
        {
            if (context == null) return null;
            List<ISkillHandler> snapshot;
            lock (syncLock)
            {
                if (handlers.Count == 0) return null;
                snapshot = new List<ISkillHandler>(handlers);
            }

            for (int i = 0; i < snapshot.Count; i++)
            {
                ISkillHandler handler = snapshot[i];
                try
                {
                    if (!handler.Enabled) continue;
                    RouteResult res = handler.TryHandle(context);
                    if (res == null) continue;
                    res.IsSkillReply = true;
                    return res;
                }
                catch (Exception)
                {
                    // 操作可能已部分完成，不再交给其他技能或模型重试，也不回显异常正文。
                    return new RouteResult
                    {
                        Channel = RouteChannel.LocalFastPath, IntentName = "skill.error",
                        CardTitle = "技能执行异常", ReplyText = "无法确认执行结果，已停止后续操作。",
                        SpokenText = "技能执行遇到了问题，请先核对结果。", IsSkillReply = true
                    };
                }
            }
            return null;
        }
    }
}
