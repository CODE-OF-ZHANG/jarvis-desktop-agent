using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Automation;

namespace DesktopAssistant
{
    public enum ActionRiskLevel
    {
        Safe = 0,
        HighRiskConfirmRequired = 1,
        Forbidden = 2
    }

    public enum ConfirmationDecision
    {
        None = 0,
        Confirm = 1,
        Cancel = 2,
        Expired = 3
    }

    public sealed class L2ActionRequest
    {
        public string RawCommand { get; set; }
        public string ActionType { get; set; } // send_message | lume_control | notepad_write
        public string TargetApp { get; set; }
        public string Recipient { get; set; }
        public string MessageBody { get; set; }
        public string ExecutionMode { get; set; } // auto | background | live
        public bool DirectExecute { get; set; }
        public string PrivateAppName { get; set; }
        public string TaskPrompt { get; set; }
        public bool AllowOnceRequested { get; set; }
        public string Component { get; set; }
        public string Operation { get; set; }
        public string Style { get; set; }
        internal Func<bool> CanPrepare;
        internal L2ActionRequest Copy() { return (L2ActionRequest)MemberwiseClone(); }
        public bool DryRun { get; set; }

        public L2ActionRequest()
        {
            RawCommand = "";
            ActionType = "send_message";
            TargetApp = "";
            Recipient = "";
            MessageBody = "";
            ExecutionMode = "auto";
            PrivateAppName = "";
            TaskPrompt = "";
        }
    }

    public sealed class DraftActionResult
    {
        public bool Success { get; set; }
        public string DraftId { get; set; }
        public string BackendName { get; set; }
        public L2ActionRequest Request { get; set; }
        public IntPtr TargetHwnd { get; set; }
        public string[] ExpectedProcessNames { get; set; }
        internal AutomationElement DraftEditor;
        internal AutomationElement RecipientItem;
        internal int CommitStarted;
        internal Func<bool> CanCommit;
        internal IntPtr TextSource;
        public bool DryRun { get; set; }
        public string Summary { get; set; }
        public string ErrorMessage { get; set; }
        public List<string> StepsExecuted { get; set; }

        public DraftActionResult()
        {
            DraftId = "";
            BackendName = "";
            TargetHwnd = IntPtr.Zero;
            ExpectedProcessNames = new string[0];
            Summary = "";
            ErrorMessage = "";
            StepsExecuted = new List<string>();
        }
    }

    public sealed class CommitActionResult
    {
        public bool Success { get; set; }
        public bool Committed { get; set; }
        public ConfirmationDecision Decision { get; set; }
        public string BackendName { get; set; }
        public string Message { get; set; }

        public CommitActionResult()
        {
            BackendName = "";
            Message = "";
        }
    }

    /// <summary>
    /// L2-B 高危动作硬编码门禁（不可绕过）：
    /// - 支付/转账/删文件/改密码/关机重启直接禁止自动代操作；
    /// - 发送消息类（微信/QQ/邮件等）强制两段式草稿 + 人工二次确认；
    /// - 仅显式确认口令触发提交，模糊附和（如“嗯/好的”）绝不触发发送。
    /// </summary>
    public static class HighRiskActionGuard
    {
        private static readonly string[] ForbiddenTokens = new[]
        {
            "转账", "付款", "支付", "打钱", "发红包", "买单", "下单付款",
            "买会员", "开通会员", "购买会员", "扫码付款", "充值",
            "删文件", "删除文件", "清空回收站", "格式化", "卸载", "执行命令", "运行命令", "运行脚本", "执行脚本",
            "关机", "重启", "注销", "购买", "开会员", "改密", "修改口令",
            "修改密码", "改密码", "重置密码", "修改权限"
        };

        private static readonly string[] CancelPhrases = new[]
        {
            "取消", "取消发送", "算了", "别发", "不要发", "不发了", "不用发", "停止", "放弃", "cancel"
        };

        public static bool IsForbiddenText(string text, out string reason)
        {
            reason = "";
            string flat = Regex.Replace((text ?? "").Normalize(NormalizationForm.FormKC), @"[\s\p{Cf}]+", "");
            foreach (string token in ForbiddenTokens)
            {
                if (flat.Contains(token))
                {
                    reason = "涉及高危禁止项「" + token + "」，不能代办。";
                    return true;
                }
            }
            if (!Regex.IsMatch(flat,
                @"desktop(drawer|island|dock|hud|suite)|删(除|掉)?[^。]{0,40}(文件|目录|文件夹|\.[a-z0-9]{1,8})|清(空|理).*回收站|(?:cmd|powershell|pwsh|wscript|cscript|mshta)\.exe|(?:运行|执行)(?:任意|以下|这个)?(?:cmd|powershell|shell|脚本|命令)",
                RegexOptions.IgnoreCase)) return false;
            reason = "禁止调用旧桌面组件、删除文件或执行任意命令。";
            return true;
        }

        public static ActionRiskLevel Classify(L2ActionRequest req, out string reason)
        {
            reason = "缺少有效请求，或动作、目标和模式不匹配。";
            if (req == null || String.IsNullOrWhiteSpace(req.RawCommand)) return ActionRiskLevel.Forbidden;
            if (IsForbiddenText(req.RawCommand + " " + req.MessageBody + " " + req.TaskPrompt, out reason))
                return ActionRiskLevel.Forbidden;

            // 仅以原始意图重建受支持参数，不能把调用方填入的 DirectExecute 当作授权。
            L2ActionRequest expected;
            bool parsed = req.ActionType == "send_message"
                ? L2ActionParser.TryParseSendMessage(req.RawCommand, out expected)
                : L2ActionParser.TryParseDirectDesktopTask(req.RawCommand, out expected);
            if (!parsed || req.ActionType != expected.ActionType || req.TargetApp != expected.TargetApp ||
                req.ExecutionMode != expected.ExecutionMode || req.PrivateAppName != expected.PrivateAppName ||
                req.DirectExecute != expected.DirectExecute || req.TaskPrompt != expected.TaskPrompt ||
                req.Recipient != expected.Recipient || req.MessageBody != expected.MessageBody ||
                req.AllowOnceRequested != expected.AllowOnceRequested || req.Component != expected.Component ||
                req.Operation != expected.Operation || req.Style != expected.Style)
            {
                reason = "动作、目标或模式不匹配。仅支持微信/QQ 草稿、空白记事本后台写入和单次授权的 Lume 设置。";
                return ActionRiskLevel.Forbidden;
            }
            if (req.ActionType == "notepad_write") return ActionRiskLevel.Safe;
            reason = req.ActionType == "send_message" ? "消息只允许准备草稿，提交前必须明确确认。"
                : "Lume 默认只读，请在 Lume 设置中操作。明确指定本次代操作后仍需点击确认卡授权。";
            return ActionRiskLevel.HighRiskConfirmRequired;
        }

        public static ConfirmationDecision ParseConfirmationUtterance(string utterance)
        {
            if (String.IsNullOrWhiteSpace(utterance)) return ConfirmationDecision.None;
            string norm = utterance.Trim().TrimEnd('。', '！', '!', '.').ToLowerInvariant();

            // 取消优先：任何含取消/别发倾向的语句立刻取消
            for (int i = 0; i < CancelPhrases.Length; i++)
            {
                if (norm.Contains(CancelPhrases[i]))
                    return ConfirmationDecision.Cancel;
            }

            // 否定、疑问和复述都可能包含口令，只有完整的确认口令才有效。
            return norm == "确认发送" ? ConfirmationDecision.Confirm : ConfirmationDecision.None;
        }
    }

    /// <summary>
    /// 跨软件发消息自然语言解析器：
    /// 支持「帮我给张三发微信说…」「用QQ给张三发消息：…」「帮我打开微信然后给张三发个消息说…」等常见句式。
    /// </summary>
    public static class L2ActionParser
    {
        private static readonly Regex SendMsgRegex1 = new Regex(
            @"^(?:请|帮我|麻烦)?\s*给\s*(?<recipient>[^发说：:]{1,24}?)\s*(?:发个|发一条|发条|发)?\s*(?<app>微信|WeChat|QQ)\s*(?:消息)?\s*(?:说|告诉他|告诉她|内容是|内容为|：|:)\s*(?<body>.+)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SendMsgRegex2 = new Regex(
            @"^(?:请|帮我|麻烦)?\s*(?:用\s*)?(?<app>微信|WeChat|QQ)\s*给\s*(?<recipient>[^发说：:]{1,24}?)\s*(?:发消息|发一条|发个消息|发)?\s*(?:说|告诉他|告诉她|内容是|内容为|：|:)\s*(?<body>.+)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SendMsgRegex3a = new Regex(
            @"^(?:请|帮我|麻烦)?\s*(?:打开|切到|点开|切换到)\s*(?:一下)?\s*(?<app>微信|WeChat|QQ)(?:[，,\s]*(?:然后|再|并|并且|去|顺便)?)[，,\s]*给\s*(?<recipient>[^发说：:]{1,24}?)\s*(?:发个|发一条|发条|发)\s*(?:微信|WeChat|QQ)?\s*(?:消息)?\s*(?:说|告诉他|告诉她|内容是|内容为|：|:)\s*(?<body>.+)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SendMsgRegex3b = new Regex(
            @"^(?:请|帮我|麻烦)?\s*(?:打开|切到|点开|切换到)\s*(?:一下)?\s*(?<app>微信|WeChat|QQ)(?:[，,\s]*(?:然后|再|并|并且|去|顺便)?)[，,\s]*给\s*(?<recipient>[^发说：:]{1,24}?)\s*(?:发个|发一条|发条|发)\s*(?:微信|WeChat|QQ)?\s*(?:消息)?\s*(?<body>.+)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static bool TryParseSendMessage(string text, out L2ActionRequest request)
        {
            request = null;
            if (String.IsNullOrWhiteSpace(text)) return false;
            if (text.Length > 4096 || IsNegated(text)) return false;
            string cleaned = StripPrefix(text).TrimEnd('。', '！', '!');

            Match m = SendMsgRegex3a.Match(cleaned);
            if (!m.Success) m = SendMsgRegex1.Match(cleaned);
            if (!m.Success) m = SendMsgRegex2.Match(cleaned);
            if (!m.Success && !Regex.IsMatch(cleaned, @"发\s*(?:个|条|一条)?\s*(?:微信|WeChat|QQ|消息)?\s*(?:消息)?\s*(?:说|：|:)?$", RegexOptions.IgnoreCase))
                m = SendMsgRegex3b.Match(cleaned);
            if (!m.Success) return false;

            string recipient = m.Groups["recipient"].Value.Trim();
            string rawApp = m.Groups["app"].Value.Trim();
            string body = m.Groups["body"].Value.Trim().Trim('「', '」', '"', '\'', '“', '”');
            if (String.IsNullOrEmpty(recipient) || String.IsNullOrEmpty(body) || body.Length > 2000 ||
                Regex.IsMatch(recipient, @"[,，、;；\r\n]|然后|并且|以及|所有人|群发")) return false;

            string canonicalApp = NormalizeApp(rawApp);
            request = new L2ActionRequest
            {
                RawCommand = text.Trim(),
                ActionType = "send_message",
                TargetApp = canonicalApp,
                Recipient = recipient,
                MessageBody = body
            };
            return true;
        }

        private static string NormalizeApp(string app)
        {
            if (app.Equals("wechat", StringComparison.OrdinalIgnoreCase)) return "微信";
            if (app.Equals("qq", StringComparison.OrdinalIgnoreCase)) return "QQ";
            return app;
        }

        private static string StripPrefix(string text)
        {
            return Regex.Replace(text.Trim(), @"^(?:请|帮我|麻烦)?(?:用|让|通过)?\s*freefall\s*", "", RegexOptions.IgnoreCase);
        }

        public static bool IsNegated(string text)
        {
            return Regex.IsMatch(StripPrefix(text ?? ""),
                @"^(?:请|麻烦|帮我|我|你|现在|暂时|先|\s)*(?:别|不要|不用|不想|不许|禁止|无需|停止操作|取消操作|不再|不必|算了|别再)|^(?:取消|放弃|停止|停下|停手|不确认发送)[。！!.]?$");
        }

        public static bool IsInquiry(string text)
        {
            return Regex.IsMatch(text ?? "",
                @"[?？]\s*$|怎么|如何|为啥|为什么|哪[些种个一]|什么|是否|能否|可否|可不可以|能不能|还有几|有多少|可以吗|[吗么呢][。！!]*$|^(请|帮我)?(教我|告诉我|解释|查询|查看|查一下|看看)");
        }

        public static bool IsUnsupportedOperation(string text, out string reason)
        {
            string t = text ?? "";
            reason = "";
            if (Regex.IsMatch(t, @"(?:微信|WeChat|QQ|飞书|钉钉|邮件).*(?:回复|发送|发消息|给.*发)|发(?:个|一条)?(?:微信|QQ|消息|邮件)|群发|确认发送", RegexOptions.IgnoreCase))
                reason = "仅支持可核验的微信或 QQ 草稿。请明确收件人和正文，例如「给张三发微信说收到」。";
            else if (Regex.IsMatch(t, @"后台操作|不占鼠标|(?:记事本|notepad).*(?:写|输入)", RegexOptions.IgnoreCase))
                reason = "后台操作不可用。仅支持唯一空白未保存的记事本，请指明目标和单行内容，不会转为 Live。";
            else if (Regex.IsMatch(t, @"freefall|代操作|帮我操作|(?:下载|应用).*(?:免费|样式)|(?:lume|时钟|天气|日历|倒数日|灵动岛|组件|壁纸).*(?:换成|切换|修改|下载|设置成|改成)", RegexOptions.IgnoreCase))
                reason = "此项代操作不可用。Lume 默认只读，请在设置中选定组件及具体样式。";
            return reason.Length > 0;
        }

        // 精确匹配单一动作。禁止将自由文本、缺少参数的请求或无法识别的组合交给模型执行。
        public static bool TryParseDirectDesktopTask(string text, out L2ActionRequest request)
        {
            request = null;
            if (String.IsNullOrWhiteSpace(text) || text.Length > 2048 || IsNegated(text)) return false;
            string t = Regex.Replace(StripPrefix(text), @"^(?:请|麻烦|帮我|这次|本次|代操作|代我|\s)+", "").Trim();
            Match note = Regex.Match(t,
                @"^(?:在|用)?(?:后台)?\s*(?:记事本|notepad)\s*(?:里|中)?\s*(?:写入?|输入)(?:一行)?\s*[:：]?\s*(?<line>[^\r\n]+)$",
                RegexOptions.IgnoreCase);
            if (note.Success && (!IsInquiry(t) || Regex.IsMatch(t, @"(?:写入?|输入)(?:一行)?\s*[:：“「]")) &&
                !Regex.IsMatch(t, @"(?:写|写入|输入)(一行)?[\s:：。]*$"))
            {
                string line = note.Groups["line"].Value.Trim();
                if (line.Length == 0 || line.Length > 1000 || Regex.IsMatch(line, @"[\p{C}]|^(?:一行|入一行)$|然后|并(?:发送|运行|保存|打开)")) return false;
                request = new L2ActionRequest { RawCommand = text.Trim(), ActionType = "notepad_write",
                    TargetApp = "Notepad", PrivateAppName = "notepad", ExecutionMode = "background",
                    DirectExecute = true, MessageBody = line, TaskPrompt = "在空白记事本写入一行" };
                return true;
            }
            if (IsInquiry(t)) return false;
            t = Regex.Replace(t, @"\s+", "").TrimEnd('。', '！', '!');
            t = Regex.Replace(t, @"(?:在)?lume(?:里|中)?", "", RegexOptions.IgnoreCase);
            string component = "时钟|日历|天气|黄历|性能|倒数日|频谱|灵动岛|菜单栏|Dock";
            const string style = @"(?<style>[\p{L}\p{N}_-]{1,28}?)";
            Match m = Regex.Match(t, @"^(?:把|将)?(?:桌面)?(?<part>" + component +
                @")(?:的)?(?:组件)?(?:样式|风格)?(?:改成|换成|切换到|切成|变成|设为|设置成)" + style + @"(?:样式)?$");
            string op = "style";
            if (!m.Success)
            {
                m = Regex.Match(t, @"^(?:(?<toggle>打开|开启|启用|关闭|关掉|禁用)(?:桌面)?(?<part>" + component +
                    @")(?:组件)?|(?:把|将)?(?<part>" + component + @")(?:组件)?(?<toggle>打开|开启|启用|关闭|关掉|禁用))$");
                op = Regex.IsMatch(m.Groups["toggle"].Value, "关|禁用") ? "disable" : "enable";
            }
            if (!m.Success)
            {
                m = Regex.Match(t, @"^下载(?:并应用)?(?:免费)?" + style + @"(?<part>" + component + @")样式(?:并应用)?$");
                op = "download";
            }
            if (!m.Success) return false;
            string part = m.Groups["part"].Value;
            string name = m.Groups["style"].Value;
            if (Regex.IsMatch(name, @"这个|那个|某个|然后|应用|点击|下载|打开|关闭|发送|免费|收费|会员|登录|授权|设置")) return false;
            string goal = (op == "enable" ? "开启" : op == "disable" ? "关闭" : op == "download" ? "下载并应用免费样式" : "切换样式") +
                " · " + part + (name.Length == 0 ? "" : " · " + name);
            request = new L2ActionRequest { RawCommand = text.Trim(), ActionType = "lume_control",
                TargetApp = "Lume", Component = part, Style = name, Operation = op, ExecutionMode = "live",
                AllowOnceRequested = Regex.IsMatch(text, @"代操作|代我|用\s*freefall|让\s*freefall", RegexOptions.IgnoreCase),
                TaskPrompt = goal };
            return true;
        }
    }

    public interface IScreenActionBackend : IDisposable
    {
        string Name { get; }
        bool IsAvailable { get; }
        bool IsRunning { get; }
        DateTime LastActivityUtc { get; }

        DraftActionResult PlanAndPrepareDraft(L2ActionRequest req);
        CommitActionResult ConfirmCommit(DraftActionResult draft);
        void Cancel(DraftActionResult draft);
        bool EnsureIdleShutdown(DateTime nowUtc, int idleTimeoutSeconds);
        void ShutdownNow();
    }

    // 旧 MCP 端点没有可验证的窗口、收件人与正文凭据。保留配置和接口，但绝不能传出消息或提交。
    public sealed class FreefallMcpBackend : IScreenActionBackend
    {
        public string Name { get { return "legacy-mcp"; } }
        public bool IsAvailable { get { return false; } }
        public bool IsRunning { get { return false; } }
        public DateTime LastActivityUtc { get { return DateTime.MinValue; } }
        public FreefallMcpBackend(AssistantSettings settings, Func<DateTime> utcNowProvider) { }

        public static string DiscoverExecutablePath(AssistantSettings cfg)
        {
            return FreefallDesktopRunner.DiscoverInstallation(cfg).WindowsClientExe;
        }

        private const string Unavailable = "旧 MCP 后端不能核验原窗口和草稿，请选择 auto 或 builtin。";
        public DraftActionResult PlanAndPrepareDraft(L2ActionRequest req)
        {
            return new DraftActionResult { ErrorMessage = Unavailable };
        }
        public CommitActionResult ConfirmCommit(DraftActionResult draft)
        {
            return new CommitActionResult { Message = Unavailable };
        }
        public void Cancel(DraftActionResult draft) { }
        public bool EnsureIdleShutdown(DateTime nowUtc, int idleTimeoutSeconds) { return false; }
        public void ShutdownNow() { }
        public void Dispose() { }
    }

    /// <summary>
    /// 内置受限 Windows GUI 代操作后端（K06 兜底后端，零外部依赖）：
    /// - 激活白名单目标软件（微信/QQ）→ 定位联系人 → 输入框填入草稿正文即强制挂起；
    /// - 仅在 ConfirmCommit 时核对原窗口、选中收件人和草稿输入框，调用该窗口的发送按钮；
    /// - 支持 DryRun 模式无侵入验证全流程。
    /// </summary>
    public sealed class BuiltinSafeUiActionBackend : IScreenActionBackend
    {
        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        private readonly AppLauncher launcher;
        private readonly Func<DateTime> utcNowProvider;
        private DateTime lastActivityUtc = DateTime.MinValue;

        public string Name { get { return "builtin-uia"; } }
        public bool IsAvailable { get { return true; } }
        public bool IsRunning { get { return false; } }
        public DateTime LastActivityUtc { get { return lastActivityUtc; } }

        public BuiltinSafeUiActionBackend(AppLauncher launcher, Func<DateTime> utcNowProvider)
        {
            this.launcher = launcher;
            this.utcNowProvider = utcNowProvider != null ? utcNowProvider : delegate { return DateTime.UtcNow; };
        }

        public DraftActionResult PlanAndPrepareDraft(L2ActionRequest req)
        {
            lastActivityUtc = utcNowProvider();
            DraftActionResult res = new DraftActionResult
            {
                DraftId = "ui_" + Guid.NewGuid().ToString("N").Substring(0, 8),
                BackendName = Name,
                Request = req,
                DryRun = req != null && req.DryRun
            };

            string reason;
            if (req == null || req.ActionType != "send_message" ||
                HighRiskActionGuard.Classify(req, out reason) != ActionRiskLevel.HighRiskConfirmRequired ||
                (!req.DryRun && (req.CanPrepare == null || !req.CanPrepare())))
            {
                res.ErrorMessage = "缺少目标软件、收件人或消息正文。";
                return res;
            }

            string[] procNames = ResolveProcessNames(req.TargetApp);
            res.ExpectedProcessNames = procNames;

            if (req.DryRun)
            {
                res.Success = true;
                res.StepsExecuted.Add("focus:" + req.TargetApp);
                res.StepsExecuted.Add("search_contact:" + req.Recipient);
                res.StepsExecuted.Add("fill_draft_no_send:" + req.MessageBody);
                res.Summary = String.Format("[演练模式] 已模拟在{0}填入发给「{1}」的草稿：「{2}」（未发送）。",
                    req.TargetApp, req.Recipient, req.MessageBody);
                return res;
            }

            // 优先查找唯一已可见主窗口，绝不对隐藏托盘句柄硬调 ShowWindow(SW_SHOW)，严禁按面积盲选多账号；
            // 若已在托盘运行，只尝试非多开安全唤起（官方全局热键 → 原生系统托盘 UIA），绝不重复拉起第二个登录窗口。
            bool alreadyRunning = WindowActivator.IsAnyProcessRunning(procNames);
            bool ambiguousWindows;
            List<WindowCandidate> validWindows;
            IntPtr hwnd = WindowActivator.FindExistingMainWindow(procNames, out ambiguousWindows, out validWindows);

            if (ambiguousWindows)
            {
                res.Success = false;
                res.ErrorMessage = "检测到多个已登录的「" + req.TargetApp + "」主窗口/多账号，为避免将草稿填入错误账号，请先只保留或点开目标账号窗口后再试。";
                return res;
            }

            if (hwnd == IntPtr.Zero && alreadyRunning && req.CanPrepare())
            {
                string hotkey = launcher != null && launcher.AppHotkeyResolver != null
                    ? launcher.AppHotkeyResolver(req.TargetApp)
                    : "";
                IEnumerable<string> ownHotkeys = launcher != null && launcher.AssistantOwnHotkeysProvider != null
                    ? launcher.AssistantOwnHotkeysProvider()
                    : null;
                if (!String.IsNullOrWhiteSpace(hotkey))
                {
                    WindowActivator.TryActivateViaGlobalHotkey(req.TargetApp, procNames, hotkey, ownHotkeys, out hwnd, out ambiguousWindows);
                }
                if (ambiguousWindows)
                {
                    res.Success = false;
                    res.ErrorMessage = "检测到多个已登录的「" + req.TargetApp + "」主窗口/多账号，已中止草稿填充，请先点开目标账号窗口后再试。";
                    return res;
                }
                if (hwnd == IntPtr.Zero && req.CanPrepare())
                {
                    WindowActivator.TryActivateFromNativeWindowsTray(req.TargetApp, procNames, out hwnd, out ambiguousWindows);
                }
                if (ambiguousWindows)
                {
                    res.Success = false;
                    res.ErrorMessage = "检测到多个已登录的「" + req.TargetApp + "」主窗口/多账号，已中止草稿填充，请先点开目标账号窗口后再试。";
                    return res;
                }
            }

            if (hwnd == IntPtr.Zero && !alreadyRunning && launcher != null && req.CanPrepare())
            {
                AppLaunchResult launch = launcher.LaunchByQuery(req.TargetApp, false, null);
                if (launch.Success)
                {
                    for (int i = 0; i < 10 && hwnd == IntPtr.Zero && req.CanPrepare(); i++)
                    {
                        Thread.Sleep(400);
                        hwnd = WindowActivator.FindExistingMainWindow(procNames, out ambiguousWindows, out validWindows);
                        if (ambiguousWindows) break;
                    }
                }
            }

            if (ambiguousWindows)
            {
                res.Success = false;
                res.ErrorMessage = "检测到多个已登录的「" + req.TargetApp + "」主窗口/多账号，为避免将草稿填入错误账号，请先点开目标账号窗口后再试。";
                return res;
            }

            if (hwnd == IntPtr.Zero)
            {
                res.Success = false;
                res.ErrorMessage = alreadyRunning
                    ? ("检测到「" + req.TargetApp + "」已在后台运行，但未获取到唯一主窗口（可能已收起至托盘）。为避免重复拉起新登录窗口，请先点开已登录的「" + req.TargetApp + "」窗口后再试。")
                    : ("未找到已打开的「" + req.TargetApp + "」主窗口，请先打开并登录后重试。");
                return res;
            }

            if (!req.CanPrepare() || !WindowActivator.ForceActivateWindow(hwnd))
            {
                res.Success = false;
                res.ErrorMessage = "无法将已登录的「" + req.TargetApp + "」窗口切到前台，已中止草稿填充。";
                return res;
            }

            res.TargetHwnd = hwnd;
            Thread.Sleep(220);

            // 只操作能明确识别的控件。焦点变化或客户端未提供 UIA 时禁止回退到全局按键。
            try
            {
                if (!PrepareDraft(res))
                {
                    res.ErrorMessage = "无法核验目标窗口、唯一收件人或空白输入框，已中止。请手动确认草稿。";
                    return res;
                }
            }
            catch
            {
                res.ErrorMessage = "客户端控件不可用或已改变，已中止。请手动确认草稿。";
                return res;
            }
            res.StepsExecuted.Add("activate:" + req.TargetApp);
            res.StepsExecuted.Add("search_contact:" + req.Recipient);
            res.StepsExecuted.Add("fill_draft_no_send");
            res.Success = true;
            res.Summary = String.Format("已在{0}为「{1}」填好草稿：「{2}」，尚未发送。",
                req.TargetApp, req.Recipient, req.MessageBody);
            return res;
        }

        public CommitActionResult ConfirmCommit(DraftActionResult draft)
        {
            lastActivityUtc = utcNowProvider();
            if (draft == null || draft.Request == null || !draft.Success || Interlocked.Exchange(ref draft.CommitStarted, 1) != 0)
                return new CommitActionResult { Success = false, BackendName = Name, Message = "草稿对象无效" };

            if (draft.DryRun)
            {
                return new CommitActionResult
                {
                    Success = true,
                    Committed = false,
                    Decision = ConfirmationDecision.Confirm,
                    BackendName = Name,
                    Message = String.Format("[演练模式] 已获二次确认，模拟发送至{0}「{1}」：{2}",
                        draft.Request.TargetApp, draft.Request.Recipient, draft.Request.MessageBody)
                };
            }

            try
            {
                if (draft.Success && draft.DraftEditor != null && IsForegroundMatching(draft))
                {
                    AutomationElement root = AutomationElement.FromHandle(draft.TargetHwnd);
                    AutomationElement send = FindUnique(root, ControlType.Button, "发送", "发送(S)", "Send");
                    object pattern;
                    if (send != null && send.TryGetCurrentPattern(InvokePattern.Pattern, out pattern) &&
                        MatchesDraft(draft, draft.Request.MessageBody) && draft.CanCommit != null && draft.CanCommit())
                    {
                        ((InvokePattern)pattern).Invoke();
                        return new CommitActionResult
                        {
                            Success = true,
                            Committed = true,
                            Decision = ConfirmationDecision.Confirm,
                            BackendName = Name,
                            Message = "已点击一次发送按钮，送达状态未知。"
                        };
                    }
                }
            }
            catch
            {
                // 控件可能在确认后失效，绝不重试发送。
            }
            return new CommitActionResult
            {
                Decision = ConfirmationDecision.Confirm,
                BackendName = Name,
                Message = "无法核验原窗口、收件人、草稿或发送按钮。请手动检查消息状态。"
            };
        }

        public void Cancel(DraftActionResult draft)
        {
            lastActivityUtc = utcNowProvider();
            // 保留未发送的草稿，避免切换聊天或手工编辑后误删用户输入。
            if (draft != null) draft.Success = false;
        }

        public bool EnsureIdleShutdown(DateTime nowUtc, int idleTimeoutSeconds) { return false; }
        public void ShutdownNow() { }
        public void Dispose() { }

        private static string[] ResolveProcessNames(string targetApp)
        {
            string[] shared = WindowActivator.ResolveSingleInstanceProcessNames(targetApp);
            if (shared != null && shared.Length > 0) return shared;
            return new[] { targetApp };
        }

        // 输入完整口令时焦点在本次助手输入窗。发送按钮仍只从原聊天窗口查找。
        internal static bool MatchesFocus(IntPtr target, IntPtr textSource, IntPtr foreground, bool editorFocused)
        {
            return target != IntPtr.Zero && foreground != IntPtr.Zero &&
                (foreground == target ? editorFocused : foreground == textSource);
        }

        private static bool IsForegroundMatching(DraftActionResult draft)
        {
            string[] expectedProcessNames = draft.ExpectedProcessNames;
            if (expectedProcessNames == null || expectedProcessNames.Length == 0) return false;
            IntPtr fg = GetForegroundWindow();
            if (!MatchesFocus(draft.TargetHwnd, draft.TextSource, fg, true)) return false;
            try
            {
                uint pid;
                GetWindowThreadProcessId(draft.TargetHwnd, out pid);
                if (pid == 0) return false;
                using (Process p = Process.GetProcessById((int)pid))
                {
                    string name = p.ProcessName ?? "";
                    for (int i = 0; i < expectedProcessNames.Length; i++)
                    {
                        if (name.Equals(expectedProcessNames[i], StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                }
            }
            catch
            {
            }
            return false;
        }

        private static AutomationElement FindUnique(AutomationElement root, ControlType type, params string[] names)
        {
            Condition[] matches = Array.ConvertAll<string, Condition>(names, delegate(string name)
            {
                return new PropertyCondition(AutomationElement.NameProperty, name);
            });
            AutomationElementCollection found = root.FindAll(TreeScope.Descendants, new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, type),
                new PropertyCondition(AutomationElement.IsOffscreenProperty, false),
                matches.Length == 1 ? matches[0] : new OrCondition(matches)));
            return found.Count == 1 && found[0].Current.IsEnabled ? found[0] : null;
        }

        private static ValuePattern EditableValue(AutomationElement editor)
        {
            if (editor == null || editor.Current.IsPassword) return null;
            object value;
            if (!editor.TryGetCurrentPattern(ValuePattern.Pattern, out value)) return null;
            ValuePattern field = (ValuePattern)value;
            return field.Current.IsReadOnly ? null : field;
        }

        private static bool PrepareDraft(DraftActionResult draft)
        {
            if (!IsForegroundMatching(draft)) return false;
            AutomationElement root = AutomationElement.FromHandle(draft.TargetHwnd);
            string recipient = draft.Request.Recipient;
            ValuePattern search = EditableValue(FindUnique(root, ControlType.Edit, "搜索", "搜索联系人", "Search"));
            if (search == null || !String.IsNullOrEmpty(search.Current.Value) || !IsForegroundMatching(draft)) return false;
            if (!draft.Request.CanPrepare()) return false;
            search.SetValue(recipient);
            Thread.Sleep(450);

            AutomationElement item = FindUnique(root, ControlType.ListItem, recipient);
            object selection;
            if (item == null || !item.TryGetCurrentPattern(SelectionItemPattern.Pattern, out selection) ||
                !IsForegroundMatching(draft)) return false;
            if (!draft.Request.CanPrepare()) return false;
            ((SelectionItemPattern)selection).Select();
            Thread.Sleep(350);

            draft.RecipientItem = FindUnique(root, ControlType.ListItem, recipient);
            draft.DraftEditor = FindUnique(root, ControlType.Edit, "输入消息", "消息输入框", "Message", "Type a message", recipient);
            ValuePattern editor = EditableValue(draft.DraftEditor);
            if (editor == null || draft.RecipientItem == null || !IsForegroundMatching(draft)) return false;
            if (!draft.Request.CanPrepare()) return false;
            draft.DraftEditor.SetFocus();
            if (!MatchesDraft(draft, "") || !draft.Request.CanPrepare()) return false;
            editor.SetValue(draft.Request.MessageBody);
            return MatchesDraft(draft, draft.Request.MessageBody);
        }

        private static bool MatchesDraft(DraftActionResult draft, string expectedText)
        {
            object pattern;
            AutomationElement item = draft.RecipientItem;
            ValuePattern editor = EditableValue(draft.DraftEditor);
            AutomationElement root = AutomationElement.FromHandle(draft.TargetHwnd);
            AutomationElement unique = FindUnique(root, ControlType.ListItem, draft.Request.Recipient);
            AutomationElement current = FindUnique(root, ControlType.Edit, "输入消息", "消息输入框", "Message", "Type a message", draft.Request.Recipient);
            return item != null && unique != null && current != null && Automation.Compare(unique, item) &&
                Automation.Compare(current, draft.DraftEditor) && !item.Current.IsOffscreen && item.Current.Name == draft.Request.Recipient &&
                item.TryGetCurrentPattern(SelectionItemPattern.Pattern, out pattern) &&
                ((SelectionItemPattern)pattern).Current.IsSelected &&
                editor != null && editor.Current.Value == expectedText && IsForegroundMatching(draft) &&
                MatchesFocus(draft.TargetHwnd, draft.TextSource, GetForegroundWindow(), draft.DraftEditor.Current.HasKeyboardFocus);
        }
    }

    // 所有 CLI 与常驻进程共享一个排他门禁，涵盖草稿、等待确认、授权和执行阶段。
    internal sealed class ActionLease : IDisposable
    {
        private readonly Mutex mutex;
        private static int busy;

        private ActionLease(Mutex mutex) { this.mutex = mutex; }

        private static string Name
        {
            get
            {
                using (var identity = System.Security.Principal.WindowsIdentity.GetCurrent())
                    return @"Local\DesktopAssistant.Action." + identity.User.Value;
            }
        }

        internal static bool InUse
        {
            get
            {
                if (Volatile.Read(ref busy) != 0) return true;
                Mutex other;
                try
                {
                    if (!Mutex.TryOpenExisting(Name, out other)) return false;
                    other.Dispose();
                    return true;
                }
                catch (UnauthorizedAccessException) { return true; }
            }
        }

        internal static ActionLease TryAcquire()
        {
            if (Interlocked.Exchange(ref busy, 1) != 0) return null;
            Mutex mutex = null;
            bool held = false;
            try
            {
                mutex = new Mutex(false, Name);
                try { held = mutex.WaitOne(0); } catch (AbandonedMutexException) { held = true; }
                return held ? new ActionLease(mutex) : null;
            }
            finally
            {
                if (!held)
                {
                    if (mutex != null) mutex.Dispose();
                    Interlocked.Exchange(ref busy, 0);
                }
            }
        }

        public void Dispose()
        {
            mutex.ReleaseMutex();
            mutex.Dispose();
            Interlocked.Exchange(ref busy, 0);
        }

        internal static void EndCard(IIslandControlClient island, string id)
        {
            LocalDesktopBridge local = island as LocalDesktopBridge;
            if (local != null) local.EndActionCard(id);
        }
    }

    public sealed class L2ActionCoordinator : IDisposable
    {
        private sealed class PendingConfirmSession
        {
            public DateTime ExpiresUtc;
            public int TimeoutMs;
            public readonly Stopwatch Elapsed = Stopwatch.StartNew();
            public ConfirmationDecision Decision;
            public IntPtr TextSource;
            public bool Speaking;
            public bool Ready;
            public ManualResetEventSlim Resolved = new ManualResetEventSlim(false);

            public bool IsExpired(DateTime nowUtc)
            {
                return nowUtc >= ExpiresUtc || Elapsed.ElapsedMilliseconds >= TimeoutMs;
            }
        }

        private readonly AssistantSettings settings;
        private readonly IScreenActionBackend freefallBackend;
        private readonly IScreenActionBackend builtinBackend;
        private readonly Func<DateTime> utcNowProvider;
        private readonly object gate = new object();

        private PendingConfirmSession activeConfirm;
        private volatile bool disposed;
        private int cancellationVersion;
        public Action<int> ListenForDecision { get; set; }
        public int RemainingConfirmationMs
        {
            get
            {
                lock (gate)
                {
                    var s = activeConfirm;
                    if (s == null || !s.Ready || s.Decision != ConfirmationDecision.None) return 0;
                    return Math.Max(0, Math.Min(s.TimeoutMs - (int)s.Elapsed.ElapsedMilliseconds,
                        (int)Math.Min(s.TimeoutMs, (s.ExpiresUtc - utcNowProvider()).TotalMilliseconds)));
                }
            }
        }

        public bool HasPendingConfirmation
        {
            get
            {
                lock (gate)
                {
                    return activeConfirm != null && activeConfirm.Ready && activeConfirm.Decision == ConfirmationDecision.None &&
                        !activeConfirm.IsExpired(utcNowProvider());
                }
            }
        }

        public L2ActionCoordinator(
            AssistantSettings settings,
            IScreenActionBackend freefallBackend,
            IScreenActionBackend builtinBackend,
            Func<DateTime> utcNowProvider)
        {
            this.settings = settings ?? new AssistantSettings();
            this.freefallBackend = freefallBackend;
            this.builtinBackend = builtinBackend;
            this.utcNowProvider = utcNowProvider != null ? utcNowProvider : delegate { return DateTime.UtcNow; };
        }

        public IScreenActionBackend SelectBackend()
        {
            string pref = (settings.L2ActionBackend ?? "auto").Trim().ToLowerInvariant();
            if (pref == "freefall") return freefallBackend;
            if (pref == "builtin") return builtinBackend;
            return builtinBackend ?? freefallBackend;
        }

        public string DescribeBackendStatus()
        {
            IScreenActionBackend backend = SelectBackend();
            return "草稿策略=" + settings.L2ActionBackend + " | " +
                (backend != null && backend.IsAvailable ? backend.Name : "不可核验，请选择 auto 或 builtin");
        }

        public void CancelActive()
        {
            Interlocked.Increment(ref cancellationVersion);
            lock (gate)
            {
                if (activeConfirm == null) return;
                activeConfirm.Decision = ConfirmationDecision.Cancel;
                activeConfirm.Resolved.Set();
            }
        }

        public bool SubmitVoiceDecision(string utterance, out ConfirmationDecision parsedDecision)
        {
            return SubmitDecision(utterance, true, out parsedDecision, IntPtr.Zero);
        }

        public bool SubmitTextDecision(string text, out ConfirmationDecision parsedDecision)
        {
            return SubmitTextDecision(text, out parsedDecision, IntPtr.Zero);
        }

        internal bool SubmitTextDecision(string text, out ConfirmationDecision parsedDecision, IntPtr source)
        {
            return SubmitDecision(text, false, out parsedDecision, source);
        }

        private bool SubmitDecision(string text, bool voice, out ConfirmationDecision parsedDecision, IntPtr source)
        {
            parsedDecision = HighRiskActionGuard.ParseConfirmationUtterance(text);
            lock (gate)
            {
                var s = activeConfirm;
                if (s == null || !s.Ready || s.Decision != ConfirmationDecision.None) return false;
                if (s.IsExpired(utcNowProvider()))
                {
                    s.Decision = parsedDecision = ConfirmationDecision.Expired;
                    s.Resolved.Set();
                    return false;
                }
                if (parsedDecision == ConfirmationDecision.None ||
                    (voice && s.Speaking && parsedDecision == ConfirmationDecision.Confirm)) return false;
                s.Decision = parsedDecision;
                s.TextSource = source;
                s.Resolved.Set();
                return true;
            }
        }

        private static CommitActionResult Rejected(string message)
        {
            return new CommitActionResult { Decision = ConfirmationDecision.Cancel, Message = message };
        }

        public CommitActionResult ExecuteTwoPhaseAction(
            L2ActionRequest req, IIslandControlClient island, bool? micOwned, Action<string> speakCallback,
            int confirmTimeoutMs, int pollIntervalMs)
        {
            if (disposed || !settings.EnableL2ActionAgent) return Rejected("跨软件代操作已关闭。");
            string reason;
            if (HighRiskActionGuard.Classify(req, out reason) != ActionRiskLevel.HighRiskConfirmRequired ||
                req.ActionType != "send_message") return Rejected("安全拦截：" + reason);
            IScreenActionBackend backend = SelectBackend();
            if (backend == null || !backend.IsAvailable) return Rejected("所选后端无法核验草稿，请选择 auto 或 builtin。");
            if (!req.DryRun && island == null) return Rejected("缺少可用确认卡，已停止。");

            int version = Volatile.Read(ref cancellationVersion);
            using (ActionLease lease = ActionLease.TryAcquire())
            using (var probe = req.DryRun ? null : new Win32DisturbanceProbe(null))
            {
                if (lease == null) return Rejected("已有代操作或待确认任务，请先结束。");
                L2ActionRequest copy;
                if (!L2ActionParser.TryParseSendMessage(req.RawCommand, out copy)) return Rejected("消息参数无效。");
                copy.DryRun = req.DryRun;
                copy.CanPrepare = delegate
                {
                    return !disposed && settings.EnableL2ActionAgent && version == Volatile.Read(ref cancellationVersion) &&
                        (probe == null || !probe.Probe().IsLocked);
                };
                if (!copy.CanPrepare()) return Rejected("已停止或锁屏。");
                if (island != null)
                    island.SetAssistantState("thinking", "正在准备草稿 · " + copy.TargetApp, "核验唯一收件人和空白输入框",
                        backend.Name, 0, 15000, micOwned, "", null, false);
                DraftActionResult draft = backend.PlanAndPrepareDraft(copy);
                if (draft == null || !draft.Success)
                {
                    string error = draft == null || String.IsNullOrEmpty(draft.ErrorMessage) ? "草稿准备失败。" : draft.ErrorMessage;
                    if (island != null && copy.CanPrepare())
                        island.SetAssistantState("card", "草稿准备失败", error, backend.Name, 0, 5000, micOwned, "", null, false);
                    return Rejected(error);
                }
                if (!copy.CanPrepare()) { backend.Cancel(draft); return Rejected("任务已取消，未发送。"); }
                CommitActionResult result = ConfirmDraft(draft, backend, island, micOwned, speakCallback,
                    Math.Max(500, Math.Min(15000, confirmTimeoutMs <= 0 ? 15000 : confirmTimeoutMs)),
                    Math.Max(25, Math.Min(100, pollIntervalMs <= 0 ? 100 : pollIntervalMs)));
                if (island != null && copy.CanPrepare())
                    island.SetAssistantState("card", result.Committed ? "已点击发送" : "消息确认", result.Message,
                        backend.Name, 0, 5500, micOwned, "", null, false);
                return result;
            }
        }

        private CommitActionResult ConfirmDraft(DraftActionResult draft, IScreenActionBackend backend,
            IIslandControlClient island, bool? micOwned, Action<string> speakCallback, int timeoutMs, int pollMs)
        {
            L2ActionRequest req = draft.Request;
            string id = "l2b_" + Guid.NewGuid().ToString("N");
            var s = new PendingConfirmSession { TimeoutMs = timeoutMs, ExpiresUtc = utcNowProvider().AddMilliseconds(timeoutMs) };
            Action<int> listen = micOwned == true ? ListenForDecision : null;
            lock (gate) activeConfirm = s;
            try
            {
                if (island != null)
                {
                    var card = island.SetAssistantState("confirm", "二次确认 · " + req.TargetApp + " → " + req.Recipient,
                        "即将发送：「" + req.MessageBody + "」", "请点按钮或明确回复「确认发送」", 0, timeoutMs, micOwned, id,
                        new List<AssistantCardAction> {
                            new AssistantCardAction { Id = "confirm", Label = "确认发送", IsPrimary = true },
                            new AssistantCardAction { Id = "cancel", Label = "取消" }
                        }, false);
                    if (card == null || !card.Ok) { backend.Cancel(draft); return Rejected("确认卡不可用，未发送。"); }
                }
                lock (gate) { s.Speaking = speakCallback != null; s.Ready = true; }

                // 播报与按钮并行，复述不延长截止时间，禁止播报声音自触发。
                if (speakCallback != null || listen != null)
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        lock (gate) if (activeConfirm != s || RemainingConfirmationMs == 0) return;
                        if (speakCallback != null)
                        {
                            try { speakCallback("已在" + req.TargetApp + "准备好发给" + req.Recipient + "的草稿，内容是：" + req.MessageBody + "。请核对后确认。"); }
                            catch { }
                        }
                        lock (gate)
                        {
                            if (activeConfirm != s) return;
                            s.Speaking = false;
                            int remaining = RemainingConfirmationMs;
                            if (listen != null && remaining > 0) { try { listen(remaining); } catch { } }
                        }
                    });

                while (RemainingConfirmationMs > 0)
                {
                    s.Resolved.Wait(Math.Min(pollMs, RemainingConfirmationMs));
                    if (!req.CanPrepare()) { CancelActive(); break; }
                    if (island == null) continue;
                    ConfirmResultInfo info;
                    IslandPipeResponse response = island.GetConfirmResult(id, out info);
                    if (response == null || !response.Ok || info == null) { CancelActive(); break; }
                    if (info.ConfirmId != id) continue;
                    lock (gate)
                    {
                        if (info.Status == "cancelled") s.Decision = ConfirmationDecision.Cancel;
                        else if (info.Status == "expired") s.Decision = ConfirmationDecision.Expired;
                        else if (s.Decision == ConfirmationDecision.None && info.Status == "confirmed" && info.ActionId == "confirm")
                            s.Decision = ConfirmationDecision.Confirm;
                    }
                }
                ConfirmationDecision decision;
                lock (gate)
                {
                    if (s.Decision == ConfirmationDecision.None ||
                        (s.Decision == ConfirmationDecision.Confirm && s.IsExpired(utcNowProvider())))
                        s.Decision = ConfirmationDecision.Expired;
                    decision = s.Decision;
                    draft.TextSource = s.TextSource;
                }
                draft.CanCommit = delegate
                {
                    lock (gate) return activeConfirm == s && s.Decision == ConfirmationDecision.Confirm &&
                        !s.IsExpired(utcNowProvider()) && req.CanPrepare();
                };
                if (decision == ConfirmationDecision.Confirm && draft.CanCommit()) return backend.ConfirmCommit(draft);
                backend.Cancel(draft);
                return new CommitActionResult {
                    Decision = decision == ConfirmationDecision.Expired ? decision : ConfirmationDecision.Cancel,
                    BackendName = backend.Name,
                    Message = decision == ConfirmationDecision.Expired ? "确认超时，未发送。" : "已取消，草稿未发送。"
                };
            }
            finally
            {
                lock (gate) if (activeConfirm == s) activeConfirm = null;
                if (listen != null) { try { listen(0); } catch { } }
                draft.CanCommit = null;
                draft.TextSource = IntPtr.Zero;
                s.Resolved.Dispose();
                ActionLease.EndCard(island, id);
            }
        }

        public bool TickIdleHibernate()
        {
            DateTime nowUtc = utcNowProvider();
            bool shut = false;
            if (freefallBackend != null)
                shut |= freefallBackend.EnsureIdleShutdown(nowUtc, settings.FreefallIdleTimeoutSeconds);
            if (builtinBackend != null)
                shut |= builtinBackend.EnsureIdleShutdown(nowUtc, settings.FreefallIdleTimeoutSeconds);
            return shut;
        }

        public void Dispose()
        {
            disposed = true;
            CancelActive();
            if (freefallBackend != null) { try { freefallBackend.Dispose(); } catch { } }
            if (builtinBackend != null) { try { builtinBackend.Dispose(); } catch { } }
        }
    }
}
