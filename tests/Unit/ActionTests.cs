using System;
using System.Collections.Generic;
using System.Threading;

namespace DesktopAssistant
{
    internal static class ActionTests
    {
        private static void Check(bool condition, string reason)
        {
            if (!condition) throw new InvalidOperationException(reason);
        }

        public static void Run()
        {
            L2ActionRequest req;
            foreach (string input in new[] { "Lume 开了哪些组件？", "Lume 开启了哪些组件？", "Lume 时钟可以换成哪些样式？",
                "Lume 有哪些可下载的时钟样式？", "不要修改 Lume 时钟样式", "先别切歌", "怎么关闭天气组件？",
                "用 Freefall 在后台操作画图", "用 Freefall 在后台操作", "用 Freefall 在微信里回复张三收到并发送",
                "打开微信然后给张三发消息", "帮我在 Lume 里开通会员", "用 Freefall 任意点一下" })
            {
                Check(!L2ActionParser.TryParseDirectDesktopTask(input, out req), "不能当成通用桌面操作 " + input);
            }
            string reason;
            foreach (string input in new[] { "用 Freefall 删文件", "用 Freefall 删除文件", "帮我在 Lume 里开通会员",
                "帮我修改密码", "用 Freefall 重启", "打开 DesktopSuite", "用 Freefall 删除桌面上的文件" })
            {
                Check(HighRiskActionGuard.Classify(new L2ActionRequest { ActionType = "ui_workflow", RawCommand = input,
                    DirectExecute = true }, out reason) == ActionRiskLevel.Forbidden, "禁止执行 " + input);
            }
            Check(L2ActionParser.TryParseDirectDesktopTask("把 Lume 时钟换成像素风", out req) && !req.DirectExecute,
                "Lume 默认只读");
            Check(HighRiskActionGuard.Classify(req, out reason) == ActionRiskLevel.HighRiskConfirmRequired, "Lume 须单次授权");
            req.DirectExecute = true;
            Check(HighRiskActionGuard.Classify(req, out reason) == ActionRiskLevel.Forbidden, "伪造授权不得生效");
            Check(L2ActionParser.TryParseDirectDesktopTask("在记事本里写一行明天复盘", out req) &&
                req.ExecutionMode == "background" && req.PrivateAppName == "notepad", "记事本只允许后台模式");
            req.PrivateAppName = "";
            Check(HighRiskActionGuard.Classify(req, out reason) == ActionRiskLevel.Forbidden, "缺少目标");
            VerifyExecution();
            VerifyDrafts();
        }

        private sealed class Cards : IAssistantPopupPresenter
        {
            public string Response = "allow_once";
            public string StopResponse = "";
            public Action<string> OnShow;
            public int Stops;
            public int Permissions;
            public int Resumes;
            public bool BadTtl;
            public Action Late;
            public string LastBody;
            public void ShowState(string state, string title, string text, string subtext, int level, int ttlMs,
                string id, List<AssistantCardAction> actions, Action<string, string, string> callback)
            {
                if (String.IsNullOrEmpty(id)) return;
                if (OnShow != null) OnShow(id);
                if (id.StartsWith("ff_once_")) Permissions++;
                if (id.StartsWith("ff_stop_")) Stops++;
                if (id.StartsWith("ff_pause_")) Resumes++;
                if (state == "executing" && ttlMs != 0) BadTtl = true;
                if (state == "confirm") LastBody = text;
                string result = id.StartsWith("ff_pause_") ? "resume" : state == "executing" ? StopResponse : Response;
                if (Late != null) Late();
                Late = delegate { callback(id, "confirmed", "confirm"); };
                if (result == "") return;
                callback(id, result == "cancel" ? "cancelled" : "confirmed", result);
                callback(id, "confirmed", "confirm");
            }
            public void Clear() { }
            public void Dispose() { }
        }

        private sealed class Window : IFreefallTarget
        {
            public bool Paused { get; set; }
            public bool Stopped { get; set; }
            public int Opens, Inputs, Checks, Disposed;
            public string Failure = "";
            public string Result = "";
            public Action WhenOpen;
            public string Prepare(L2ActionRequest request) { return ""; }
            public void Open(L2ActionRequest request, Func<bool> active)
            {
                Opens++;
                if (WhenOpen != null) WhenOpen();
                if (Failure == "missing") throw new InvalidOperationException("缺少客户端");
            }
            public void Resume() { Paused = false; }
            public FreefallStep Next(L2ActionRequest req)
            {
                if (Failure == "no_frame") return null;
                if (req.ActionType == "notepad_write") return new FreefallStep { Kind = "write" };
                return new FreefallStep {
                    Kind = req.Operation, Component = req.Component, Style = req.Style,
                    Label = req.Operation == "style" ? "应用" + req.Style :
                        req.Operation == "download" ? "免费下载并应用" + req.Style : req.Component,
                    Left = -1200, Top = -80, X = Failure == "outside" ? 100 : 80, Y = 50,
                    Width = 100, Height = 90, Focused = Failure != "focus", Unobstructed = Failure != "occluded",
                    Risky = Failure == "login", QuotaKnown = Failure != "unknown", Free = Failure != "paid"
                };
            }
            public bool Check(FreefallStep step, L2ActionRequest req)
            {
                Checks++;
                return Failure != "confirmation";
            }
            public string Apply(FreefallStep step, L2ActionRequest req, Func<bool> active)
            {
                if (!active()) throw new OperationCanceledException();
                Inputs++;
                Result = req.Component + ":" + req.Operation + ":" + req.Style;
                return Failure == "asked" || Failure == "max_turns" || Failure == "unverified" ? Failure : "done";
            }
            public bool Verified(L2ActionRequest req) { return Failure != "mismatch" && Inputs == 1; }
            public void Dispose() { Disposed++; }
        }

        private static L2ActionRequest Parse(string text)
        {
            L2ActionRequest r;
            Check(L2ActionParser.TryParseDirectDesktopTask(text, out r), "无法解析 " + text);
            return r;
        }

        private static void VerifyExecution()
        {
            var cfg = new AssistantSettings { EnableL2ActionAgent = true };
            var cards = new Cards();
            var w = new Window();
            long elapsed = 0;
            using (var bridge = new LocalDesktopBridge(cards))
            using (var runner = new FreefallDesktopRunner(cfg, delegate { return w; }, delegate { return elapsed; }))
            {
                var style = Parse("用 Freefall 把 Lume 时钟换成像素风");
                var background = Parse("在记事本里写一行测试");
                var download = Parse("用 Freefall 在 Lume 里下载极简时钟样式并应用");
                var toggle = Parse("用 Freefall 关闭 Lume 天气组件");
                Check(!runner.RunInteractive(Parse("把 Lume 时钟换成像素风"), bridge, false, null).Success &&
                    cards.Permissions == 0 && w.Opens == 0, "未请求代操作必须保持只读");
                Check(!runner.RunDirectTask(style, false).Success && runner.RunDirectTask(style, true).Success &&
                    runner.RunDirectTask(background, true).Success && w.Opens == 0 && w.Inputs == 0, "无卡或演练禁止真实运行");
                cfg.EnableL2ActionAgent = false;
                Check(!runner.RunInteractive(background, bridge, false, null).Success && w.Opens == 0, "总开关");
                cfg.EnableL2ActionAgent = true;
                var forged = style.Copy();
                forged.DirectExecute = true;
                Check(!runner.RunInteractive(forged, bridge, false, null).Success && w.Opens == 0, "伪造参数");
                using (var missing = new LocalDesktopBridge(null))
                    Check(!runner.RunInteractive(background, missing, false, null).Success && w.Opens == 0, "无停止入口");
                cards.Response = "cancel";
                Check(!runner.RunInteractive(style, bridge, false, null).Success && w.Opens == 0, "拒绝授权");
                cards.Response = "allow_once";
                cards.StopResponse = "stop";
                Check(!runner.RunInteractive(style, bridge, false, null).Success && w.Opens == 0, "启动前点停止");
                cards.StopResponse = "";
                Check(runner.RunInteractive(background, bridge, false, delegate { runner.CancelActive(); }).Cancelled &&
                    w.Opens == 0, "播报期间停止");
                foreach (string failure in new[] { "outside", "occluded", "focus", "no_frame", "confirmation", "paid", "login", "unknown" })
                {
                    w = new Window { Failure = failure };
                    var res = runner.RunInteractive(download, bridge, false, null);
                    Check(!res.Success && w.Inputs == 0 && w.Disposed == 1, "动作前拒绝 " + failure);
                }
                foreach (string failure in new[] { "asked", "max_turns", "unverified", "mismatch" })
                {
                    w = new Window { Failure = failure };
                    Check(!runner.RunInteractive(style, bridge, false, null).Success && w.Inputs == 1,
                        "缺少完成证据不得报成功或重试 " + failure);
                }
                w = new Window { Failure = "missing" };
                Check(!runner.RunInteractive(background, bridge, false, null).Success && w.Inputs == 0 &&
                    w.Opens == 1, "后台不可用绝不回退");
                w = new Window();
                w.WhenOpen = delegate
                {
                    elapsed = 121000;
                    Check(!bridge.SetAssistantState("card", "专注到期", "", "", 0, 9000, false, "", null, false).Ok,
                        "执行中不能抢卡");
                    Check(ActionLease.InUse && ActionLease.TryAcquire() == null, "不可并发");
                    runner.CancelActive();
                };
                Check(runner.RunInteractive(style, bridge, false, null).Cancelled && !cards.BadTtl && w.Inputs == 0, "121 秒仍可停止");
                elapsed = 0;
                w = new Window { WhenOpen = delegate { elapsed = 150000; } };
                Check(runner.RunInteractive(style, bridge, false, null).Summary.Contains("超时") && w.Inputs == 0, "150 秒上限");
                elapsed = 0;
                w = new Window { Paused = true };
                Check(runner.RunInteractive(style, bridge, false, null).Success && w.Inputs == 1 &&
                    cards.Resumes == 1 && w.Result == "时钟:style:像素风", "明确继续、时钟回读");
                w = new Window();
                Check(runner.RunInteractive(toggle, bridge, false, null).Success && w.Result == "天气:disable:", "组件开关");
                w = new Window();
                Check(runner.RunInteractive(download, bridge, false, null).Success && w.Result == "时钟:download:极简", "明确免费");
                w = new Window();
                Check(runner.RunInteractive(background, bridge, false, null).Success && w.Inputs == 1, "后台一次写入");
                cards.Response = "cancel";
                w = new Window();
                Check(!runner.RunInteractive(download, bridge, false, null).Success && w.Opens == 0, "授权不可复用");
            }
        }

        private sealed class Chat : IScreenActionBackend
        {
            public int Submitted;
            public IntPtr TextSource;
            public string Contact, Editor, CurrentWindow;
            public bool Unique = true;
            public string Name { get { return "mock-uia"; } }
            public bool IsAvailable { get { return true; } }
            public bool IsRunning { get { return false; } }
            public DateTime LastActivityUtc { get { return DateTime.MinValue; } }
            public DraftActionResult PlanAndPrepareDraft(L2ActionRequest req)
            {
                Contact = req.Recipient;
                Editor = req.MessageBody;
                CurrentWindow = req.TargetApp;
                return new DraftActionResult { Request = req, DryRun = true, Success = Unique };
            }
            public CommitActionResult ConfirmCommit(DraftActionResult draft)
            {
                TextSource = draft.TextSource;
                bool ok = draft.CanCommit() && draft.Request.Recipient == Contact &&
                    draft.Request.MessageBody == Editor && draft.Request.TargetApp == CurrentWindow;
                if (ok) Submitted++;
                return new CommitActionResult { Committed = ok, Success = ok };
            }
            public void Cancel(DraftActionResult draft) { }
            public bool EnsureIdleShutdown(DateTime now, int timeout) { return false; }
            public void ShutdownNow() { }
            public void Dispose() { }
        }

        private static void VerifyDrafts()
        {
            var chatWindow = new IntPtr(10);
            var textWindow = new IntPtr(20);
            Check(BuiltinSafeUiActionBackend.MatchesFocus(chatWindow, IntPtr.Zero, chatWindow, true), "原聊天编辑框");
            Check(!BuiltinSafeUiActionBackend.MatchesFocus(chatWindow, IntPtr.Zero, textWindow, false), "语音确认不能换窗");
            Check(BuiltinSafeUiActionBackend.MatchesFocus(chatWindow, textWindow, textWindow, false), "仅本次文字确认窗口");
            Check(!BuiltinSafeUiActionBackend.MatchesFocus(chatWindow, textWindow, new IntPtr(30), false), "其他窗口拒绝提交");
            Check(!BuiltinSafeUiActionBackend.MatchesFocus(chatWindow, textWindow, chatWindow, false), "聊天框焦点变化");
            var cfg = new AssistantSettings { EnableL2ActionAgent = true };
            var cards = new Cards();
            DateTime now = DateTime.UtcNow;
            var chat = new Chat();
            var other = new Chat();
            using (var bridge = new LocalDesktopBridge(cards))
            using (var coord = new L2ActionCoordinator(cfg, other, chat, delegate { return now; }))
            {
                foreach (string name in new[] { "微信", "QQ" })
                {
                    L2ActionRequest req;
                    Check(L2ActionParser.TryParseSendMessage("给测试联系人发" + name + "说测试正文", out req), "解析 " + name);
                    req.DryRun = true;
                    int count = chat.Submitted;
                    cards.Response = "cancel";
                    Check(!coord.ExecuteTwoPhaseAction(req, bridge, true, null, 500, 25).Committed, "取消 " + name);
                    cards.Response = "confirm";
                    chat.Unique = false;
                    Check(!coord.ExecuteTwoPhaseAction(req, bridge, true, null, 500, 25).Committed, "同名 " + name);
                    chat.Unique = true;
                    foreach (string change in new[] { "editor", "contact", "window", "late" })
                    {
                        cards.OnShow = delegate(string id)
                        {
                            if (change == "editor") chat.Editor = "改稿";
                            if (change == "contact") chat.Contact = "另一人";
                            if (change == "window") chat.CurrentWindow = "另一窗口";
                            if (change == "late") now = now.AddSeconds(16);
                        };
                        Check(!coord.ExecuteTwoPhaseAction(req, bridge, true, null, 500, 25).Committed &&
                            chat.Submitted == count, "拒绝无效提交 " + name + " " + change);
                    }
                    cards.OnShow = null;
                    cards.Response = "";
                    Check(!coord.ExecuteTwoPhaseAction(req, bridge, true, null, 500, 25).Committed &&
                        chat.Submitted == count, "旧卡回调和超时 " + name);
                    Check(coord.ExecuteTwoPhaseAction(req, bridge, false, delegate
                    {
                        ConfirmationDecision d;
                        coord.SubmitTextDecision("确认发送", out d, textWindow);
                    }, 1000, 25).Committed && chat.Submitted == count + 1 && chat.TextSource == textWindow, "显式文字确认 " + name);
                    count++;
                    cards.Response = "confirm";
                    using (var slow = new ManualResetEventSlim(false))
                    {
                        bool pressed = false;
                        try
                        {
                            pressed = coord.ExecuteTwoPhaseAction(req, bridge, true, delegate
                            {
                                ConfirmationDecision d;
                                coord.SubmitVoiceDecision("确认发送", out d);
                                slow.Wait(1200);
                            }, 600, 50).Committed;
                        }
                        finally { slow.Set(); }
                        Check(pressed && chat.TextSource == IntPtr.Zero && chat.Submitted == count + 1 && other.Submitted == 0 &&
                            cards.LastBody.Contains("测试正文"), "慢播报期间按钮仅提交一次 " + name);
                    }
                }
            }
        }
    }
}
