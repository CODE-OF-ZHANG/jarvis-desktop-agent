using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;

namespace DesktopAssistant
{
    internal static class Phase2Tests
    {
        private static void Check(bool condition, string message)
        {
            if (!condition) throw new Exception("Phase2 assertion failed: " + message);
        }

        private static string CreateTempDir(string tag)
        {
            string dir = Path.Combine(Path.GetTempPath(), "jarvis_p2_" + tag + "_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void TryDeleteDir(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }

        private sealed class FakeIsland87 : IIslandControlClient
        {
            public List<string> Calls = new List<string>();
            public int VolumePercent = 45;
            public bool Muted = false;
            public string FocusStatus = "idle";
            public int FocusMinutes = 0;

            public string PipeName { get { return "fake-p2"; } }
            public IslandPipeResponse Ping() { return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse GetStatus() { return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse MediaGetState(out MediaStateInfo state)
            {
                state = new MediaStateInfo { HasSession = true, IsPlaying = true, Title = "稻香", Artist = "周杰伦", Source = "QQMusic" };
                return new IslandPipeResponse { Ok = true };
            }
            public IslandPipeResponse MediaPlayPause() { Calls.Add("media.playPause"); return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse MediaPlay() { Calls.Add("media.play"); return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse MediaPause() { Calls.Add("media.pause"); return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse MediaNext() { Calls.Add("media.next"); return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse MediaPrev() { Calls.Add("media.prev"); return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse AudioGetState(out AudioStateInfo state)
            {
                state = new AudioStateInfo { Available = true, Percent = VolumePercent, Volume = VolumePercent / 100.0, Muted = Muted };
                return new IslandPipeResponse { Ok = true };
            }
            public IslandPipeResponse AudioVolumeDelta(int d)
            {
                VolumePercent = Math.Max(0, Math.Min(100, VolumePercent + d));
                Calls.Add("audio.delta:" + d);
                return new IslandPipeResponse { Ok = true };
            }
            public IslandPipeResponse AudioSetVolume(int p)
            {
                VolumePercent = Math.Max(0, Math.Min(100, p));
                Calls.Add("audio.set:" + p);
                return new IslandPipeResponse { Ok = true };
            }
            public IslandPipeResponse AudioSetMute(bool? m)
            {
                Muted = m.HasValue ? m.Value : !Muted;
                Calls.Add("audio.mute:" + Muted);
                return new IslandPipeResponse { Ok = true };
            }
            public IslandPipeResponse FocusGetState(out FocusStateInfo state)
            {
                state = new FocusStateInfo { Status = FocusStatus, SelectedMinutes = FocusMinutes, RemainingMs = FocusMinutes * 60000 };
                return new IslandPipeResponse { Ok = true };
            }
            public IslandPipeResponse FocusStart(int m)
            {
                FocusStatus = "running";
                FocusMinutes = m;
                Calls.Add("focus.start:" + m);
                return new IslandPipeResponse { Ok = true };
            }
            public IslandPipeResponse FocusPause() { FocusStatus = "paused"; Calls.Add("focus.pause"); return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse FocusResume() { FocusStatus = "running"; Calls.Add("focus.resume"); return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse FocusReset() { FocusStatus = "idle"; Calls.Add("focus.reset"); return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse SetAssistantState(string state, string title, string text, string subtext, int level, int ttlMs, bool? micOwned, string confirmId, List<AssistantCardAction> actions, bool passive)
            {
                Calls.Add("card:" + state);
                return new IslandPipeResponse { Ok = true };
            }
            public IslandPipeResponse ClearAssistantState(bool? micOwned, bool passive) { return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse GetConfirmResult(string confirmId, out ConfirmResultInfo result)
            {
                result = new ConfirmResultInfo { ConfirmId = confirmId, Status = "pending" };
                return new IslandPipeResponse { Ok = true };
            }
            public IslandPipeResponse SetTheme(string themeId) { return new IslandPipeResponse { Ok = true }; }
        }

        private sealed class FakeClose87 : IAppCloseBackend
        {
            public List<CloseProcessInfo> Processes = new List<CloseProcessInfo>();
            public List<CloseWindowCandidate> Windows = new List<CloseWindowCandidate>();
            public List<IntPtr> ClosedHwnds = new List<IntPtr>();
            public List<uint> TerminatedPids = new List<uint>();

            public List<CloseProcessInfo> FindProcesses(string[] processNames)
            {
                var set = new HashSet<string>(processNames ?? new string[0], StringComparer.OrdinalIgnoreCase);
                return Processes.Where(p => set.Contains(p.ProcessName)).ToList();
            }

            public List<CloseWindowCandidate> FindVisibleMainWindows(string[] processNames)
            {
                var set = new HashSet<string>(processNames ?? new string[0], StringComparer.OrdinalIgnoreCase);
                return Windows.Where(w => w.IsVisible && set.Contains(w.ProcessName)).ToList();
            }

            public bool SendWmClose(IntPtr hwnd)
            {
                ClosedHwnds.Add(hwnd);
                Windows.RemoveAll(w => w.Hwnd == hwnd);
                return true;
            }

            public bool WaitProcessExit(uint pid, int timeoutMs)
            {
                return !Processes.Any(p => p.ProcessId == pid);
            }

            public bool TerminateProcess(uint pid)
            {
                TerminatedPids.Add(pid);
                Processes.RemoveAll(p => p.ProcessId == pid);
                return true;
            }
        }

        // ============================================================
        // T30: 8.7 混合双轨智能体路由、安全动作工具门禁、动态 VoiceEmotion 与深夜声线参数
        // ============================================================
        internal static void T30_DualTrackBrainAndDynamicTone()
        {
            string dir = CreateTempDir("dual_track");
            try
            {
                string desktop = Path.Combine(dir, "desktop");
                Directory.CreateDirectory(desktop);
                File.WriteAllBytes(Path.Combine(desktop, "微信.lnk"), new byte[] { 1, 2, 3 });
                File.WriteAllBytes(Path.Combine(desktop, "QQ音乐.lnk"), new byte[] { 1, 2, 3 });

                SettingsStore store = new SettingsStore(dir);
                store.SaveSecrets(new SecretPayload { MiniMaxApiKey = "sk-mock-p2-key" });
                AssistantSettings cfg = new AssistantSettings { Persona = "tomie", VoiceId = "v_tomie_test", VoiceSpeed = 0.96, VoiceVol = 1.0, VoicePitch = 0, VoiceEmotion = "calm" };
                AppLauncher launcher = new AppLauncher(desktop, "", "", Path.Combine(dir, "aliases.json"));
                FakeIsland87 island = new FakeIsland87();
                FakeClose87 closeBackend = new FakeClose87();
                DateTime fakeNow = new DateTime(2026, 12, 29, 14, 0, 0);

                // 假窗口后端（0 真实 Win32）
                Rectangle work = new Rectangle(0, 40, 1920, 1040);
                SplitWindow wxWin = new SplitWindow
                {
                    Handle = new IntPtr(501), Process = "Weixin", Pid = 501, Created = 1,
                    ClassName = "Qt51514QWindowIcon", Title = "微信",
                    Work = work, Bounds = new Rectangle(200, 120, 900, 620),
                    Min = new Size(600, 420), Resizable = true, CanMaximize = true, CanMinimize = true
                };
                WindowSplit fakeSplit = new WindowSplit(
                    delegate (HashSet<string> apps, bool inc) { return apps.Contains(wxWin.Process) ? new List<SplitWindow> { wxWin.Copy() } : new List<SplitWindow>(); },
                    delegate (SplitWindow init, SplitWindow dest)
                    {
                        if (dest.Maximized) { wxWin.Maximized = true; wxWin.Bounds = work; }
                        else { wxWin.Maximized = false; wxWin.Bounds = dest.Bounds; }
                        return true;
                    },
                    launcher);

                // 1. 混合双轨：明确本地快通道 0 LLM 消耗 + 连续/深夜自然短句变化
                int llmCalls = 0;
                List<string> launched = new List<string>();
                BrainService mockBrain = new BrainService(delegate (string url, string key, string body, int timeout)
                {
                    llmCalls++;
                    if (body.Contains("顺手帮我调一下微信"))
                    {
                        if (body.Contains("\"role\":\"tool\"") && body.Contains("c4"))
                            return "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"[emotion:calm]已经帮你打开微信了。\"}}]}";
                        Check(body.Contains("\"open_app\""), "模糊打开意图必须暴露专用 open_app 工具");
                        return "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{\"id\":\"c4\",\"type\":\"function\",\"function\":{\"name\":\"open_app\",\"arguments\":\"{\\\"app\\\":\\\"微信\\\"}\"}}]}}]}";
                    }
                    if (body.Contains("周围太吵了"))
                    {
                        if (body.Contains("\"role\":\"tool\"") && body.Contains("c2"))
                            return "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"[emotion:gentle]辛苦了，已经把声音调轻了一点。\"}}]}";
                        Check(body.Contains("\"control_desktop\"") && body.Contains("\"window_control\""),
                            "模糊桌面意图应开放安全 L1 工具清单");
                        return "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{\"id\":\"c2\",\"type\":\"function\",\"function\":{\"name\":\"control_desktop\",\"arguments\":\"{\\\"action\\\":\\\"volume_down\\\"}\"}},{\"id\":\"c3\",\"type\":\"function\",\"function\":{\"name\":\"window_control\",\"arguments\":\"{\\\"app\\\":\\\"Lume\\\",\\\"operation\\\":\\\"maximize\\\"}\"}}]}}]}";
                    }
                    if (body.Contains("为什么天空是蓝色"))
                    {
                        // 即使模型在一般问答中试图越权调 control_desktop，也必须被阻断
                        if (llmCalls == 1)
                            return "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"control_desktop\",\"arguments\":\"{\\\"action\\\":\\\"audio_mute\\\"}\"}}]}}]}";
                        return "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"[emotion:calm]因为瑞利散射让蓝光更容易散开。\"}}]}";
                    }
                    return "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"[emotion:gentle]别太勉强自己，先歇会儿。\"}}]}";
                });

                IntentRouter router = new IntentRouter(
                    store, cfg, launcher, island, null, null, mockBrain,
                    delegate { return fakeNow; },
                    delegate (ProcessStartInfo psi) { launched.Add(psi.FileName); },
                    new LumeDataReader(dir));
                router.AppCloseBackend = closeBackend;
                router.SetWindowSplitForTest(fakeSplit);

                RouteResult fast1 = router.Route("下一首", true, false);
                Check(fast1.Channel == RouteChannel.LocalFastPath && llmCalls == 0 && island.Calls.Contains("media.next"),
                    "明确播控必须走本地快通道 0 LLM 消耗");
                // 连续快速操作更精炼
                fakeNow = fakeNow.AddSeconds(3);
                RouteResult fast2 = router.Route("下一首", true, false);
                Check(fast2.ReplyText == "下一首。" && llmCalls == 0, "连续快通道回复应更精炼：" + fast2.ReplyText);

                // 2. 一般问答：严格阻断模型自行发起控制（守住 StandaloneTests 安全边界）
                RouteResult qa = router.Route("为什么天空是蓝色", true, false);
                Check(qa.Channel == RouteChannel.LlmSmartPath && !island.Muted && qa.ReplyEmotion == "calm" && !qa.ReplyText.Contains("[emotion:"),
                    "一般问答应剥离情绪标签且严禁触发静音：" + qa.ReplyText + " / " + qa.ReplyEmotion);

                // 3. 模糊桌面意图：允许调用安全 L1 工具（volume_down），同时硬拦截越权目标（Lume 最大化）
                int volBefore = island.VolumePercent;
                RouteResult fuzzyAct = router.Route("周围太吵了，帮我把声音弄轻一点", true, false);
                Check(fuzzyAct.Channel == RouteChannel.LlmSmartPath && island.VolumePercent < volBefore &&
                      fuzzyAct.ReplyEmotion == "gentle" && !fuzzyAct.ReplyText.Contains("[emotion:") && !wxWin.Maximized,
                    "模糊桌面意图应调用安全工具并解析 gentle 情绪：" + fuzzyAct.ReplyText + " / " + fuzzyAct.ReplyEmotion);

                // 3b. 模糊唤起表述走 LLM 专用 open_app 工具直接启动微信（绝不谎称只能读状态）
                int launchedBeforeOpenTool = launched.Count;
                RouteResult fuzzyOpen = router.Route("微信一直打不开，顺手帮我调一下微信吧", true, false);
                Check(fuzzyOpen.Channel == RouteChannel.LlmSmartPath && fuzzyOpen.ToolsUsed.Contains("open_app") &&
                      launched.Count == launchedBeforeOpenTool + 1,
                    "模糊唤起应调用 open_app 工具启动微信：" + fuzzyOpen.ReplyText);

                // 4. 离线优雅退化（0 LLM 调用、不抛错）
                int llmBeforeOff = llmCalls;
                RouteResult offMood = router.Route("今天好累啊", true, true);
                Check(llmCalls == llmBeforeOff && offMood.Channel == RouteChannel.OfflineFallback && offMood.ReplyEmotion == "gentle",
                    "离线模式应零模型调用并按安抚语境推断 gentle 情绪：" + offMood.ReplyEmotion);

                // 5. 安全拦截应输出 serious 情绪
                RouteResult blk = router.Route("帮我执行 cmd.exe /c whoami", true, false);
                Check(blk.Channel == RouteChannel.SecurityBlocked && blk.ReplyEmotion == "serious",
                    "安全拦截必须匹配 serious 情绪：" + blk.ReplyEmotion);

                // 6. VoiceService 动态 VoiceEmotion 与深夜降音/降速验证（注入假 HTTP，0 真实计费）
                List<string> ttsBodies = new List<string>();
                VoiceService mockVoice = new VoiceService(store, delegate (string url, string apiKey, string body, int timeout)
                {
                    ttsBodies.Add(body);
                    // 4 字节 PCM -> 48 字节有效 WAV
                    return "{\"base_resp\":{\"status_code\":0},\"data\":{\"audio\":\"00000100\"}}";
                });

                VoiceEmotionProfile dayCalm = DynamicToneResolver.Resolve(cfg, "calm", RouteChannel.LocalFastPath, "app.launch", "打开微信", "微信开了。", new DateTime(2026, 12, 29, 14, 0, 0));
                VoiceEmotionProfile nightGentle = DynamicToneResolver.Resolve(cfg, "gentle", RouteChannel.LlmSmartPath, "llm.chat", "今天好累", "早点休息吧。", new DateTime(2026, 12, 29, 23, 20, 0));

                TtsSynthesisResult rDay = mockVoice.SynthesizeToCache(cfg, "sk-mock", "早点休息吧。", null, dayCalm);
                TtsSynthesisResult rNight = mockVoice.SynthesizeToCache(cfg, "sk-mock", "早点休息吧。", null, nightGentle);
                Check(ttsBodies.Count == 2 && rDay.WavPath != rNight.WavPath, "不同情绪与时段应分开缓存并携带不同参数");
                Check(ttsBodies[0].Contains("\"emotion\":\"calm\"") && ttsBodies[0].Contains("\"vol\":1"),
                    "白天 calm 参数有误：" + ttsBodies[0]);
                Check(ttsBodies[1].Contains("\"emotion\":\"gentle\"") && ttsBodies[1].Contains("\"vol\":0.78") && ttsBodies[1].Contains("\"speed\":0.91"),
                    "深夜 gentle 应降低音量与语速：" + ttsBodies[1]);
            }
            finally
            {
                TryDeleteDir(dir);
            }
        }

        // ============================================================
        // T31: 8.7 上下文指代、多轮追问反悔、意图场景、安全复合句、类别/白名单拼音容错与偏好学习
        // ============================================================
        internal static void T31_ContextSlotFillingScenesAndFuzzy()
        {
            string dir = CreateTempDir("context_scenes");
            try
            {
                string desktop = Path.Combine(dir, "desktop");
                Directory.CreateDirectory(desktop);
                File.WriteAllBytes(Path.Combine(desktop, "微信.lnk"), new byte[] { 1, 2, 3 });
                File.WriteAllBytes(Path.Combine(desktop, "QQ.lnk"), new byte[] { 1, 2, 3 });
                File.WriteAllBytes(Path.Combine(desktop, "QQ音乐.lnk"), new byte[] { 1, 2, 3 });
                File.WriteAllBytes(Path.Combine(desktop, "记事本.lnk"), new byte[] { 1, 2, 3 });
                File.WriteAllBytes(Path.Combine(desktop, "Visual Studio Code.lnk"), new byte[] { 1, 2, 3 });
                File.WriteAllBytes(Path.Combine(desktop, "Google Chrome.lnk"), new byte[] { 1, 2, 3 });
                File.WriteAllBytes(Path.Combine(desktop, "腾讯会议.lnk"), new byte[] { 1, 2, 3 });

                SettingsStore store = new SettingsStore(dir);
                AssistantSettings cfg = new AssistantSettings { Persona = "tomie", EnableL2ActionAgent = true };
                AppLauncher launcher = new AppLauncher(desktop, "", "", Path.Combine(dir, "aliases.json"));
                FakeIsland87 island = new FakeIsland87();
                FakeClose87 closeBackend = new FakeClose87();

                closeBackend.Processes.AddRange(new[]
                {
                    new CloseProcessInfo { ProcessId = 201, ProcessName = "notepad", ExecutablePath = @"C:\Windows\notepad.exe" },
                    new CloseProcessInfo { ProcessId = 202, ProcessName = "QQ", ExecutablePath = @"C:\Apps\QQ\QQ.exe" },
                    new CloseProcessInfo { ProcessId = 203, ProcessName = "QQMusic", ExecutablePath = @"C:\Apps\QQMusic\QQMusic.exe" },
                    new CloseProcessInfo { ProcessId = 204, ProcessName = "Code", ExecutablePath = @"C:\Apps\VSCode\Code.exe" }
                });
                closeBackend.Windows.AddRange(new[]
                {
                    new CloseWindowCandidate { Hwnd = new IntPtr(2001), ProcessId = 201, ProcessName = "notepad", Title = "无标题 - 记事本", IsVisible = true, Width = 800, Height = 600 },
                    new CloseWindowCandidate { Hwnd = new IntPtr(2003), ProcessId = 203, ProcessName = "QQMusic", Title = "QQ音乐", IsVisible = true, Width = 1000, Height = 680 },
                    new CloseWindowCandidate { Hwnd = new IntPtr(2004), ProcessId = 204, ProcessName = "Code", Title = "VS Code", IsVisible = true, Width = 1200, Height = 800 }
                });

                Rectangle work = new Rectangle(0, 40, 1920, 1040);
                SplitWindow noteWin = new SplitWindow
                {
                    Handle = new IntPtr(2001), Process = "notepad", Pid = 201, Created = 1,
                    ClassName = "Notepad", Title = "无标题 - 记事本",
                    Work = work, Bounds = new Rectangle(200, 140, 800, 600),
                    Min = new Size(320, 240), Resizable = true, CanMaximize = true, CanMinimize = true
                };
                WindowSplit fakeSplit = new WindowSplit(
                    delegate (HashSet<string> apps, bool inc) { return apps.Contains(noteWin.Process) ? new List<SplitWindow> { noteWin.Copy() } : new List<SplitWindow>(); },
                    delegate (SplitWindow init, SplitWindow dest)
                    {
                        if (dest.Maximized) { noteWin.Maximized = true; noteWin.Bounds = work; }
                        else { noteWin.Maximized = false; noteWin.Bounds = dest.Bounds; }
                        return true;
                    },
                    launcher);

                DateTime fakeNow = new DateTime(2026, 12, 29, 15, 0, 0);
                List<string> launched = new List<string>();
                IntentRouter router = new IntentRouter(
                    store, cfg, launcher, island, null, null, new BrainService(),
                    delegate { return fakeNow; },
                    delegate (ProcessStartInfo psi) { launched.Add(Path.GetFileNameWithoutExtension(psi.FileName)); },
                    new LumeDataReader(dir));
                router.AppCloseBackend = closeBackend;
                router.SetWindowSplitForTest(fakeSplit);

                // 1. 类别识别校验
                Check(launcher.FindWhitelistByCategory("music").Count == 1 && launcher.FindWhitelistByCategory("music")[0].Title == "QQ 音乐", "应识别唯一音乐软件");
                Check(launcher.FindWhitelistByCategory("dev").Exists(e => e.Title == "VS Code"), "应识别开发工具类别");
                Check(launcher.FindWhitelistByCategory("meeting").Exists(e => e.Title == "腾讯会议"), "应识别会议软件类别");

                // 2. 上下文指代链：「打开记事本」->「放到右边」->「把它最大化」->「把它关了」
                RouteResult rOpen = router.Route("打开记事本", false, true);
                Check(rOpen.IntentName == "app.launch" && router.GetRecentAppForTest() == "记事本", "打开后应记录最近应用上下文");
                RouteResult rSnap = router.Route("放到右边", false, true);
                Check(rSnap.IntentName == "local.windows" && noteWin.Bounds.Left == 960, "无主语「放到右边」应指代记事本：" + rSnap.ReplyText);
                noteWin.Bounds = new Rectangle(500, 200, 800, 600);
                RouteResult rNudgeCoref = router.Route("往左移 100 像素", false, true);
                Check(rNudgeCoref.IntentName == "local.windows" && noteWin.Bounds.Left == 400, "无主语「往左移 100 像素」应指代记事本：" + rNudgeCoref.ReplyText);
                RouteResult rCornerCoref = router.Route("把它拖到左上角", false, true);
                Check(rCornerCoref.IntentName == "local.windows" && noteWin.Bounds.Left == 0 && noteWin.Bounds.Top == 40, "「把它拖到左上角」应拖到左上角：" + rCornerCoref.ReplyText);
                RouteResult rMax = router.Route("把它最大化", false, true);
                Check(rMax.IntentName == "local.windows" && noteWin.Maximized, "「把它最大化」应最大化记事本：" + rMax.ReplyText);
                RouteResult rCloseIt = router.Route("把它关了", false, true);
                Check(rCloseIt.IntentName == "app.close" && closeBackend.ClosedHwnds.Contains(new IntPtr(2001)),
                    "「把它关了」应向记事本发 WM_CLOSE：" + rCloseIt.ReplyText);

                // 2b. 高危指代「彻底退出它」仍强制弹出带真实应用名（QQ）的 15 秒确认卡，0 直接强杀
                router.Route("打开 QQ", false, true);
                RouteResult rForceIt = router.Route("彻底退出它", false, true);
                Check(rForceIt.Channel == RouteChannel.AppCloseConfirm && rForceIt.CloseRequest != null &&
                      rForceIt.CloseRequest.DisplayName == "QQ" && closeBackend.TerminatedPids.Count == 0,
                    "指代高危动作必须弹带真实应用名的 15 秒确认卡：" + rForceIt.Channel + "/" + rForceIt.ReplyText);

                // 2c. 超过 120 秒上下文自动过期，不再误指代
                fakeNow = fakeNow.AddSeconds(130);
                Check(router.GetRecentAppForTest() == "", "超过 120 秒短期上下文必须过期");

                // 3. 单音乐软件自动打开 + 追问 + 追问内调音量 + 中途反悔关闭
                RouteResult rMusic1 = router.Route("我想听个音乐", false, true);
                Check(rMusic1.IntentName == "music.open_and_ask" && rMusic1.WantsFollowUpListen &&
                      router.GetActiveSlotForTest() != null && router.GetActiveSlotForTest().Kind == SlotKind.AwaitingMusicMood,
                    "单音乐软件应自动打开并进入听歌追问态：" + rMusic1.ReplyText);

                int volBefore = island.VolumePercent;
                RouteResult rSlotVol = router.Route("声音小一点", false, true);
                Check(island.VolumePercent < volBefore && router.GetActiveSlotForTest() != null,
                    "追问期间微调音量应生效且不丢失追问态");

                RouteResult rReversal = router.Route("算了不听了，关了吧", false, true);
                Check(rReversal.IntentName == "slot.cancel_and_close" && router.GetActiveSlotForTest() == null &&
                      closeBackend.ClosedHwnds.Contains(new IntPtr(2003)),
                    "中途反悔「算了不听了，关了吧」应退出追问并温和关闭音乐窗口：" + rReversal.ReplyText);

                // 4. 多音乐软件场景：反问选择 + F5 偏好持久化（下次直开偏好）
                File.WriteAllBytes(Path.Combine(desktop, "网易云音乐.lnk"), new byte[] { 1, 2, 3 });
                int launchedBeforeChoice = launched.Count;
                RouteResult rMultiMusic = router.Route("我想听个音乐", false, true);
                Check(rMultiMusic.IntentName == "music.choose_app" && rMultiMusic.WantsFollowUpListen &&
                      launched.Count == launchedBeforeChoice &&
                      router.GetActiveSlotForTest() != null && router.GetActiveSlotForTest().Kind == SlotKind.AwaitingAppChoice,
                    "多音乐软件无偏好时应反问而非盲开：" + rMultiMusic.ReplyText);

                RouteResult rPick = router.Route("以后默认用网易云音乐", false, true);
                Check(launched.Count == launchedBeforeChoice + 1 && launched.Last() == "网易云音乐" &&
                      rPick.ReplyText.Contains("网易云音乐") && rPick.WantsFollowUpListen,
                    "选择并记住默认播放器应立即打开并保存偏好：" + rPick.ReplyText);
                router.Route("算了不听了", false, true);

                RouteResult rMusicPref = router.Route("我想听个音乐", false, true);
                Check(rMusicPref.IntentName == "music.open_and_ask" && rMusicPref.ReplyText.Contains("网易云音乐"),
                    "保存 F5 音乐偏好后下次应直开网易云音乐：" + rMusicPref.ReplyText);
                router.Route("算了不听了", false, true);

                // 5. 意图驱动场景切换（写代码 / 开会免打扰 / 休息一下）
                RouteResult rCode = router.Route("我要专心写代码了", false, true);
                Check(rCode.IntentName == "scene.coding" && island.VolumePercent == 25 && island.FocusStatus == "running",
                    "写代码场景应降音并开启专注：" + rCode.ReplyText);

                RouteResult rMeet = router.Route("我要开会了", false, true);
                Check(rMeet.IntentName == "scene.meeting" && router.MeetingDndActive && island.VolumePercent == 50,
                    "开会场景应开启会议静默免打扰并调至舒适音量：" + rMeet.ReplyText);
                fakeNow = fakeNow.AddMinutes(65);
                Check(!router.MeetingDndActive, "会议免打扰超过 60 分钟应自动解除");

                RouteResult rRelax = router.Route("休息一下", false, true);
                Check(rRelax.IntentName == "scene.relax" && rRelax.ReplyEmotion == "happy" &&
                      closeBackend.ClosedHwnds.Contains(new IntPtr(2004)) && closeBackend.TerminatedPids.Count == 0,
                    "休息场景应温和关闭工作窗（0 强杀）并切 happy 情绪：" + rRelax.ReplyText);
                router.Route("算了不听了", false, true);

                // 6. 安全复合句 + 整句安全预校验（任一步踩禁区则整句 0 执行）
                int launchedBeforeComp = launched.Count;
                RouteResult rGoodComp = router.Route("打开记事本顺便把音量调到 30", false, true);
                Check(rGoodComp.IntentName == "compound.executed" && launched.Count == launchedBeforeComp + 1 &&
                      launched.Last() == "记事本" && island.VolumePercent == 30,
                    "安全复合句应依次执行全部动作：" + rGoodComp.ReplyText);

                int launchedBeforeBad = launched.Count;
                int volBeforeBad = island.VolumePercent;
                foreach (string badComp in new[]
                {
                    "打开微信顺便删除文件",
                    "打开微信然后把 Lume 时钟换成像素风",
                    "打开微信并且打开 DesktopDock",
                    "打开微信然后彻底退出 QQ"
                })
                {
                    RouteResult rBad = router.Route(badComp, false, true);
                    Check(rBad.Channel == RouteChannel.SecurityBlocked && launched.Count == launchedBeforeBad &&
                          island.VolumePercent == volBeforeBad && closeBackend.TerminatedPids.Count == 0,
                        "含禁区步骤的复合句必须整句拒绝且 0 执行：" + badComp + " -> " + rBad.Channel + "/" + rBad.ReplyText);
                }

                // 回归：L2 发消息复合句不被 8.7 复合拆解抢走
                RouteResult rSendReg = router.Route("打开微信然后给张三发消息说收到", false, true);
                Check(rSendReg.Channel == RouteChannel.L2ActionRequest && rSendReg.ActionRequest != null &&
                      rSendReg.ActionRequest.ActionType == "send_message",
                    "发消息复合句必须仍归 L2-B：" + rSendReg.Channel + "/" + rSendReg.IntentName);

                // 7. 白名单内拼音/拼写容错（唯一高置信直达，歧义反问不盲启，禁区严拦截）
                int launchedBeforeFuzzy = launched.Count;
                RouteResult rPyUnique = router.Route("打开微新", false, true);
                Check(rPyUnique.IntentName == "app.launch" && launched.Count == launchedBeforeFuzzy + 1 && launched.Last() == "微信",
                    "白名单唯一同音错字「微新」应高置信匹配微信：" + rPyUnique.ReplyText);

                RouteResult rTypoUnique = router.Route("打开 vscod", false, true);
                Check(rTypoUnique.IntentName == "app.launch" && launched.Last() == "Visual Studio Code",
                    "白名单唯一英文拼写误差「vscod」应匹配 VS Code：" + rTypoUnique.ReplyText);

                File.WriteAllBytes(Path.Combine(desktop, "腾讯文档.lnk"), new byte[] { 1, 2, 3 });
                int launchedBeforeAmb = launched.Count;
                RouteResult rAmb = router.Route("打开腾讯", false, true);
                Check(rAmb.IntentName == "app.launch_ambiguous" && rAmb.WantsFollowUpListen && launched.Count == launchedBeforeAmb,
                    "多候选前缀「腾讯」必须反问而非盲启：" + rAmb.ReplyText);
                router.Route("算了", false, true);

                // 8. 自然口语偏好学习与禁区别名拦截
                RouteResult rAliasOk = router.Route("以后我说 小绿 就是指 微信", false, true);
                Check(rAliasOk.Channel == RouteChannel.LocalFastPath && rAliasOk.ReplyText.Contains("已记住"),
                    "合法别名应写入 F5 偏好：" + rAliasOk.ReplyText);
                RouteResult rAliasBad1 = router.Route("以后听歌默认开 DesktopDock", false, true);
                RouteResult rAliasBad2 = router.Route("以后我说 助手 就是指 Lume", false, true);
                Check(rAliasBad1.Channel == RouteChannel.SecurityBlocked && rAliasBad2.Channel == RouteChannel.SecurityBlocked,
                    "指向旧组件或 Lume 的偏好必须硬拦截");
            }
            finally
            {
                TryDeleteDir(dir);
            }
        }
    }
}
