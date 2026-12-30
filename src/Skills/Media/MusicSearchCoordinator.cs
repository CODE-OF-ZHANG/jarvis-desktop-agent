using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace DesktopAssistant
{
    public sealed class MusicSearchRequest
    {
        public string RawCommand { get; set; }
        public string TargetApp { get; set; }
        public string SearchQuery { get; set; }
        public string Mood { get; set; }
        public string ReplyEmotion { get; set; }
        public bool DryRun { get; set; }

        public MusicSearchRequest()
        {
            RawCommand = "";
            TargetApp = "";
            SearchQuery = "";
            Mood = "";
            ReplyEmotion = "calm";
        }
    }

    public sealed class MusicSearchBackendResult
    {
        public string Status { get; set; } // done | blocked_paywall | blocked_login | outside | occluded | gate_blocked | cancelled | window_lost | max_turns | dry_run_ok | unavailable | error
        public string TrackHint { get; set; }
        public string Message { get; set; }
        public int ClickCount { get; set; }

        public MusicSearchBackendResult()
        {
            Status = "unavailable";
            TrackHint = "";
            Message = "";
        }
    }

    public sealed class MusicSearchOutcome
    {
        public bool Success { get; set; }
        public bool Cancelled { get; set; }
        public bool VerifiedBySmtc { get; set; }
        public string Status { get; set; }
        public string TargetApp { get; set; }
        public string PlayingTitle { get; set; }
        public string PlayingArtist { get; set; }
        public string Emotion { get; set; }
        public string Summary { get; set; }

        public MusicSearchOutcome()
        {
            Status = "";
            TargetApp = "";
            PlayingTitle = "";
            PlayingArtist = "";
            Emotion = "calm";
            Summary = "";
        }
    }

    public interface IMusicSearchBackend : IDisposable
    {
        MusicSearchBackendResult ExecuteSearchInWindow(
            MusicSearchRequest request,
            IntPtr hwnd,
            uint pid,
            string processName,
            Func<bool> isActive,
            Func<bool> waitResumeAfterPause);
    }

    /// <summary>
    /// 8.8 生产后端：在独立 Win32 Job Object 和私有临时工作目录中启动 freefall/music_agent.py，
    /// 只采集目标播放器窗口区域（严禁全屏），API Key 仅通过子进程环境变量传递（不进命令行或日志）。
    /// </summary>
    public sealed class FreefallMusicSearchBackend : IMusicSearchBackend
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateJobObject(IntPtr attributes, string name);
        [DllImport("kernel32.dll")]
        private static extern bool SetInformationJobObject(IntPtr handle, int level, IntPtr data, int bytes);
        [DllImport("kernel32.dll")]
        private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        private readonly SettingsStore store;
        private readonly AssistantSettings settings;

        public FreefallMusicSearchBackend(SettingsStore store, AssistantSettings settings)
        {
            this.store = store;
            this.settings = settings ?? new AssistantSettings();
        }

        public static string ResolveMusicProviderSpec(AssistantSettings cfg)
        {
            if (cfg != null && !String.IsNullOrWhiteSpace(cfg.FreefallMusicProviderSpec))
                return cfg.FreefallMusicProviderSpec.Trim();
            return FreefallDesktopRunner.ResolveProviderSpec(cfg);
        }

        public static string ResolveMusicApiBase(AssistantSettings cfg)
        {
            if (cfg != null && !String.IsNullOrWhiteSpace(cfg.FreefallMusicApiBase))
                return cfg.FreefallMusicApiBase.Trim().TrimEnd('/');
            if (cfg != null && !String.IsNullOrWhiteSpace(cfg.VisionApiBase))
                return cfg.VisionApiBase.Trim().TrimEnd('/');
            return "https://api.minimax.cn/v1";
        }

        public static string ResolveMusicAgentScriptPath()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string[] candidates = new[]
            {
                Path.GetFullPath(Path.Combine(baseDir, @"..\freefall\music_agent.py")),
                Path.GetFullPath(Path.Combine(baseDir, @"freefall\music_agent.py"))
            };
            for (int i = 0; i < candidates.Length; i++)
            {
                if (File.Exists(candidates[i]) && !AssistantPaths.IsLinked(candidates[i]))
                    return candidates[i];
            }
            return "";
        }

        public MusicSearchBackendResult ExecuteSearchInWindow(
            MusicSearchRequest request,
            IntPtr hwnd,
            uint pid,
            string processName,
            Func<bool> isActive,
            Func<bool> waitResumeAfterPause)
        {
            FreefallInstallInfo install = FreefallDesktopRunner.DiscoverInstallation(settings);
            if (!install.IsLiveReady)
            {
                return new MusicSearchBackendResult
                {
                    Status = "unavailable",
                    Message = "未检测到本机 Freefall 0.3.2 内置 Python，无法执行窗口隔离视觉搜播。"
                };
            }

            string scriptPath = ResolveMusicAgentScriptPath();
            if (String.IsNullOrEmpty(scriptPath))
            {
                return new MusicSearchBackendResult
                {
                    Status = "unavailable",
                    Message = "缺少相对目录 freefall/music_agent.py，无法启动窗口隔离音乐搜播。"
                };
            }

            string apiKey = store != null ? store.ResolveMusicVisionApiKey() : "";
            if (!request.DryRun && String.IsNullOrWhiteSpace(apiKey))
            {
                return new MusicSearchBackendResult
                {
                    Status = "unavailable",
                    Message = "尚未配置视觉模型 API Key，请先配置后再使用窗口隔离搜播。"
                };
            }

            string workDir = Path.Combine(
                store != null ? store.DataDirectory : SettingsStore.DefaultDataDirectory(),
                "freefall-music-" + Guid.NewGuid().ToString("N"));
            AssistantPaths.RequireWritable(workDir);
            Directory.CreateDirectory(workDir);

            IntPtr job = CreateKillOnCloseJob();
            Process child = null;
            JavaScriptSerializer js = new JavaScriptSerializer();
            BlockingCollection<Dictionary<string, object>> events = new BlockingCollection<Dictionary<string, object>>();

            try
            {
                string provider = ResolveMusicProviderSpec(settings);
                string apiBase = ResolveMusicApiBase(settings);
                int maxTurns = Math.Max(4, Math.Min(12, settings.FreefallMaxTurns <= 0 ? 8 : settings.FreefallMaxTurns));

                StringBuilder args = new StringBuilder();
                args.Append("-I -B -X utf8 ")
                    .Append(FreefallDesktopRunner.QuoteArg(scriptPath))
                    .Append(" --run")
                    .Append(request.DryRun ? " --dry-run" : "")
                    .Append(" --hwnd ").Append(hwnd.ToInt64())
                    .Append(" --pid ").Append(pid)
                    .Append(" --process-name ").Append(FreefallDesktopRunner.QuoteArg(processName ?? ""))
                    .Append(" --app ").Append(FreefallDesktopRunner.QuoteArg(request.TargetApp ?? "QQ 音乐"))
                    .Append(" --query ").Append(FreefallDesktopRunner.QuoteArg(request.SearchQuery ?? ""))
                    .Append(" --mood ").Append(FreefallDesktopRunner.QuoteArg(request.Mood ?? ""))
                    .Append(" --max-turns ").Append(maxTurns)
                    .Append(" --provider ").Append(FreefallDesktopRunner.QuoteArg(provider))
                    .Append(" --base-url ").Append(FreefallDesktopRunner.QuoteArg(apiBase));

                ProcessStartInfo psi = new ProcessStartInfo(install.PythonExe, args.ToString())
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = workDir,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };
                psi.EnvironmentVariables.Clear();
                foreach (string k in new[] { "SystemRoot", "SystemDrive", "WINDIR", "PATHEXT" })
                    psi.EnvironmentVariables[k] = Environment.GetEnvironmentVariable(k) ?? "";
                psi.EnvironmentVariables["PATH"] = Environment.SystemDirectory;
                foreach (string k in new[] { "TEMP", "TMP", "HOME", "USERPROFILE", "LOCALAPPDATA", "APPDATA", "FREEFALL_DATA_DIR", "FREEFALL_RUNS_DIR" })
                    psi.EnvironmentVariables[k] = workDir;
                if (!String.IsNullOrEmpty(apiKey))
                    psi.EnvironmentVariables["FREEFALL_MUSIC_API_KEY"] = apiKey;
                psi.EnvironmentVariables["FREEFALL_MUSIC_API_BASE"] = apiBase;

                Encoding prevIn = null;
                try { prevIn = Console.InputEncoding; Console.InputEncoding = new UTF8Encoding(false); } catch { }
                child = new Process { StartInfo = psi };
                child.OutputDataReceived += delegate (object s, DataReceivedEventArgs e)
                {
                    if (String.IsNullOrWhiteSpace(e.Data)) return;
                    try
                    {
                        Dictionary<string, object> obj = js.Deserialize<Dictionary<string, object>>(e.Data.Trim());
                        if (obj != null) events.TryAdd(obj);
                    }
                    catch { }
                };
                child.ErrorDataReceived += delegate { };
                try
                {
                    child.Start();
                }
                finally
                {
                    if (prevIn != null) { try { Console.InputEncoding = prevIn; } catch { } }
                }

                if (job != IntPtr.Zero) AssignProcessToJobObject(job, child.Handle);
                child.BeginOutputReadLine();
                child.BeginErrorReadLine();

                int stepCount = 0;
                Stopwatch sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 95000)
                {
                    if (!isActive())
                    {
                        SendLine(child, "stop");
                        return new MusicSearchBackendResult { Status = "cancelled", Message = "已取消本次音乐搜播。", ClickCount = stepCount };
                    }

                    Dictionary<string, object> ev;
                    if (!events.TryTake(out ev, 80))
                    {
                        if (child.HasExited) break;
                        continue;
                    }

                    string kind = GetString(ev, "event");
                    if (kind == "step")
                    {
                        stepCount++;
                        continue;
                    }
                    if (kind == "paused")
                    {
                        bool resume = waitResumeAfterPause != null && waitResumeAfterPause();
                        if (!resume || !isActive())
                        {
                            SendLine(child, "stop");
                            return new MusicSearchBackendResult { Status = "cancelled", Message = "用户暂停后已停止音乐搜播。", ClickCount = stepCount };
                        }
                        SendLine(child, "resume");
                        continue;
                    }
                    if (kind == "stopped")
                    {
                        return new MusicSearchBackendResult { Status = "cancelled", Message = "已通过双击 Esc 急停，停止音乐搜播。", ClickCount = stepCount };
                    }
                    if (kind == "result")
                    {
                        return new MusicSearchBackendResult
                        {
                            Status = GetString(ev, "status"),
                            TrackHint = GetString(ev, "track_hint"),
                            Message = GetString(ev, "message"),
                            ClickCount = stepCount
                        };
                    }
                }

                SendLine(child, "stop");
                return new MusicSearchBackendResult
                {
                    Status = "timeout",
                    Message = "窗口隔离音乐搜播超时，已自动停止。",
                    ClickCount = stepCount
                };
            }
            catch (OperationCanceledException)
            {
                return new MusicSearchBackendResult { Status = "cancelled", Message = "已取消本次音乐搜播。" };
            }
            catch (Exception ex)
            {
                return new MusicSearchBackendResult { Status = "error", Message = "窗口隔离音乐搜播异常：" + ex.Message };
            }
            finally
            {
                CloseChild(child);
                if (job != IntPtr.Zero) CloseHandle(job);
                try { if (Directory.Exists(workDir) && !AssistantPaths.IsLinked(workDir)) Directory.Delete(workDir, true); } catch { }
            }
        }

        private static IntPtr CreateKillOnCloseJob()
        {
            IntPtr job = CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero) return IntPtr.Zero;
            byte[] limits = new byte[IntPtr.Size == 8 ? 144 : 112];
            limits[17] = 0x20; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            IntPtr block = Marshal.AllocHGlobal(limits.Length);
            try
            {
                Marshal.Copy(limits, 0, block, limits.Length);
                if (!SetInformationJobObject(job, 9, block, limits.Length))
                {
                    CloseHandle(job);
                    return IntPtr.Zero;
                }
                return job;
            }
            finally { Marshal.FreeHGlobal(block); }
        }

        private static void SendLine(Process child, string line)
        {
            if (child == null) return;
            try
            {
                if (!child.HasExited)
                {
                    byte[] utf8 = new UTF8Encoding(false).GetBytes(line + "\n");
                    child.StandardInput.BaseStream.Write(utf8, 0, utf8.Length);
                    child.StandardInput.BaseStream.Flush();
                }
            }
            catch { }
        }

        private static void CloseChild(Process child)
        {
            if (child == null) return;
            try
            {
                if (!child.HasExited)
                {
                    SendLine(child, "stop");
                    if (!child.WaitForExit(350)) { child.Kill(); child.WaitForExit(800); }
                }
            }
            catch { }
            finally { child.Dispose(); }
        }

        private static string GetString(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null) return Convert.ToString(v);
            return "";
        }

        public void Dispose() { }
    }

    public sealed class ResolvedMusicWindow
    {
        public IntPtr Hwnd { get; set; }
        public uint ProcessId { get; set; }
        public string ProcessName { get; set; }
        public bool Ambiguous { get; set; }

        public ResolvedMusicWindow()
        {
            Hwnd = IntPtr.Zero;
            ProcessName = "";
        }
    }

    /// <summary>
    /// 8.8 智能音乐搜播总控：
    /// 1. 由 8.4 AppLauncher 先打开并置前目标音乐软件（绝不让视觉模型在桌面盲找或碰 Lume）；
    /// 2. 独占 ActionLease + 右下角停止卡（移动鼠标暂停，双击 Esc 急停）；
    /// 3. 调用窗口隔离视觉搜播后端（严禁越界点击，遇 VIP/付费/登录弹窗 0 点击硬停止）；
    /// 4. 独立通过 SMTC 回读当前播放状态与曲目，核验真正开播后才用匹配心情的动态语气报成功！
    /// </summary>
    public sealed class MusicSearchCoordinator : IDisposable
    {
        private readonly AssistantSettings settings;
        private readonly AppLauncher launcher;
        private readonly IMusicSearchBackend backend;
        private readonly Func<string, ResolvedMusicWindow> windowResolver;
        private readonly int smtcPollAttempts;
        private readonly int smtcPollDelayMs;
        private int cancelVersion;
        private volatile bool disposed;

        public MusicSearchCoordinator(
            SettingsStore store,
            AssistantSettings settings,
            AppLauncher launcher)
            : this(settings, launcher, new FreefallMusicSearchBackend(store, settings), null, 10, 350)
        {
        }

        internal MusicSearchCoordinator(
            AssistantSettings settings,
            AppLauncher launcher,
            IMusicSearchBackend backend,
            Func<string, ResolvedMusicWindow> windowResolver,
            int smtcPollAttempts,
            int smtcPollDelayMs)
        {
            this.settings = settings ?? new AssistantSettings();
            this.launcher = launcher;
            this.backend = backend;
            this.windowResolver = windowResolver ?? ResolveRealMusicWindow;
            this.smtcPollAttempts = Math.Max(1, smtcPollAttempts);
            this.smtcPollDelayMs = Math.Max(0, smtcPollDelayMs);
        }

        public void CancelActive()
        {
            Interlocked.Increment(ref cancelVersion);
        }

        public static string InferMusicEmotion(string queryOrMood)
        {
            string s = (queryOrMood ?? "").Trim();
            if (Regex.IsMatch(s, @"伤感|难过|悲伤|治愈|安静|轻柔|睡前|助眠|舒缓|纯音乐|雨天|思念|emo|孤独|失恋", RegexOptions.IgnoreCase))
                return "gentle";
            if (Regex.IsMatch(s, @"轻快|开心|快乐|燃|摇滚|动感|节奏|提神|健身|跑步|派对|电音|亢奋|励志"))
                return "happy";
            return "calm";
        }

        public static string BuildSearchQueryFromMood(string moodOrQuery)
        {
            string s = (moodOrQuery ?? "").Trim().Trim('。', '！', '!', '？', '?', ' ');
            s = Regex.Replace(s, @"^(?:请|帮我|麻烦|今天|现在|我|想听一点|想听一些|想听一首|想听点|想听些|想听个|想听|来一点|来一些|来一首|来点|来首|放一点|放一些|放一首|放点|放些|放首|播一首|播首|搜一首|搜首|找一首|点一首|听一点|听一些|听一首|听点|听些|听首|一点|一些|点|些)+", "").Trim();
            s = Regex.Replace(s, @"(?:的歌|的音乐|歌曲|吧|呀|啊)$", "").Trim();
            return String.IsNullOrWhiteSpace(s) ? (moodOrQuery ?? "").Trim() : s;
        }

        public MusicSearchOutcome Execute(
            MusicSearchRequest request,
            IIslandControlClient island,
            bool? micOwned,
            Action<string> speak,
            Func<bool> isSessionLocked)
        {
            int myVersion = Volatile.Read(ref cancelVersion);
            MusicSearchOutcome outcome = new MusicSearchOutcome
            {
                TargetApp = request != null ? request.TargetApp : "",
                Emotion = request != null && !String.IsNullOrWhiteSpace(request.ReplyEmotion)
                    ? request.ReplyEmotion
                    : InferMusicEmotion(request != null ? (request.Mood + " " + request.SearchQuery) : "")
            };

            if (disposed || request == null || String.IsNullOrWhiteSpace(request.SearchQuery))
            {
                outcome.Status = "invalid";
                outcome.Summary = "缺少要搜索的歌曲名或风格关键词。";
                return outcome;
            }

            if (AssistantPaths.RestrictedName(request.TargetApp))
            {
                outcome.Status = "blocked_target";
                outcome.Emotion = "serious";
                outcome.Summary = "安全拦截：拒绝在受保护进程上执行音乐搜播。";
                return outcome;
            }

            string forbidden;
            if (HighRiskActionGuard.IsForbiddenText(request.RawCommand + " " + request.SearchQuery, out forbidden))
            {
                outcome.Status = "blocked_forbidden";
                outcome.Emotion = "serious";
                outcome.Summary = "安全拦截：" + forbidden;
                return outcome;
            }

            if (!settings.EnableL2ActionAgent)
            {
                outcome.Status = "disabled";
                outcome.Summary = "跨软件代操作当前已关闭，已为你保留已打开的 " + request.TargetApp + "，请手动点播。";
                return outcome;
            }

            if (island == null)
            {
                outcome.Status = "no_stop_card";
                outcome.Summary = "缺少可用停止卡，拒绝启动窗口隔离音乐搜播。";
                return outcome;
            }

            using (ActionLease lease = ActionLease.TryAcquire())
            {
                if (lease == null)
                {
                    outcome.Status = "busy";
                    outcome.Summary = "已有代操作或待确认任务正在进行，请先结束后再试。";
                    return outcome;
                }

                // 1. 记录操作前 SMTC 媒体快照（用于播放后独立核验，绝不把原先已在播的旧歌误判成点歌成功）
                MediaStateInfo beforeMedia = ReadMediaQuiet(island);

                // 2. 通过 8.4 AppLauncher 先打开并置前目标音乐软件，绝不让视觉模型在桌面盲找
                ResolvedMusicWindow targetWin = windowResolver(request.TargetApp);
                if ((targetWin == null || targetWin.Hwnd == IntPtr.Zero) && launcher != null)
                {
                    AppLaunchResult launched = launcher.LaunchByQuery("打开 " + request.TargetApp, false, null);
                    if (launched.Success)
                    {
                        for (int i = 0; i < 8; i++)
                        {
                            if (myVersion != Volatile.Read(ref cancelVersion) || (isSessionLocked != null && isSessionLocked()))
                                break;
                            Thread.Sleep(300);
                            targetWin = windowResolver(request.TargetApp);
                            if (targetWin != null && targetWin.Hwnd != IntPtr.Zero) break;
                        }
                    }
                }

                if (targetWin != null && targetWin.Ambiguous)
                {
                    outcome.Status = "ambiguous_window";
                    outcome.Summary = "检测到多个「" + request.TargetApp + "」主窗口，请先只保留一个播放器窗口后再试。";
                    return outcome;
                }

                if (targetWin == null || targetWin.Hwnd == IntPtr.Zero)
                {
                    outcome.Status = "window_missing";
                    outcome.Summary = "未获取到「" + request.TargetApp + "」可见主窗口，已停止视觉搜播（不会在桌面盲找图标）。";
                    return outcome;
                }

                if (AssistantPaths.RestrictedName(targetWin.ProcessName))
                {
                    outcome.Status = "blocked_target";
                    outcome.Emotion = "serious";
                    outcome.Summary = "安全拦截：目标窗口进程受保护，拒绝视觉搜播。";
                    return outcome;
                }

                string stopCardId = "music_stop_" + Guid.NewGuid().ToString("N");
                if (!ShowStopOrPauseCard(island, micOwned, stopCardId, request, false))
                {
                    outcome.Status = "no_stop_card";
                    outcome.Summary = "无法显示停止卡，已拒绝启动音乐搜播。";
                    return outcome;
                }

                Func<bool> isActive = delegate
                {
                    if (disposed || myVersion != Volatile.Read(ref cancelVersion) || !settings.EnableL2ActionAgent)
                        return false;
                    if (isSessionLocked != null && isSessionLocked()) return false;
                    return ReadCardStatus(island, stopCardId) == "pending";
                };

                Func<bool> waitResumeAfterPause = delegate
                {
                    ActionLease.EndCard(island, stopCardId);
                    string pauseId = "music_pause_" + Guid.NewGuid().ToString("N");
                    if (!ShowStopOrPauseCard(island, micOwned, pauseId, request, true))
                        return false;
                    try
                    {
                        Stopwatch pauseWait = Stopwatch.StartNew();
                        while (pauseWait.ElapsedMilliseconds < 45000)
                        {
                            if (disposed || myVersion != Volatile.Read(ref cancelVersion) ||
                                (isSessionLocked != null && isSessionLocked()))
                                return false;
                            string st = ReadCardStatus(island, pauseId);
                            if (st == "resume")
                            {
                                ActionLease.EndCard(island, pauseId);
                                stopCardId = "music_stop_" + Guid.NewGuid().ToString("N");
                                return ShowStopOrPauseCard(island, micOwned, stopCardId, request, false);
                            }
                            if (st != "pending") return false;
                            Thread.Sleep(40);
                        }
                        return false;
                    }
                    finally
                    {
                        ActionLease.EndCard(island, pauseId);
                    }
                };

                try
                {
                    if (speak != null && isActive())
                    {
                        try { speak("正在 " + request.TargetApp + " 窗口里帮你找「" + request.SearchQuery + "」，动鼠标会暂停，双击退出键可急停。"); }
                        catch { }
                    }

                    MusicSearchBackendResult run = backend.ExecuteSearchInWindow(
                        request,
                        targetWin.Hwnd,
                        targetWin.ProcessId,
                        targetWin.ProcessName,
                        isActive,
                        waitResumeAfterPause);

                    outcome.Status = run.Status;
                    if (run.Status == "dry_run_ok")
                    {
                        outcome.Success = true;
                        outcome.Summary = run.Message;
                        return outcome;
                    }
                    if (run.Status == "cancelled")
                    {
                        outcome.Cancelled = true;
                        outcome.Summary = String.IsNullOrWhiteSpace(run.Message) ? "已停止本次音乐搜播。" : run.Message;
                        return outcome;
                    }
                    if (run.Status == "blocked_paywall" || run.Status == "blocked_login" ||
                        run.Status == "outside" || run.Status == "occluded" || run.Status == "gate_blocked")
                    {
                        outcome.Emotion = "serious";
                        outcome.Summary = run.Message;
                        return outcome;
                    }
                    if (run.Status != "done" && run.Status != "max_turns")
                    {
                        outcome.Summary = String.IsNullOrWhiteSpace(run.Message) ? "窗口隔离搜播未完成，请手动点播。" : run.Message;
                        return outcome;
                    }

                    // 4. 独立 SMTC 播放态核验（未确认真正开播绝不谎报成功！）
                    MediaStateInfo afterMedia;
                    bool verified = VerifyPlaybackViaSmtc(island, beforeMedia, run.TrackHint, isActive, out afterMedia);
                    outcome.VerifiedBySmtc = verified;
                    if (!verified)
                    {
                        outcome.Success = false;
                        outcome.Status = "smtc_unverified";
                        outcome.Summary = "已完成 " + request.TargetApp + " 界面搜索操作，但系统媒体控制（SMTC）未检测到新曲目开始播放，请检查窗口或手动点击播放。";
                        return outcome;
                    }

                    outcome.Success = true;
                    outcome.Status = "verified_playing";
                    outcome.PlayingTitle = afterMedia != null ? afterMedia.Title : "";
                    outcome.PlayingArtist = afterMedia != null ? afterMedia.Artist : "";
                    outcome.Summary = BuildMoodVerifiedReply(request, afterMedia, settings.Persona);
                    return outcome;
                }
                finally
                {
                    ActionLease.EndCard(island, stopCardId);
                }
            }
        }

        internal static bool VerifyPlaybackChangedOrStarted(MediaStateInfo before, MediaStateInfo after, string trackHint)
        {
            if (after == null || !after.HasSession || !after.IsPlaying || String.IsNullOrWhiteSpace(after.Title))
                return false;

            // 若操作前未播放，现在变为正在播放且有曲目名 -> 核验通过
            if (before == null || !before.HasSession || !before.IsPlaying)
                return true;

            // 若操作前已在播放，必须曲目名或歌手确实变化（防止把原歌继续播放误报成点歌成功）
            bool trackChanged = !String.Equals(before.Title, after.Title, StringComparison.OrdinalIgnoreCase) ||
                                !String.Equals(before.Artist, after.Artist, StringComparison.OrdinalIgnoreCase);
            if (trackChanged) return true;

            // 特殊情况：用户点的恰好就是当前曲目，仅当 trackHint 明确匹配当前标题时放行
            if (!String.IsNullOrWhiteSpace(trackHint) &&
                after.Title.IndexOf(trackHint.Trim(), StringComparison.OrdinalIgnoreCase) >= 0)
                return true;

            return false;
        }

        private bool VerifyPlaybackViaSmtc(
            IIslandControlClient island,
            MediaStateInfo before,
            string trackHint,
            Func<bool> isActive,
            out MediaStateInfo verifiedState)
        {
            verifiedState = null;
            for (int i = 0; i < smtcPollAttempts; i++)
            {
                if (!isActive()) return false;
                MediaStateInfo cur = ReadMediaQuiet(island);
                if (VerifyPlaybackChangedOrStarted(before, cur, trackHint))
                {
                    verifiedState = cur;
                    return true;
                }
                if (smtcPollDelayMs > 0 && i + 1 < smtcPollAttempts)
                    Thread.Sleep(smtcPollDelayMs);
            }
            return false;
        }

        private static MediaStateInfo ReadMediaQuiet(IIslandControlClient island)
        {
            try
            {
                MediaStateInfo m;
                IslandPipeResponse r = island.MediaGetState(out m);
                if (r != null && r.Ok && m != null) return m;
            }
            catch { }
            return null;
        }

        private static string BuildMoodVerifiedReply(MusicSearchRequest req, MediaStateInfo media, string persona)
        {
            string title = media != null ? (media.Title ?? "").Trim() : "";
            string artist = media != null && !String.IsNullOrWhiteSpace(media.Artist) ? ("（" + media.Artist.Trim() + "）") : "";
            string mood = String.IsNullOrWhiteSpace(req.Mood) ? req.SearchQuery : req.Mood;
            string emo = InferMusicEmotion(mood);
            bool butler = String.Equals(persona, "butler", StringComparison.OrdinalIgnoreCase);

            if (emo == "gentle")
            {
                return butler
                    ? String.Format("已为您在 {0} 播放《{1}》{2}，贴合您想听的「{3}」氛围。", req.TargetApp, title, artist, mood)
                    : String.Format("已经放上《{0}》{1}了，旋律挺合你现在想听的「{2}」感觉，先慢慢听会儿。", title, artist, mood);
            }
            if (emo == "happy")
            {
                return butler
                    ? String.Format("已在 {0} 为您播放《{1}》{2}，节奏轻快，适合「{3}」。", req.TargetApp, title, artist, mood)
                    : String.Format("给你挑了首《{0}》{1}，节奏刚好合「{2}」的调子，听着提提神。", title, artist, mood);
            }
            return String.Format("已在 {0} 为你播放《{1}》{2}（已通过系统媒体核验）。", req.TargetApp, title, artist);
        }

        private static bool ShowStopOrPauseCard(
            IIslandControlClient island,
            bool? micOwned,
            string id,
            MusicSearchRequest req,
            bool paused)
        {
            List<AssistantCardAction> actions = new List<AssistantCardAction>();
            if (paused)
                actions.Add(new AssistantCardAction { Id = "resume", Label = "继续", IsPrimary = true });
            actions.Add(new AssistantCardAction { Id = "stop", Label = "停止" });

            IslandPipeResponse r = island.SetAssistantState(
                "executing",
                paused ? "已暂停 · 音乐搜播" : ("窗口隔离搜播 · " + req.TargetApp),
                paused ? ("移动鼠标已暂停在「" + req.SearchQuery + "」，点击继续或停止。") : ("正在搜索播放「" + req.SearchQuery + "」（仅限播放器窗口，遇 VIP/登录即停）"),
                "移动鼠标暂停 · 连按两次 Esc 停止",
                0,
                0,
                micOwned,
                id,
                actions,
                false);
            return r != null && r.Ok;
        }

        private static string ReadCardStatus(IIslandControlClient island, string id)
        {
            ConfirmResultInfo info;
            IslandPipeResponse resp = island.GetConfirmResult(id, out info);
            if (resp == null || !resp.Ok || info == null || info.ConfirmId != id) return "invalid";
            return info.Status == "confirmed" && info.ActionId != "pending" ? info.ActionId : info.Status;
        }

        private ResolvedMusicWindow ResolveRealMusicWindow(string targetApp)
        {
            ResolvedMusicWindow res = new ResolvedMusicWindow();
            string[] procNames = ResolveMusicProcessNames(targetApp);
            bool ambiguous;
            List<WindowCandidate> valid;
            IntPtr hwnd = WindowActivator.FindExistingMainWindow(procNames, out ambiguous, out valid);
            res.Ambiguous = ambiguous;
            if (ambiguous || hwnd == IntPtr.Zero) return res;

            WindowActivator.ForceActivateWindow(hwnd);
            Thread.Sleep(200);
            res.Hwnd = hwnd;
            if (valid != null)
            {
                for (int i = 0; i < valid.Count; i++)
                {
                    if (valid[i].Hwnd == hwnd)
                    {
                        res.ProcessId = valid[i].ProcessId;
                        res.ProcessName = valid[i].ProcessName;
                        break;
                    }
                }
            }
            return res;
        }

        internal static string[] ResolveMusicProcessNames(string targetApp)
        {
            string s = (targetApp ?? "").ToLowerInvariant();
            if (s.Contains("qq") && (s.Contains("音乐") || s.Contains("music"))) return new[] { "QQMusic" };
            if (s.Contains("网易云") || s.Contains("cloudmusic")) return new[] { "cloudmusic" };
            if (s.Contains("酷狗") || s.Contains("kugou")) return new[] { "KuGou" };
            if (s.Contains("酷我") || s.Contains("kuwo")) return new[] { "kwmusic" };
            if (s.Contains("汽水")) return new[] { "SodaMusic", "QishuiMusic" };
            if (s.Contains("spotify")) return new[] { "Spotify" };
            return new[] { (targetApp ?? "").Replace(" ", "") };
        }

        public void Dispose()
        {
            disposed = true;
            CancelActive();
            if (backend != null) backend.Dispose();
        }
    }
}
