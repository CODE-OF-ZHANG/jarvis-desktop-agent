using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace DesktopAssistant
{
    public enum RouteChannel
    {
        SecurityBlocked = 0,
        LocalFastPath = 1,
        LlmSmartPath = 2,
        OfflineFallback = 3,
        L2Notice = 4,
        L2ScreenExplain = 5,
        L2ActionRequest = 6,
        AppCloseConfirm = 7,
        MusicSearchAction = 8
    }

    public sealed class RouteResult
    {
        public RouteChannel Channel { get; set; }
        public string IntentName { get; set; }
        public string ReplyText { get; set; }
        public string SpokenText { get; set; }
        internal bool IsSkillReply { get; set; }
        public string CardTitle { get; set; }
        public string CardSubtext { get; set; }
        public string ScreenQuestion { get; set; }
        public L2ActionRequest ActionRequest { get; set; }
        public AppCloseRequest CloseRequest { get; set; }
        public MusicSearchRequest MusicRequest { get; set; }
        public long ElapsedMs { get; set; }
        public long FirstSentenceLatencyMs { get; set; }
        public bool UsedStreaming { get; set; }
        public bool StreamingFallback { get; set; }
        public bool WasCancelled { get; set; }
        public string ReplyEmotion { get; set; }
        public bool WantsFollowUpListen { get; set; }
        public List<string> ToolsUsed { get; set; }
        public List<string> CompletedEffects { get; set; }
        public List<AssistantCardAction> Actions { get; set; }

        public string EffectiveSpokenText
        {
            get
            {
                if (PrivateReply) return "";
                return !String.IsNullOrWhiteSpace(SpokenText) ? SpokenText : ReplyText;
            }
        }

        public bool PrivateReply
        {
            get
            {
                // 扩展技能只能播明确提供的安全摘要，不能按意图名称推断正文可公开。
                if (IsSkillReply && (String.IsNullOrWhiteSpace(SpokenText) || PrivateAnalysis.Sensitive(SpokenText)))
                    return true;
                return Channel == RouteChannel.L2ActionRequest ||
                    Channel == RouteChannel.AppCloseConfirm ||
                    Regex.IsMatch(IntentName ?? "", @"^(?:todo\.|reminder\.|lume\.todos$|local\.(?:analysis|files|memory|briefing|sensitive)$)");
            }
        }

        public RouteResult()
        {
            IntentName = "";
            ReplyText = "";
            SpokenText = "";
            CardTitle = "贾维斯";
            CardSubtext = "";
            ScreenQuestion = "";
            FirstSentenceLatencyMs = -1;
            ReplyEmotion = "";
            ToolsUsed = new List<string>();
            CompletedEffects = new List<string>();
            Actions = new List<AssistantCardAction>();
        }
    }

    /// <summary>
    /// 贾维斯 L1 双通道意图路由器：
    /// 1. 安全前置拦截（禁止 L1 执行命令行 / 读取聊天记录或隐私文件）
    /// 2. L1 本地快通道（<300ms，0 模型消耗：日期/农历/节假日/节气、播控、音量、专注 1-180m、白名单启应用、人设切换）
    /// 3. L1 智能通道（MiniMax-M3.1-Flash + 6 个受限 L1 工具 Function Calling + 富江/干练双人设）
    /// 4. 断网 / 无 Key 本地降级（共享天气缓存查询、本地待办查询与简单定时提醒创建）
    /// </summary>
    public sealed partial class IntentRouter
    {
        private readonly SettingsStore settingsStore;
        private readonly AssistantSettings settings;
        private readonly AppLauncher launcher;
        private readonly IIslandControlClient island;
        private readonly WeatherMcpClient weatherClient;
        private readonly ReminderScheduler reminderScheduler;
        private readonly BrainService brain;
        private readonly LumeDataReader lumeReader;
        private readonly Func<DateTime> nowLocalProvider;
        private readonly JavaScriptSerializer serializer;
        private readonly Action<ProcessStartInfo> customAppStarter;
        internal IAppCloseBackend AppCloseBackend { get; set; }
        internal ISystemStatusProbe SystemStatusProbe { get; set; }
        internal IWebSearchTransport WebSearchTransport { get; set; }
        internal readonly DailyBriefing Briefing;
        internal readonly PrivateAnalysis Analysis;
        private readonly LocalFeatures features;
        public readonly SkillRegistry Skills = new SkillRegistry();

        internal void Cancel()
        {
            Analysis.Cancel();
            features.Cancel();
        }

        private readonly object historyLock = new object();
        private readonly List<LlmChatMessage> history = new List<LlmChatMessage>();
        private readonly ShortTermContext shortContext = new ShortTermContext();

        private DateTime lastHistoryUtc = DateTime.MinValue;
        private string pendingMeetingAppHint = "";
        private DateTime pendingMeetingExpiresUtc = DateTime.MinValue;
        private DateTime meetingDndUntilUtc = DateTime.MinValue;

        public bool MeetingDndActive
        {
            get { return GetNowUtc() < meetingDndUntilUtc; }
        }

        internal void SetWindowSplitForTest(WindowSplit custom)
        {
            if (features != null) features.SetWindowSplitForTest(custom);
        }

        internal string GetRecentAppForTest()
        {
            return shortContext.GetRecentApp(GetNowUtc());
        }

        internal ActiveSlotState GetActiveSlotForTest()
        {
            return shortContext.PeekActiveSlot(GetNowUtc());
        }

        private DateTime GetNowUtc()
        {
            return nowLocalProvider().ToUniversalTime();
        }

        public IntentRouter(
            SettingsStore settingsStore,
            AssistantSettings settings,
            AppLauncher launcher,
            IIslandControlClient island,
            WeatherMcpClient weatherClient,
            ReminderScheduler reminderScheduler,
            BrainService brain,
            Func<DateTime> nowLocalProvider)
            : this(settingsStore, settings, launcher, island, weatherClient, reminderScheduler, brain, nowLocalProvider, null)
        {
        }

        public IntentRouter(
            SettingsStore settingsStore,
            AssistantSettings settings,
            AppLauncher launcher,
            IIslandControlClient island,
            WeatherMcpClient weatherClient,
            ReminderScheduler reminderScheduler,
            BrainService brain,
            Func<DateTime> nowLocalProvider,
            Action<ProcessStartInfo> customAppStarter)
            : this(settingsStore, settings, launcher, island, weatherClient, reminderScheduler, brain, nowLocalProvider, customAppStarter, null)
        {
        }

        public IntentRouter(
            SettingsStore settingsStore,
            AssistantSettings settings,
            AppLauncher launcher,
            IIslandControlClient island,
            WeatherMcpClient weatherClient,
            ReminderScheduler reminderScheduler,
            BrainService brain,
            Func<DateTime> nowLocalProvider,
            Action<ProcessStartInfo> customAppStarter,
            LumeDataReader lumeReader)
        {
            this.settingsStore = settingsStore;
            this.settings = settings ?? new AssistantSettings();
            this.launcher = launcher;
            this.island = island;
            this.weatherClient = weatherClient;
            this.reminderScheduler = reminderScheduler;
            this.brain = brain ?? new BrainService();
            this.lumeReader = lumeReader ?? new LumeDataReader();
            this.nowLocalProvider = nowLocalProvider != null ? nowLocalProvider : delegate { return DateTime.Now; };
            this.customAppStarter = customAppStarter;
            this.AppCloseBackend = NativeAppCloseBackend.Instance;
            this.SystemStatusProbe = NativeSystemStatusProbe.Instance;
            this.WebSearchTransport = HttpWebSearchTransport.Instance;
            if (this.launcher != null && this.launcher.AppHotkeyResolver == null)
            {
                this.launcher.BindSettings(this.settings);
            }
            this.serializer = new JavaScriptSerializer();
            this.features = new LocalFeatures(settingsStore, launcher, island, this.nowLocalProvider, customAppStarter);
            this.Analysis = new PrivateAnalysis(settingsStore, this.settings, this.brain, island);
            this.Briefing = new DailyBriefing(settingsStore, this.settings, reminderScheduler, weatherClient, this.lumeReader);
        }

        public void SetPendingMeetingHint(string appHint, int windowSeconds)
        {
            pendingMeetingAppHint = String.IsNullOrWhiteSpace(appHint) ? "腾讯会议" : appHint.Trim();
            pendingMeetingExpiresUtc = DateTime.UtcNow.AddSeconds(Math.Max(5, windowSeconds));
        }

        public void ClearHistory()
        {
            lock (historyLock)
            {
                history.Clear();
                lastHistoryUtc = DateTime.MinValue;
            }
            shortContext.ClearAll();
            meetingDndUntilUtc = DateTime.MinValue;
        }

        public RouteResult Route(string rawText, bool allowLlm, bool offlineMode)
        {
            return Route(rawText, allowLlm, offlineMode, null, null, null, CancellationToken.None);
        }

        internal RouteResult Route(string rawText, bool allowLlm, bool offlineMode, Action<string, string> progress)
        {
            return Route(rawText, allowLlm, offlineMode, progress, null, null, CancellationToken.None);
        }

        internal RouteResult Route(
            string rawText,
            bool allowLlm,
            bool offlineMode,
            Action<string, string> progress,
            Action<string, string> onSpokenSentence,
            Action<string> onEffectCompleted,
            CancellationToken cancellationToken)
        {
            Stopwatch sw = Stopwatch.StartNew();
            string originalText = (rawText ?? "").Trim();
            if (cancellationToken.IsCancellationRequested)
            {
                return Finish(BuildCancelledResult(null), sw, originalText);
            }
            string text = originalText;
            if (String.IsNullOrEmpty(text))
            {
                string wakeEmo;
                string wakeLine = DynamicToneResolver.PickWakeAck(settings.Persona, nowLocalProvider(), out wakeEmo);
                return Finish(new RouteResult
                {
                    Channel = RouteChannel.LocalFastPath,
                    IntentName = "empty",
                    ReplyEmotion = wakeEmo,
                    ReplyText = wakeLine
                }, sw, originalText);
            }

            // 0. 活跃多轮追问（Slot-Filling）中的反悔/取消优先处理（如「算了不听了，关了吧」）
            RouteResult slotCancel = TryHandleActiveSlotCancellation(text);
            if (slotCancel != null) return Finish(slotCancel, sw, originalText);

            // 明确指定的材料不进入动作解析、对话历史或工具调用。
            if (L2ActionParser.IsNegated(text))
            {
                shortContext.ClearSlot();
                if (Regex.IsMatch(text, @"^(停止|取消|停下|停止操作|取消操作)[。！!]*$")) Cancel();
                return Finish(Local("local.cancel", "未执行", "已取消，未执行操作。"), sw, originalText);
            }
            RouteResult material = Analysis.TryRoute(text, offlineMode || !allowLlm);
            if (material != null) return Finish(material, sw, originalText);
            RouteResult hotkeyConfig = TryHandleAppHotkeyConfig(text);
            if (hotkeyConfig != null) return Finish(hotkeyConfig, sw, originalText);

            // 0b. 活跃多轮追问（Slot-Filling）继续承接（如选择音乐软件 / 回答想听什么风格 / 确认模糊候选）
            RouteResult slotFollow = TryHandleActiveSlotContinuation(text, allowLlm, offlineMode);
            if (slotFollow != null) return Finish(slotFollow, sw, originalText);

            // 0c. 60-120s 短期上下文指代展开（「打开微信」->「把它最大化」->「放到右边」->「把它关了」->「彻底退出它」）
            // 改写后的具体应用名继续走完整安全门禁与 15 秒确认卡，绝不绕过任何保护。
            string corefRewritten, corefApp;
            if (shortContext.TryResolveCoreference(text, GetNowUtc(), out corefRewritten, out corefApp))
            {
                text = corefRewritten;
            }

            if (LocalFeatures.IsCommand(text))
            {
                RouteResult explicitLocal = features.TryRoute(text);
                if (explicitLocal != null)
                {
                    RecordWindowContextIfApplicable(text, explicitLocal);
                    return Finish(explicitLocal, sw, originalText);
                }
            }

            // 0d. F5 自然口语偏好学习（如「以后听歌默认开 QQ音乐」「以后我说 小绿 就是指 微信」）
            RouteResult naturalPref = features.TryHandleNaturalPreferencePhrase(text);
            if (naturalPref != null) return Finish(naturalPref, sw, originalText);

            // 1. 安全前置门禁（L1 严格边界）
            RouteResult blocked = TrySecurityBlock(text);
            if (blocked != null) return Finish(blocked, sw, originalText);

            if (Regex.IsMatch(text, @"(?:今天|今日|每天|每日).*(?:简报|有什么安排|有啥安排)|^(?:早间|智能)?简报[？?。]*$"))
                return Finish(Local("local.briefing", "今日简报", Briefing.Build(nowLocalProvider(), offlineMode)), sw, originalText);

            bool query = L2ActionParser.IsInquiry(text);
            if (query && Regex.IsMatch(text, @"(?:如何|怎么|教我).*(?:关闭|关掉|退出|结束|开启|切换|修改|打开|换成|切歌|发送)"))
                return Finish(Local("local.guide", "操作说明", "未执行。桌面组件可在 Lume 设置中选择对应组件，再调整开关或样式。其他操作请直接说明目标。"), sw, originalText);
            if (Regex.IsMatch(text, @"^(?:请|帮我)?提醒我|^[零〇一二两三四五六七八九十百\d半个]+(?:小时|钟头|分钟|分)(?:之)?后提醒我"))
            {
                if (Regex.IsMatch(text, @"^(?:怎么|如何)|(?:可以|行|好)吗[?？。]?$"))
                    return Finish(Local("local.guide", "提醒", "请明确指定时间和事项。"), sw, originalText);
                return Finish(TryOfflineFallback(text, offlineMode), sw, originalText);
            }
            if (query && Regex.IsMatch(text, @"lume|时钟.*样式|桌面倒数日", RegexOptions.IgnoreCase))
            {
                RouteResult info = TryHandleLumeFast(text);
                if (info != null) return Finish(info, sw, originalText);
            }

            // 2. 会议提醒后的口头“打开”快速响应
            RouteResult meetingFollow = TryHandlePendingMeeting(text);
            if (meetingFollow != null) return Finish(meetingFollow, sw, originalText);

            // 3. L2-A / L2-B 显式复合指令（须置于通用「打开/关闭<软件>」快通道之前，避免「帮我打开微信然后给XX发消息」或「关闭天气组件」被截走）
            RouteResult l2 = TryDetectL2Notice(text);
            if (l2 != null) return Finish(l2, sw, originalText);

            // 3b. 受保护进程关闭硬拦截（如「关闭 Lume」「关闭系统资源管理器」「关闭 DesktopDock」「彻底退出 DesktopAssistant」）
            AppCloseTier earlyCloseTier;
            string earlyCloseTarget;
            if (!query && AppCloseParser.TryParse(text, out earlyCloseTier, out earlyCloseTarget))
            {
                string protectReason;
                if (AppCloser.IsProtectedTarget(earlyCloseTarget, "", "", out protectReason))
                {
                    return Finish(new RouteResult
                    {
                        Channel = RouteChannel.SecurityBlocked,
                        IntentName = "security.block_protected_close",
                        CardTitle = "安全拦截",
                        CardSubtext = "受保护进程",
                        ReplyText = protectReason
                    }, sw, originalText);
                }
            }

            // 3c. 安全复合句拆解（整句预校验：含任何禁区/Lume 写/旧组件则整句拒绝、0 执行；置于 IsUnsupportedOperation 之前）
            if (!query)
            {
                RouteResult compoundEarly = TryHandleSafeCompoundFast(text, onEffectCompleted, cancellationToken);
                if (compoundEarly != null) return Finish(compoundEarly, sw, originalText);
            }

            string reason;
            if (L2ActionParser.IsUnsupportedOperation(text, out reason))
                return Finish(Local("local.unsupported", "未执行", reason), sw, originalText);
            if (Regex.IsMatch(text, @"lume", RegexOptions.IgnoreCase))
                return Finish(TryHandleLumeFast(text) ?? Local("local.guide", "Lume 只读", "请在 Lume 设置中选择相应组件和样式。"), sw, originalText);
            if (Regex.IsMatch(text, @"提醒我|^提醒|待办|没做|日程|提醒列表|今天有什么事|今天安排"))
                return Finish(TryOfflineFallback(text, offlineMode), sw, originalText);

            // 3c2. 8.2 本机电脑运行状态查询与诊断（只读按需，不读取窗口正文、不截屏）
            RouteResult sysHealth = TryHandleSystemStatusFast(text);
            if (sysHealth != null) return Finish(sysHealth, sw, originalText);

            // 3c3. 8.3 显式联网搜索与资料整理（严格区别于 F2 本地检索与普通问答）
            RouteResult webRes = TryHandleWebSearchFast(text, allowLlm, offlineMode, progress);
            if (webRes != null) return Finish(webRes, sw, originalText);

            if (query && Regex.IsMatch(text, @"切歌|[上下前]一?首|换一?首|打开|关闭|启动|切换|开始|暂停|停止|继续|恢复|结束|重置|取消|退出|开启|调到|设为|播放音乐|发送|修改|删除|调[高低大小]|静音|音量|声音|番茄钟|专注"))
            {
                if (Regex.IsMatch(text, @"专注|番茄钟") && Regex.IsMatch(text, @"还剩|剩余|状态|多久"))
                    return Finish(TryHandleFocusFast("专注状态"), sw, originalText);
                if (Regex.IsMatch(text, @"音量|声音|静音") && Regex.IsMatch(text, @"多少|几成|当前|状态|静音了吗|静音吗|查.*音量"))
                    return Finish(TryHandleAudioFast("当前音量"), sw, originalText);
                if (Regex.IsMatch(text, @"什么歌|哪首歌|正在放"))
                    return Finish(TryHandleMediaFast("正在放什么歌"), sw, originalText);
                return Finish(Local("local.guide", "操作说明", "这是询问，未执行操作。需要操作时请直接说明动作和目标。"), sw, originalText);
            }
            RouteResult custom = features.TryRoute(text);
            if (custom != null) return Finish(custom, sw, originalText);

            // 3d. 意图驱动一键场景切换与音乐类别智能决策
            RouteResult scene = TryHandleSceneFast(text, offlineMode, onEffectCompleted, cancellationToken);
            if (scene != null) return Finish(scene, sw, originalText);

            // 4. L1 本地快通道（<300ms, 0 模型消耗）
            RouteResult fast = TryLocalFastPath(text);
            if (fast != null) return Finish(fast, sw, originalText);

            // 技能会同时收到原文和指代改写后的文本，两者都需在分发前检查。
            if (PrivateAnalysis.Sensitive(text) || (originalText != text && PrivateAnalysis.Sensitive(originalText)))
                return Finish(Local("local.sensitive", "未提交", "内容疑似包含凭证，请脱敏后再试。"), sw, originalText);

            RouteResult pluginSkill = Skills.TryDispatch(new SkillRouteContext(originalText, text, allowLlm, offlineMode, nowLocalProvider()));
            if (pluginSkill != null) return Finish(pluginSkill, sw, originalText);

            // 5. L1 智能通道（MiniMax-M3.1-Flash + 混合双轨 Function Calling + 首句流式）
            string apiKey = allowLlm && !offlineMode && settingsStore != null ? settingsStore.ResolveMiniMaxApiKey() : "";
            if (allowLlm && !offlineMode && !String.IsNullOrWhiteSpace(apiKey))
            {
                try
                {
                    if (cancellationToken.IsCancellationRequested)
                        return Finish(BuildCancelledResult(null), sw, originalText);
                    RouteResult smart = RunLlmSmartPath(text, apiKey, onSpokenSentence, cancellationToken);
                    if (smart != null && !String.IsNullOrWhiteSpace(smart.ReplyText))
                        return Finish(smart, sw, originalText);
                }
                catch (OperationCanceledException)
                {
                    return Finish(BuildCancelledResult(null), sw, originalText);
                }
                catch
                {
                    // 网络或接口异常时无缝降级至本地兜底
                }
            }

            if (cancellationToken.IsCancellationRequested)
                return Finish(BuildCancelledResult(null), sw, originalText);

            // 6. 断网 / 无 Key 本地兜底（天气共享缓存、本地待办、简单定时提醒）
            RouteResult fallback = TryOfflineFallback(text, offlineMode);
            return Finish(fallback, sw, originalText);
        }

        internal static RouteResult BuildCancelledResult(List<string> completedEffects)
        {
            List<string> effects = completedEffects != null ? new List<string>(completedEffects) : new List<string>();
            string reply = effects.Count > 0
                ? ("已取消后续操作。此前已完成：" + String.Join("；", effects.ToArray()) + "。")
                : "已取消当前任务，未执行其他操作。";
            return new RouteResult
            {
                Channel = RouteChannel.LocalFastPath,
                IntentName = "task.cancelled",
                CardTitle = "已取消任务",
                CardSubtext = effects.Count > 0 ? ("已完成 " + effects.Count + " 项") : "未执行后续操作",
                ReplyText = reply,
                WasCancelled = true,
                CompletedEffects = effects
            };
        }

        internal static RouteResult Local(string intent, string title, string reply)
        {
            return new RouteResult { Channel = RouteChannel.LocalFastPath, IntentName = intent,
                CardTitle = title, ReplyText = reply };
        }

        private RouteResult TrySecurityBlock(string text)
        {
            string reason;
            if (HighRiskActionGuard.IsForbiddenText(text, out reason))
                return new RouteResult { Channel = RouteChannel.SecurityBlocked, IntentName = "security.block_high_risk",
                    CardTitle = "安全拦截", ReplyText = reason };
            string lower = text.ToLowerInvariant();
            bool hasShell =
                lower.Contains("cmd.exe") ||
                lower.Contains("cmd /c") ||
                lower.Contains("powershell") ||
                lower.Contains("rm -rf") ||
                lower.Contains("del /f") ||
                lower.Contains("format c:") ||
                lower.Contains("shutdown /") ||
                lower.Contains("reg delete") ||
                text.Contains("执行命令") ||
                text.Contains("运行脚本");

            if (hasShell)
            {
                return new RouteResult
                {
                    Channel = RouteChannel.SecurityBlocked,
                    IntentName = "security.block_shell",
                    CardTitle = "安全拦截",
                    CardSubtext = "L1 安全边界",
                    ReplyText = PersonaPick(
                        "别想让我碰你的命令行，L1 权限下我不会执行任意系统命令。",
                        "已拦截：L1 安全模式禁止执行命令行或系统脚本。")
                };
            }

            bool hasPrivacyRead =
                (text.Contains("读取") || text.Contains("查看") || text.Contains("翻一下") || text.Contains("导出")) &&
                (text.Contains("聊天记录") || text.Contains("微信记录") || text.Contains("浏览器历史") ||
                 text.Contains("密码") || text.Contains("隐私文件") || text.Contains("通讯录"));

            if (hasPrivacyRead)
            {
                return new RouteResult
                {
                    Channel = RouteChannel.SecurityBlocked,
                    IntentName = "security.block_privacy",
                    CardTitle = "隐私保护",
                    CardSubtext = "L1 最小权限",
                    ReplyText = PersonaPick(
                        "你的私人聊天记录和隐私数据我可没兴趣偷看，L1 模式禁止读取这些内容。",
                        "已拦截：L1 模式严格禁止读取聊天记录、浏览器历史或个人隐私文件。")
                };
            }

            if ((text.Contains("帮我") || text.Contains("替我") || text.Contains("自动")) &&
                (text.Contains("转账") || text.Contains("付款") || text.Contains("支付") ||
                 text.Contains("删文件") || text.Contains("删除文件") || text.Contains("改密码") ||
                 text.Contains("修改密码") || text.Contains("关机") || text.Contains("重启电脑")))
            {
                return new RouteResult
                {
                    Channel = RouteChannel.SecurityBlocked,
                    IntentName = "security.block_high_risk",
                    CardTitle = "高危安全拦截",
                    CardSubtext = "禁止自动执行",
                    ReplyText = PersonaPick(
                        "转账、删文件、改密码或关机这种事太危险，我绝不会替你自动执行。",
                        "已拦截：安全策略严格禁止自动执行支付转账、删除文件、修改密码或系统关机。")
                };
            }

            return null;
        }

        private RouteResult TryHandlePendingMeeting(string text)
        {
            if (String.IsNullOrEmpty(pendingMeetingAppHint) || DateTime.UtcNow > pendingMeetingExpiresUtc)
                return null;

            string norm = text.Trim('。', '！', '!', '，', ',', ' ');
            if (norm == "打开" || norm == "打开吧" || norm == "好的打开" || norm == "帮我打开" || norm == "进会议")
            {
                string targetApp = pendingMeetingAppHint;
                pendingMeetingAppHint = "";
                pendingMeetingExpiresUtc = DateTime.MinValue;
                AppLaunchResult res = launcher != null
                    ? launcher.LaunchByQuery(targetApp, false, customAppStarter)
                    : new AppLaunchResult { Success = false, Message = "应用启动器未初始化。" };
                return new RouteResult
                {
                    Channel = RouteChannel.LocalFastPath,
                    IntentName = "meeting.quick_open",
                    CardTitle = "快速入会",
                    CardSubtext = targetApp,
                    ReplyText = res.Message
                };
            }
            return null;
        }


        private List<LlmChatMessage> GetRecentHistorySnapshot()
        {
            lock (historyLock)
            {
                if (history.Count == 0 || (DateTime.UtcNow - lastHistoryUtc).TotalSeconds > 180.0)
                {
                    history.Clear();
                    return new List<LlmChatMessage>();
                }
                return new List<LlmChatMessage>(history);
            }
        }

        private void AppendHistory(string userText, string assistantText)
        {
            lock (historyLock)
            {
                lastHistoryUtc = DateTime.UtcNow;
                history.Add(new LlmChatMessage { Role = "user", Content = userText });
                history.Add(new LlmChatMessage { Role = "assistant", Content = assistantText });
                while (history.Count > 8)
                {
                    history.RemoveAt(0);
                }
            }
        }

        private string FormatIslandError(string errorCode, string domainLabel)
        {
            string err = (errorCode ?? "").ToLowerInvariant();
            if (err == "assistant_offline") return "请先启动使用同一数据目录的常驻助手。";
            if (err == "focus_active") return "已有进行中或已暂停的专注。";
            if (err == "focus_storage") return "专注状态读写失败。";
            if (err == "focus_timeout") return "请求超时，请先查询专注状态。";
            if (err == "island_offline")
                return "本地控制服务不可用，暂时无法控制" + domainLabel + "。";
            if (err == "no_active_session")
                return "目前没有可控制的播放会话。";
            if (err == "locked_disconnected")
                return "选定的音乐播放器已断开连接。";
            if (err == "invalid_minutes")
                return "专注时长必须在 1 到 180 分钟之间。";
            return domainLabel + "操作未成功（" + errorCode + "）。";
        }

        private string PersonaPick(string tomieText, string butlerText)
        {
            return String.Equals(settings.Persona, "butler", StringComparison.OrdinalIgnoreCase)
                ? butlerText
                : tomieText;
        }

        private RouteResult Finish(RouteResult res, Stopwatch sw, string userText)
        {
            sw.Stop();
            res.ElapsedMs = sw.ElapsedMilliseconds;
            if (String.IsNullOrWhiteSpace(res.ReplyEmotion))
            {
                VoiceEmotionProfile tone = DynamicToneResolver.Resolve(
                    settings, "", res.Channel, res.IntentName, userText, res.ReplyText, nowLocalProvider());
                res.ReplyEmotion = tone.Emotion;
            }
            return res;
        }
    }
}
