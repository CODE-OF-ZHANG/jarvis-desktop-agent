using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace DesktopAssistant
{
    public sealed class FreefallInstallInfo
    {
        public string RootDir { get; set; }
        public string PythonExe { get; set; }
        public string WindowsClientExe { get; set; }
        public string BrainCmd { get; set; }

        public bool IsLiveReady { get { return !String.IsNullOrEmpty(PythonExe) && File.Exists(PythonExe); } }
        public bool IsBackgroundReady { get { return IsLiveReady && !String.IsNullOrEmpty(WindowsClientExe) && File.Exists(WindowsClientExe); } }

        public FreefallInstallInfo()
        {
            RootDir = "";
            PythonExe = "";
            WindowsClientExe = "";
            BrainCmd = "";
        }
    }

    public sealed class FreefallRunResult
    {
        public bool Success { get; set; }
        public bool Cancelled { get; set; }
        public string ModeUsed { get; set; }
        public string ProviderUsed { get; set; }
        public int ExitCode { get; set; }
        public long ElapsedMs { get; set; }
        public string Summary { get; set; }
        public string RawOutput { get; set; }

        public FreefallRunResult()
        {
            ModeUsed = "";
            ProviderUsed = "";
            Summary = "";
            RawOutput = "";
        }
    }

    /// <summary>真实执行仅接受白名单动作、可用停止卡及可独立核验的结果。CLI 参数构造只保留兼容测试。</summary>
    public sealed class FreefallDesktopRunner : IDisposable
    {
        private readonly AssistantSettings settings;
        private readonly SettingsStore store;
        private int cancellationVersion;
        private volatile bool disposed;
        private readonly Func<IFreefallTarget> testTarget;

        private readonly Func<long> elapsedForTest;

        internal FreefallDesktopRunner(AssistantSettings settings, Func<IFreefallTarget> testTarget, Func<long> elapsedForTest)
            : this(settings, (SettingsStore)null)
        {
            this.testTarget = testTarget;
            this.elapsedForTest = elapsedForTest;
        }

        public FreefallDesktopRunner(AssistantSettings settings, SettingsStore store)
        {
            this.settings = settings ?? new AssistantSettings();
            this.store = store;
        }

        public static FreefallInstallInfo DiscoverInstallation(AssistantSettings cfg)
        {
            FreefallInstallInfo info = new FreefallInstallInfo();
            List<string> candidateRoots = new List<string>();

            if (cfg != null && !String.IsNullOrWhiteSpace(cfg.FreefallExecutablePath))
            {
                string custom = cfg.FreefallExecutablePath.Trim();
                if (Directory.Exists(custom))
                {
                    candidateRoots.Add(custom);
                }
                else if (File.Exists(custom))
                {
                    string dir = Path.GetDirectoryName(custom) ?? "";
                    if (!String.IsNullOrEmpty(dir))
                    {
                        candidateRoots.Add(dir);
                        string parent = Path.GetDirectoryName(dir) ?? "";
                        if (!String.IsNullOrEmpty(parent)) candidateRoots.Add(parent);
                    }
                }
            }

            candidateRoots.Add(@"C:\Program Files\Freefall");
            candidateRoots.Add(@"C:\Program Files (x86)\Freefall");
            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            candidateRoots.Add(Path.Combine(localApp, @"Programs\Freefall"));
            candidateRoots.Add(Path.Combine(localApp, @"Freefall"));

            for (int i = 0; i < candidateRoots.Count; i++)
            {
                string root = candidateRoots[i];
                if (String.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;
                string py = Path.Combine(root, @"brain\python\python.exe");
                string win = Path.Combine(root, @"bin\freefall-windows.exe");
                string brain = Path.Combine(root, "freefall-brain.cmd");
                if (File.Exists(py) || File.Exists(win))
                {
                    info.RootDir = root;
                    info.PythonExe = File.Exists(py) ? py : "";
                    info.WindowsClientExe = File.Exists(win) ? win : "";
                    info.BrainCmd = File.Exists(brain) ? brain : "";
                    return info;
                }
            }

            return info;
        }

        public static string ResolveProviderSpec(AssistantSettings cfg)
        {
            if (cfg != null && !String.IsNullOrWhiteSpace(cfg.FreefallProviderSpec))
                return cfg.FreefallProviderSpec.Trim();
            string model = (cfg != null && !String.IsNullOrWhiteSpace(cfg.VisionModel))
                ? cfg.VisionModel.Trim()
                : "MiniMax-M3.1-Flash";
            return "openai-compatible:" + model;
        }

        internal static string BuildCliArguments(
            L2ActionRequest req,
            string providerSpec,
            int maxTurns,
            bool dryRun)
        {
            return BuildCliArguments(req, providerSpec, maxTurns, dryRun, null);
        }

        internal static string BuildCliArguments(
            L2ActionRequest req,
            string providerSpec,
            int maxTurns,
            bool dryRun,
            string runsDir)
        {
            string task = (req != null && !String.IsNullOrWhiteSpace(req.TaskPrompt))
                ? req.TaskPrompt.Trim()
                : (req != null ? (req.RawCommand ?? "").Trim() : "");
            int turns = Math.Max(2, Math.Min(25, maxTurns <= 0 ? 10 : maxTurns));
            string modeFlag = dryRun ? "--dry-run" : "--live --yes-live";
            string runsPart = String.IsNullOrWhiteSpace(runsDir) ? "" : (" --runs-dir " + QuoteArg(runsDir));

            return String.Format(
                "-I -B -X utf8 -m freefall.cli run {0} --provider {1} --decider local --stt-language zh --max-turns {2}{3} --text {4}",
                modeFlag,
                QuoteArg(providerSpec),
                turns,
                runsPart,
                QuoteArg(task));
        }

        public string DescribeStatus()
        {
            var info = DiscoverInstallation(settings);
            string status = "文件 Python=" + (info.IsLiveReady ? "有" : "无") +
                "，Windows 客户端=" + (info.IsBackgroundReady ? "有" : "无") +
                " | 已配置 " + ResolveProviderSpec(settings) + "（受限操作不上传） | ";
            try
            {
                using (var runtime = new FreefallRuntime(info, store, delegate { return !disposed; }))
                {
                    runtime.VerifyDependencies();
                    status += "0.3.2 依赖及离线风险校验通过 | ";
                    runtime.VerifyBackground();
                    status += "后台本机握手已验证，空白记事本控件按次核验";
                }
            }
            catch (InvalidOperationException ex) { status += "不可用：" + ex.Message; }
            catch (TimeoutException) { status += "后台探测超时"; }
            catch { status += "后台探测失败，未取得可验证结果"; }
            return status + " | Live 默认只读，仅模拟验证，缺少可核验的设置控件时停用。";
        }

        public void CancelActive() { Interlocked.Increment(ref cancellationVersion); }

        public FreefallRunResult RunDirectTask(L2ActionRequest req, bool dryRun)
        {
            if (dryRun && req != null)
            {
                req = req.Copy();
                req.DryRun = true;
            }
            return RunInteractive(req, null, false, null);
        }

        private static FreefallRunResult Report(string message)
        {
            return new FreefallRunResult { Summary = message, ExitCode = -1 };
        }

        public FreefallRunResult RunInteractive(L2ActionRequest request, IIslandControlClient island,
            bool? micOwned, Action<string> speak)
        {
            int version = Volatile.Read(ref cancellationVersion);
            string reason;
            if (disposed || !settings.EnableL2ActionAgent) return Report("跨软件代操作已关闭。");
            L2ActionRequest req = request == null ? null : request.Copy();
            if (HighRiskActionGuard.Classify(req, out reason) == ActionRiskLevel.Forbidden)
                return Report("安全拦截：" + reason);
            if (req.ActionType == "send_message") return Report("消息只能通过草稿确认流程提交。");
            bool live = req.ActionType == "lume_control";
            if (req.DryRun) return new FreefallRunResult { Success = true, ModeUsed = "dry-run",
                Summary = "已在本机演练 " + req.TaskPrompt + "。未捕获画面、联网、切换窗口或注入输入。" };
            if (live && !req.AllowOnceRequested)
                return Report("Lume 默认只读，请在设置中选择「" + req.Component + "」并执行「" + req.TaskPrompt + "」。");
            if (island == null) return Report("缺少可用停止卡，拒绝真实执行。");

            var result = Report("任务状态未核验，未重试。");
            result.ModeUsed = live ? "live" : "background";
            var timer = Stopwatch.StartNew();
            using (var lease = ActionLease.TryAcquire())
            using (var probe = testTarget == null ? new Win32DisturbanceProbe(null) : null)
            {
                if (lease == null) return Report("已有代操作或待确认任务，请先结束。");
                string card = "";
                IFreefallTarget target = null;
                Func<bool> active = delegate
                {
                    if (disposed || version != Volatile.Read(ref cancellationVersion) ||
                        !settings.EnableL2ActionAgent || (probe != null && probe.Probe().IsLocked) ||
                        (target != null && target.Stopped)) return false;
                    if ((elapsedForTest == null ? timer.ElapsedMilliseconds : elapsedForTest()) >= (live ? 150000 : 120000)) throw new TimeoutException();
                    return card.Length == 0 || CardStatus(island, card) == "pending";
                };
                try
                {
                    if (!active()) throw new OperationCanceledException();
                    target = testTarget == null ? new FreefallTarget(store, settings) : testTarget();
                    string skip = target.Prepare(req);
                    if (!String.IsNullOrEmpty(skip)) return Report(skip);
                    if (live)
                    {
                        card = "ff_once_" + Guid.NewGuid().ToString("N");
                        if (!ShowCard(island, micOwned, card, req, "allow_once")) return Report("无法显示本次授权卡，未执行。");
                        var permission = Stopwatch.StartNew();
                        while (active() && permission.ElapsedMilliseconds < 15000) Thread.Sleep(35);
                        bool allowed = permission.ElapsedMilliseconds < 15000 && CardStatus(island, card) == "allow_once";
                        ActionLease.EndCard(island, card);
                        card = "";
                        if (!allowed || !active()) throw new OperationCanceledException();
                    }
                    card = "ff_stop_" + Guid.NewGuid().ToString("N");
                    if (!ShowCard(island, micOwned, card, req, "stop")) return Report("停止卡不可用，未启动任务。");
                    if (!active()) throw new OperationCanceledException();
                    if (speak != null)
                    {
                        var spoken = System.Threading.Tasks.Task.Factory.StartNew(delegate
                        {
                            try { speak(live ? "请留意执行卡，移动鼠标会暂停，连按两次退出键可停止。" : "正在核验空白记事本，可随时停止。"); }
                            catch { }
                        });
                        while (!spoken.Wait(35)) if (!active()) throw new OperationCanceledException();
                    }
                    if (!active()) throw new OperationCanceledException();
                    target.Open(req, active);
                    if (!active()) throw new OperationCanceledException();
                    int limit = Math.Max(2, Math.Min(25, settings.FreefallMaxTurns <= 0 ? 10 : settings.FreefallMaxTurns));
                    for (int turn = 0; turn < limit; turn++)
                    {
                        if (!active()) throw new OperationCanceledException();
                        if (live && target.Paused)
                        {
                            ActionLease.EndCard(island, card);
                            card = "ff_pause_" + Guid.NewGuid().ToString("N");
                            if (!ShowCard(island, micOwned, card, req, "resume")) throw new OperationCanceledException();
                            while (active()) Thread.Sleep(35);
                            if (CardStatus(island, card) != "resume") throw new OperationCanceledException();
                            ActionLease.EndCard(island, card);
                            card = "ff_stop_" + Guid.NewGuid().ToString("N");
                            if (!ShowCard(island, micOwned, card, req, "stop") || !active()) throw new OperationCanceledException();
                            target.Resume();
                            continue;
                        }
                        var step = target.Next(req);
                        if (step == null || !step.Allowed(req))
                            return Report("无法核验目标、窗口位置或免费标记，未继续。");
                        if (!active()) throw new OperationCanceledException();
                        if (target.Paused || !target.Check(step, req))
                        {
                            if (target.Paused) continue;
                            return Report("动作安全状态未核验，未继续。");
                        }
                        if (!active()) throw new OperationCanceledException();
                        if (target.Paused) continue;
                        string status = target.Apply(step, req, active);
                        if (!active()) throw new OperationCanceledException();
                        if (status == "next" && live) continue;
                        result.Success = status == "done" && target.Verified(req);
                        result.Summary = result.Success ? (live ? "本次操作完成，已回读核验。" : "已在空白记事本后台写入一行并核对，未保存。") :
                            status == "asked" ? "需要补充信息，未继续。" : "结果未能核验，不会重试，请手动检查。";
                        result.ExitCode = result.Success ? 0 : -1;
                        return result;
                    }
                    result.Summary = "已达到最大轮次，结果未核验。";
                }
                catch (OperationCanceledException) { result.Cancelled = true; result.Summary = "已取消本次任务，未重试。"; }
                catch (TimeoutException) { result.Summary = "执行超时，已停止。"; }
                catch (InvalidOperationException ex) { result.Summary = ex.Message; }
                catch { result.Summary = "目标或安全检查不可用，已停止。"; }
                finally
                {
                    if (target != null) target.Dispose();
                    ActionLease.EndCard(island, card);
                    result.ElapsedMs = timer.ElapsedMilliseconds;
                }
                return result;
            }
        }

        private static bool ShowCard(IIslandControlClient island, bool? mic, string id, L2ActionRequest req, string mode)
        {
            bool permission = mode == "allow_once";
            bool paused = mode == "resume";
            var buttons = new List<AssistantCardAction>();
            if (permission || paused) buttons.Add(new AssistantCardAction { Id = mode,
                Label = permission ? "允许本次操作" : "继续", IsPrimary = true });
            buttons.Add(new AssistantCardAction { Id = permission ? "cancel" : "stop", Label = permission ? "取消" : "停止" });
            var response = island.SetAssistantState(permission ? "confirm" : "executing",
                permission ? "Lume · 仅授权这一次" : paused ? "已暂停，等待你继续" : "正在执行 · " + req.TargetApp,
                req.TaskPrompt, permission ? (req.Operation == "download" ? "需要下载，仅限明确免费项目。" : "无需下载，将实际更改设置。")
                    : req.ActionType == "notepad_write" ? "后台核对，不自动保存" : "移动鼠标暂停，连按两次 Esc 停止",
                0, permission ? 15000 : 0, mic, id, buttons, false);
            return response != null && response.Ok;
        }

        private static string CardStatus(IIslandControlClient island, string id)
        {
            ConfirmResultInfo info;
            var response = island.GetConfirmResult(id, out info);
            if (response == null || !response.Ok || info == null || info.ConfirmId != id) return "invalid";
            return info.Status == "confirmed" && info.ActionId != "pending" ? info.ActionId : info.Status;
        }

        internal static string GenerateOwnerTokenHex()
        {
            byte[] buf = new byte[32];
            using (RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider())
            {
                rng.GetBytes(buf);
            }
            StringBuilder sb = new StringBuilder(64);
            for (int i = 0; i < buf.Length; i++) sb.Append(buf[i].ToString("x2"));
            return sb.ToString();
        }

        public static string QuoteArg(string arg)
        {
            if (String.IsNullOrEmpty(arg)) return "\"\"";
            StringBuilder sb = new StringBuilder();
            sb.Append('"');
            int backslashes = 0;
            for (int i = 0; i < arg.Length; i++)
            {
                char c = arg[i];
                if (c == '\\')
                {
                    backslashes++;
                }
                else if (c == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1);
                    sb.Append('"');
                    backslashes = 0;
                }
                else
                {
                    if (backslashes > 0)
                    {
                        sb.Append('\\', backslashes);
                        backslashes = 0;
                    }
                    sb.Append(c);
                }
            }
            if (backslashes > 0) sb.Append('\\', backslashes * 2);
            sb.Append('"');
            return sb.ToString();
        }

        public void Dispose() { disposed = true; CancelActive(); }
    }
}
