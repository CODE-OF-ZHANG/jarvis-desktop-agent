using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace DesktopAssistant
{
    internal static partial class Program
    {
        private static int CmdAsk(SettingsStore store, AssistantSettings settings, List<string> args)
        {
            bool noTts = PopFlag(args, "--no-tts");
            bool noLlm = PopFlag(args, "--no-llm");
            bool offline = PopFlag(args, "--offline");
            bool pushIsland = PopFlag(args, "--push-island");
            string text = String.Join(" ", args).Trim();
            if (String.IsNullOrWhiteSpace(text))
            {
                Console.WriteLine("用法：DesktopAssistant.exe ask <指令文本> [--no-tts] [--no-llm] [--offline] [--push-island]");
                return 2;
            }

            using (LocalDesktopBridge bridge = LocalDesktopBridge.ForCli(store, pushIsland ? (IAssistantPopupPresenter)new AssistantPopupCard() : null))
            {
                LumeDataReader lume = new LumeDataReader();
                AppLauncher launcher = AppLauncher.CreateDefault(store, settings, lume);
                WeatherMcpClient weather = new WeatherMcpClient(store.WeatherCachePath, null);
                ReminderStore remStore = new ReminderStore(store.RemindersPath);
                ReminderScheduler scheduler = new ReminderScheduler(remStore, store, null, null);
                BrainService brain = new BrainService();
                IntentRouter router = new IntentRouter(store, settings, launcher, bridge, weather, scheduler, brain, null, null, lume);

                RouteResult res = router.Route(text, !noLlm, offline);
                Console.WriteLine(String.Format("[通道={0} | 意图={1} | 耗时={2}ms]", res.Channel, res.IntentName, res.ElapsedMs));
                if (res.Channel == RouteChannel.L2ActionRequest && res.ActionRequest != null)
                {
                    if (!String.IsNullOrEmpty(res.ReplyText)) Console.WriteLine(res.ReplyText);
                    Console.WriteLine(String.Format("[L2-B 路由命中] Type={0} | Target={1} | Mode={2} | Direct={3}",
                        res.ActionRequest.ActionType, res.ActionRequest.TargetApp, res.ActionRequest.ExecutionMode, res.ActionRequest.DirectExecute));
                }
                else if (res.Channel == RouteChannel.AppCloseConfirm && res.CloseRequest != null)
                {
                    Console.WriteLine(res.ReplyText);
                    Console.WriteLine("[提示] 彻底退出需在常驻助手中通过 15 秒确认卡确认，CLI 未执行进程终止。");
                }
                else if (res.Channel == RouteChannel.MusicSearchAction && res.MusicRequest != null)
                {
                    Console.WriteLine(res.ReplyText);
                    Console.WriteLine(String.Format("[8.8 窗口隔离音乐搜播就绪] App={0} | Query={1} | Emotion={2}（需在常驻助手中带停止卡运行）",
                        res.MusicRequest.TargetApp, res.MusicRequest.SearchQuery, res.MusicRequest.ReplyEmotion));
                }
                else
                {
                    Console.WriteLine(res.ReplyText);
                }

                if (pushIsland)
                {
                    bridge.SetAssistantState("card", res.CardTitle, res.ReplyText, res.CardSubtext, 0, 5000, null, "", res.Actions, false);
                    Thread.Sleep(2500);
                }

                if (!offline && !res.PrivateReply && !noTts && !settings.MuteTts && !String.IsNullOrWhiteSpace(res.EffectiveSpokenText))
                {
                    string apiKey = store.ResolveMiniMaxApiKey();
                    if (!String.IsNullOrWhiteSpace(apiKey) && !String.IsNullOrWhiteSpace(settings.VoiceId))
                    {
                        try
                        {
                            VoiceService voice = new VoiceService(store);
                            voice.SpeakSegmented(settings, apiKey, res.EffectiveSpokenText, null, true, null, null);
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine("[播报降级] " + ex.Message);
                        }
                    }
                }
                return res.Channel == RouteChannel.SecurityBlocked ? 1 : 0;
            }
        }

        private static int CmdWeather(SettingsStore store, AssistantSettings settings, List<string> args)
        {
            bool forceRefresh = PopFlag(args, "--refresh");
            bool offline = PopFlag(args, "--offline");
            string dayHint = PopOptionValue(args, "--day");
            string city = String.Join(" ", args).Trim();

            WeatherMcpClient client = new WeatherMcpClient(store.WeatherCachePath, null);
            WeatherQueryResult res = client.QueryWeather(settings, store.ResolveAmapApiKey(), city, dayHint, forceRefresh, offline);
            Console.WriteLine(String.Format("[城市={0} | 默认={1} | 缓存={2} | 离线降级={3} | 更新={4}]",
                res.City, res.IsDefaultCity, res.FromCache, res.OfflineFallback, res.UpdatedAtLocal));
            Console.WriteLine(res.SpokenSummary);
            return res.Success ? 0 : 1;
        }

        private static int CmdReminder(SettingsStore store, List<string> args)
        {
            ReminderStore remStore = new ReminderStore(store.RemindersPath);
            if (args.Count == 0 || args[0].Equals("list", StringComparison.OrdinalIgnoreCase))
            {
                bool all = PopFlag(args, "--all");
                List<ReminderItem> list = remStore.ListItems(all);
                Console.WriteLine("待办与提醒列表（共 " + list.Count + " 项）：");
                for (int i = 0; i < list.Count; i++)
                {
                    ReminderItem it = list[i];
                    Console.WriteLine(String.Format("  [{0}] ({1}) {2} | 截止={3} | 完成={4}",
                        it.Id, it.Kind, it.Title, String.IsNullOrEmpty(it.DueAtLocal) ? "-" : it.DueAtLocal, it.Completed));
                }
                return 0;
            }

            string action = args[0].Trim().ToLowerInvariant();
            args.RemoveAt(0);
            if (action == "add")
            {
                string kind = PopOptionValue(args, "--kind");
                string minsStr = PopOptionValue(args, "--minutes");
                string appHint = PopOptionValue(args, "--app");
                string title = String.Join(" ", args).Trim();
                if (String.IsNullOrWhiteSpace(title))
                {
                    Console.WriteLine("用法：DesktopAssistant.exe reminder add <标题> [--minutes <分>] [--kind todo|meeting] [--app <软件>]");
                    return 2;
                }
                DateTime now = DateTime.Now;
                DateTime? due = null;
                int mins;
                if (Int32.TryParse(minsStr, out mins) && mins > 0) due = now.AddMinutes(mins);
                ReminderItem added = remStore.AddItem(title, kind, due, appHint, now);
                Console.WriteLine(String.Format("已新增提醒 [{0}] ({1}) {2} -> {3}",
                    added.Id, added.Kind, added.Title, String.IsNullOrEmpty(added.DueAtLocal) ? "无定时" : added.DueAtLocal));
                return 0;
            }
            if (action == "done")
            {
                string key = String.Join(" ", args).Trim();
                bool ok = remStore.MarkCompleted(key);
                Console.WriteLine(ok ? "已标记完成：" + key : "未找到匹配项：" + key);
                return ok ? 0 : 1;
            }
            if (action == "delete")
            {
                string id = String.Join(" ", args).Trim();
                bool ok = remStore.DeleteItem(id);
                Console.WriteLine(ok ? "已删除提醒：" + id : "未找到 ID：" + id);
                return ok ? 0 : 1;
            }

            Console.WriteLine("用法：DesktopAssistant.exe reminder <list|add|done|delete>");
            return 2;
        }

        private static int CmdIsland(SettingsStore store, List<string> args)
        {
            using (var bridge = LocalDesktopBridge.ForCli(store, null)) return ControlLocal(bridge, args);
        }

        private static int ControlLocal(LocalDesktopBridge client, List<string> args)
        {
            if (args.Count == 0 || args[0].Equals("ping", StringComparison.OrdinalIgnoreCase))
            {
                IslandPipeResponse r = client.Ping();
                Console.WriteLine("管道：" + client.PipeName + " -> " + (r.Ok ? "OK" : ("FAIL (" + r.Error + ")")));
                return r.Ok ? 0 : 1;
            }

            string sub = args[0].Trim().ToLowerInvariant();
            args.RemoveAt(0);
            IslandPipeResponse resp;
            if (sub == "clear")
            {
                resp = client.ClearAssistantState(false, false);
            }
            else if (sub == "focus" && args.Count >= 1)
            {
                string fop = args[0].ToLowerInvariant();
                if (fop == "start" && args.Count >= 2)
                {
                    int m;
                    if (!Int32.TryParse(args[1], out m) || m < 1 || m > 180) return 2;
                    resp = client.FocusStart(m);
                }
                else if (fop == "pause") resp = client.FocusPause();
                else if (fop == "resume") resp = client.FocusResume();
                else if (fop == "reset") resp = client.FocusReset();
                else
                {
                    FocusStateInfo f;
                    resp = client.FocusGetState(out f);
                    if (resp.Ok) Console.WriteLine("Focus: status=" + f.Status + ", remainingMs=" + f.RemainingMs);
                }
            }
            else if (sub == "media" && args.Count >= 1)
            {
                string mop = args[0].ToLowerInvariant();
                if (mop == "play") resp = client.MediaPlay();
                else if (mop == "pause") resp = client.MediaPause();
                else if (mop == "playpause") resp = client.MediaPlayPause();
                else if (mop == "next") resp = client.MediaNext();
                else if (mop == "prev") resp = client.MediaPrev();
                else
                {
                    MediaStateInfo m;
                    resp = client.MediaGetState(out m);
                    if (resp.Ok) Console.WriteLine("Media: " + m.Title + " - " + m.Artist + " (playing=" + m.IsPlaying + ")");
                }
            }
            else if (sub == "audio" && args.Count >= 1)
            {
                string aop = args[0].ToLowerInvariant();
                if (aop == "delta" && args.Count >= 2)
                {
                    int d; if (!Int32.TryParse(args[1], out d) || d < -100 || d > 100) return 2;
                    resp = client.AudioVolumeDelta(d);
                }
                else if (aop == "set" && args.Count >= 2)
                {
                    int p; if (!Int32.TryParse(args[1], out p) || p < 0 || p > 100) return 2;
                    resp = client.AudioSetVolume(p);
                }
                else if (aop == "mute")
                {
                    bool? mVal = null;
                    if (args.Count >= 2) { bool b; if (!Boolean.TryParse(args[1], out b)) return 2; mVal = b; }
                    resp = client.AudioSetMute(mVal);
                }
                else
                {
                    AudioStateInfo a;
                    resp = client.AudioGetState(out a);
                    if (resp.Ok) Console.WriteLine("Audio: " + a.Device + " " + a.Percent + "% muted=" + a.Muted);
                }
            }
            else
            {
                resp = client.GetStatus();
            }

            Console.WriteLine(resp.Ok ? "OK" : ("FAIL: " + resp.Error));
            return resp.Ok ? 0 : 1;
        }


        private static int CmdWake(AssistantSettings settings, List<string> args)
        {
            string mode = PopOptionValue(args, "--mode");
            if (String.IsNullOrWhiteSpace(mode)) mode = settings.WakeMode;
            string wavPath = PopOptionValue(args, "--wav");
            bool quiet = PopFlag(args, "--quiet");
            bool verbose = PopFlag(args, "--verbose") && !quiet;
            string scriptPath = ListenerHost.DefaultScriptPath();

            if (!String.IsNullOrWhiteSpace(wavPath))
            {
                return RunPythonOneShot(settings.PythonPath, scriptPath, "--wav " + FreefallDesktopRunner.QuoteArg(wavPath));
            }

            Console.WriteLine("=== Stage A0 独立离线语音唤醒 / 快捷键探针 ===");
            Console.WriteLine("初始模式：" + mode + " | 全局热键：" + settings.Hotkey);
            Console.WriteLine("控制台交互指令：mode voice | mode hotkey | hold | resume | stats | quit");
            if (mode == "hotkey")
            {
                Console.WriteLine("提示：当前为快捷键模式（待机 0 麦克风监听），按 " + settings.Hotkey + " 开始录音，再按一次结束转写。");
            }
            else
            {
                Console.WriteLine("提示：请说出「嘿，贾维斯」或「嘿，贾维斯，打开微信」测试唤醒。");
            }

            bool pttRecording = false;
            using (ListenerHost host = new ListenerHost(settings.PythonPath, scriptPath))
            using (GlobalHotkeyMonitor hotkey = new GlobalHotkeyMonitor(settings.Hotkey))
            {
                host.EventReceived += delegate (ListenerEvent ev)
                {
                    if (ev.Type == "level") return;
                    Console.WriteLine("[Listener] " + ev.RawJson);
                };
                host.ErrorLineReceived += delegate (string err)
                {
                    Console.Error.WriteLine("[Listener STDERR] " + err);
                };

                if (hotkey.Start())
                {
                    Console.WriteLine("[Hotkey] 已注册全局快捷键：" + settings.Hotkey);
                    hotkey.HotkeyPressed += delegate
                    {
                        pttRecording = !pttRecording;
                        if (pttRecording)
                        {
                            Console.WriteLine("[Hotkey] 触发开始录音（再按一次 " + settings.Hotkey + " 结束）...");
                            host.StartPushToTalk();
                        }
                        else
                        {
                            Console.WriteLine("[Hotkey] 结束录音，正在离线转写...");
                            host.StopPushToTalk();
                        }
                    };
                }
                else
                {
                    Console.WriteLine("[Hotkey 提示] 注册全局热键失败：" + hotkey.RegisterError);
                }

                host.Start(mode, settings.ResumeDelayMs, settings.WakeWords, verbose);

                string line;
                while (host.IsRunning && (line = Console.ReadLine()) != null)
                {
                    string trimmed = line.Trim();
                    if (String.IsNullOrEmpty(trimmed)) continue;
                    if (trimmed.Equals("quit", StringComparison.OrdinalIgnoreCase) ||
                        trimmed.Equals("exit", StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }
                    host.SendCommand(trimmed, null);
                }

                host.Stop();
                Console.WriteLine("离线监听子进程已退出，麦克风已完全释放。");
            }
            return 0;
        }

        private static int CmdVoiceDesign(SettingsStore store, AssistantSettings settings, List<string> args)
        {
            string prompt = PopOptionValue(args, "--prompt");
            string preview = PopOptionValue(args, "--preview");
            string customId = PopOptionValue(args, "--voice-id");
            bool confirmCost = PopFlag(args, "--confirm-cost");
            bool saveVoice = PopFlag(args, "--save");
            bool noPlay = PopFlag(args, "--no-play");

            string effectivePrompt = String.IsNullOrWhiteSpace(prompt) ? settings.VoiceDesignPrompt : prompt;
            string effectivePreview = String.IsNullOrWhiteSpace(preview) ? settings.VoiceDesignPreviewText : preview;

            Console.WriteLine("=== MiniMax voice_design 音色设计（川上富江风格模板） ===");
            Console.WriteLine("声线描述：" + effectivePrompt);
            Console.WriteLine("试听台词：" + effectivePreview);
            if (!String.IsNullOrWhiteSpace(customId)) Console.WriteLine("指定 ID ：" + customId);

            if (!confirmCost)
            {
                Console.WriteLine("\n[K07 计费提示] MiniMax 新建自定义 voice_id 及试听可能产生计费/首次绑定初始化额度消耗。");
                Console.WriteLine("若您已有控制台音色 ID，可直接按回车取消并执行 `set-voice <voice_id>`。");
                Console.Write("确认继续调用 voice_design 吗？(y/N): ");
                string ans = (Console.ReadLine() ?? "").Trim();
                if (!ans.Equals("y", StringComparison.OrdinalIgnoreCase) &&
                    !ans.Equals("yes", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine("已取消 voice_design 调用。");
                    return 0;
                }
                confirmCost = true;
            }

            VoiceService voiceService = new VoiceService(store);
            VoiceDesignResult result = voiceService.DesignVoice(
                settings,
                store.ResolveMiniMaxApiKey(),
                effectivePrompt,
                effectivePreview,
                customId,
                confirmCost);

            Console.WriteLine("生成成功！voice_id = " + result.VoiceId);
            Console.WriteLine("耗时：" + result.ElapsedMs + " ms | 试听音频字节：" + result.AudioBytes);
            if (!String.IsNullOrEmpty(result.TrialAudioPath))
            {
                Console.WriteLine("试听文件已保存：" + result.TrialAudioPath);
                if (!noPlay)
                {
                    Console.WriteLine("正在试听播放...");
                    VoiceService.PlayAudioFile(result.TrialAudioPath);
                }
            }

            if (!saveVoice)
            {
                Console.Write("是否将该 voice_id 写入配置作为默认音色？(Y/n): ");
                string ans = (Console.ReadLine() ?? "").Trim();
                saveVoice = String.IsNullOrEmpty(ans) || ans.Equals("y", StringComparison.OrdinalIgnoreCase);
            }

            if (saveVoice)
            {
                settings.VoiceId = result.VoiceId;
                SettingsSaveResult saved = store.Save(settings);
                Console.WriteLine(saved.Saved ? "已写入 settings.json。" : ("写入失败：" + saved.ErrorMessage));
            }
            return 0;
        }

        private static int CmdTts(SettingsStore store, AssistantSettings settings, List<string> args)
        {
            string voiceId = PopOptionValue(args, "--voice-id");
            bool noPlay = PopFlag(args, "--no-play");
            string text = String.Join(" ", args).Trim();
            if (String.IsNullOrWhiteSpace(text))
            {
                text = "嗯，我在。这么点小事也要亲自叫我吗？说吧，想让我打开什么软件。";
            }

            VoiceService voiceService = new VoiceService(store);
            SpeakBatchResult batch = voiceService.SpeakSegmented(
                settings,
                store.ResolveMiniMaxApiKey(),
                text,
                voiceId,
                !noPlay,
                null,
                null);

            Console.WriteLine("=== MiniMax speech-2.8-hd 语音合成结果 ===");
            Console.WriteLine(String.Format("分句数：{0} | 缓存命中：{1}/{0} | 首句延迟：{2} ms | 总耗时：{3} ms",
                batch.ChunkCount, batch.CacheHits, batch.FirstChunkLatencyMs, batch.TotalElapsedMs));
            for (int i = 0; i < batch.Chunks.Count; i++)
            {
                TtsSynthesisResult c = batch.Chunks[i];
                Console.WriteLine(String.Format("  [{0}] {1} | {2} ms | {3} bytes | {4}",
                    i + 1,
                    c.FromCache ? "CACHE HIT" : "API SYNTH",
                    c.ElapsedMs,
                    c.ByteCount,
                    c.WavPath));
            }
            return 0;
        }

        private static int CmdVision(SettingsStore store, AssistantSettings settings, List<string> args)
        {
            string prompt = PopOptionValue(args, "--prompt");
            string saveDebug = PopOptionValue(args, "--save-debug");
            bool dryRun = PopFlag(args, "--dry-run");
            int delaySec = 0;
            string delayStr = PopOptionValue(args, "--delay");
            if (!String.IsNullOrWhiteSpace(delayStr)) Int32.TryParse(delayStr, out delaySec);

            if (delaySec > 0)
            {
                Console.WriteLine("将在 " + delaySec + " 秒后截屏，请切换到目标窗口并将鼠标移到测试控件附近...");
                Thread.Sleep(delaySec * 1000);
            }

            if (!settings.EnableL2ScreenExplain) return 2;
            if (!String.IsNullOrEmpty(saveDebug) && !Path.GetFullPath(saveDebug).StartsWith(
                store.DataDirectory.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
            { Console.Error.WriteLine("调试图像仅允许保存在本次数据目录下。"); return 2; }
            ScreenCaptureResult cap = ScreenCapture.CaptureActiveScreen();
            try
            {
            Console.WriteLine("=== Stage A0 按需看屏与 UIA Set-of-Mark 采集 ===");
            Console.WriteLine("前台窗口  : " + cap.ForegroundWindowTitle);
            Console.WriteLine("显示器范围: " + cap.MonitorBounds + " | DPI=" + cap.DpiScale.ToString("0.00") +
                " | 鼠标=(" + cap.CursorScreenX + "," + cap.CursorScreenY + ")");
            Console.WriteLine("UIA 控件数: " + cap.Marks.Count + " (耗时 " + cap.UiaElapsedMs + " ms) | 遮黑敏感窗: " + cap.RedactedWindowCount);
            Console.WriteLine("标注图规格: " + cap.AnnotatedWidth + "x" + cap.AnnotatedHeight + " JPEG (" +
                cap.AnnotatedJpegBytes.Length + " bytes, 采集总耗时 " + cap.TotalCaptureMs + " ms)");

            for (int i = 0; i < Math.Min(10, cap.Marks.Count); i++)
            {
                UiaMarkItem m = cap.Marks[i];
                Console.WriteLine(String.Format("  [{0,2}] {1,-12} {2} {3}", m.MarkId, m.ControlType, m.ScreenBounds, m.Name));
            }
            if (cap.Marks.Count > 10)
            {
                Console.WriteLine("  ... 其余 " + (cap.Marks.Count - 10) + " 个控件已省略显示");
            }

            if (dryRun)
            {
                if (!String.IsNullOrWhiteSpace(saveDebug))
                {
                    string p = ScreenCapture.SaveVerificationOverlay(cap, null, null, saveDebug);
                    Console.WriteLine("[DryRun] 已保存标注输入图：" + p);
                }
                return 0;
            }

            BrainService brain = new BrainService();
            if (!ApproveScreen(store, settings, cap)) return 1;
            VisionLocateResult locate = brain.AnalyzeScreen(settings, store.ResolveVisionApiKey(), cap, prompt);
            ScreenRect resolved = ScreenCapture.ResolveTargetRect(locate, cap);

            Console.WriteLine("\n=== " + locate.Model + " 多模态定位结果 ===");
            Console.WriteLine("模型耗时  : " + locate.ElapsedMs + " ms");
            Console.WriteLine("定位类型  : " + locate.TargetType + (locate.TargetType == "uia_mark" ? (" #" + locate.MarkId) : ""));
            if (locate.Bbox != null && locate.Bbox.Length == 4)
                Console.WriteLine("归一化框  : [" + String.Join(", ", locate.Bbox) + "]");
            Console.WriteLine("映射屏幕框: " + (resolved != null ? resolved.ToString() : "(无效)"));
            Console.WriteLine("标题      : " + locate.Title);
            Console.WriteLine("中文讲解  : " + locate.Explanation);

            if (!String.IsNullOrWhiteSpace(saveDebug))
            {
                string overlay = ScreenCapture.SaveVerificationOverlay(cap, locate, resolved, saveDebug);
                Console.WriteLine("已保存定位对比图：" + overlay);
            }
            return 0;
            }
            finally { cap.ClearImageBuffer(); }
        }

        private static bool ApproveScreen(SettingsStore store, AssistantSettings settings, ScreenCaptureResult cap)
        {
            using (var bridge = LocalDesktopBridge.ForCli(store, new AssistantPopupCard()))
            using (var probe = new Win32DisturbanceProbe(null))
            {
                var prompt = new PrivateAnalysis(store, settings, null, bridge);
                prompt.Locked = delegate { return probe.Probe().IsLocked; };
                cap.UploadApproved = prompt.Prompt("允许看屏？", "将鼠标指向控件的一帧画面和问题提交至 " +
                    settings.VisionModel + "，可能计费。", "仅本次允许");
                return cap.UploadApproved;
            }
        }

        internal static ScreenAnnotationRequest CreateDemoRequest(ScreenCaptureResult display, string themeId, int holdMs)
        {
            ScreenRect bounds = display.MonitorBounds;
            int width = Math.Min(bounds.Width, (int)Math.Round(128 * display.DpiScale));
            int height = Math.Min(bounds.Height, (int)Math.Round(44 * display.DpiScale));
            int left = Math.Max(bounds.Left, Math.Min(bounds.Right - width, display.CursorScreenX - width / 2));
            int top = Math.Max(bounds.Top, Math.Min(bounds.Bottom - height, display.CursorScreenY - height / 2));
            return new ScreenAnnotationRequest
            {
                MonitorBoundsPx = bounds,
                TargetBoundsPx = new ScreenRect(left, top, width, height),
                FallbackDpiScale = display.DpiScale,
                CapturedForegroundHwnd = display.ForegroundHwnd,
                Title = "L2-A 标注演示 · " + display.DpiScale.ToString("P0"),
                Explanation = "高亮框应围住指针。点击框内可操作下方窗口。按 Esc、滚动滚轮或切窗即可关闭。",
                BadgeText = "JARVIS · L2-A DEMO",
                ThemeId = themeId,
                HoldAfterSpeechMs = Math.Max(500, holdMs),
                MaxLifetimeMs = Math.Max(5000, holdMs + 3000)
            };
        }

        private static int CmdExplain(SettingsStore store, AssistantSettings settings, List<string> args)
        {
            string prompt = PopOptionValue(args, "--prompt");
            string themeOverride = PopOptionValue(args, "--theme");
            bool demo = PopFlag(args, "--demo");
            bool noTts = PopFlag(args, "--no-tts");
            int delaySec = 0;
            string delayStr = PopOptionValue(args, "--delay");
            if (!String.IsNullOrWhiteSpace(delayStr)) Int32.TryParse(delayStr, out delaySec);
            int holdMs = 3500;
            string holdStr = PopOptionValue(args, "--hold");
            if (!String.IsNullOrWhiteSpace(holdStr)) Int32.TryParse(holdStr, out holdMs);
            if (String.IsNullOrWhiteSpace(prompt) && args.Count > 0)
                prompt = String.Join(" ", args).Trim();

            if (delaySec > 0)
            {
                Console.WriteLine("将在 " + delaySec + " 秒后" + (demo ? "演示标注（不截屏）" : "执行 L2-A 按需看屏画圈讲解") + "，请将鼠标移至目标按钮或文字附近...");
                Thread.Sleep(delaySec * 1000);
            }

            if (!demo && !settings.EnableL2ScreenExplain) return 2;
            string themeId = String.IsNullOrWhiteSpace(themeOverride) ? "crimson-obsidian" : themeOverride;
            using (var island = LocalDesktopBridge.ForCli(store, new AssistantPopupCard()))
            using (ScreenAnnotator annotator = new ScreenAnnotator())
            {
                if (demo)
                {
                    ScreenAnnotationRequest demoRequest = CreateDemoRequest(ScreenCapture.GetDisplayContext(false), themeId, holdMs);
                    Console.WriteLine("=== L2-A 本地标注演示（不截屏，不调用模型） ===");
                    Console.WriteLine("显示器：" + demoRequest.MonitorBoundsPx + " | DPI=" + demoRequest.FallbackDpiScale.ToString("0.00") + " | 主题=" + themeId);
                    Console.WriteLine("目标框：" + demoRequest.TargetBoundsPx + " | 按 Esc、滚动鼠标滚轮或切窗可立即销毁");

                    annotator.ShowAnnotation(demoRequest);
                    annotator.NotifySpeechFinished();
                    annotator.WaitForClose(Math.Max(8000, holdMs + 5000));
                    Console.WriteLine("标注层已销毁（0 驻留）。");
                    return 0;
                }

                string visionKey = store.ResolveVisionApiKey();
                if (String.IsNullOrWhiteSpace(visionKey))
                {
                    Console.Error.WriteLine("[错误] 未配置视觉模型 API Key，请先执行 `DesktopAssistant.exe set-key`。");
                    return 1;
                }

                island.SetAssistantState("thinking", "正在查看当前屏幕", "单帧采集 · 密码窗自动遮黑", "L2-A 按需看屏", 0, 18000, null, "", null, false);
                ScreenCaptureResult liveCap = ScreenCapture.CaptureActiveScreen();
                VisionLocateResult loc;
                try
                {
                    BrainService brain = new BrainService();
                    if (!ApproveScreen(store, settings, liveCap)) return 1;
                    loc = brain.AnalyzeScreen(settings, visionKey, liveCap, prompt);
                }
                finally
                {
                    liveCap.ClearImageBuffer();
                }

                ScreenRect target = ScreenCapture.ResolveTargetRect(loc, liveCap);
                string title = String.IsNullOrWhiteSpace(loc.Title) ? "屏幕讲解" : loc.Title;
                string explanation = String.IsNullOrWhiteSpace(loc.Explanation) ? title : loc.Explanation;
                string anchor = loc.TargetType == "uia_mark" ? ("UIA #" + loc.MarkId) : "BBox 定位";

                Console.WriteLine("=== L2-A 按需看屏画圈讲解 ===");
                Console.WriteLine("锚点/耗时 : " + anchor + " | " + loc.ElapsedMs + " ms | 遮黑敏感窗=" + liveCap.RedactedWindowCount);
                Console.WriteLine("映射框    : " + (target != null ? target.ToString() : "(无效)"));
                Console.WriteLine("标题      : " + title);
                Console.WriteLine("讲解      : " + explanation);

                island.SetAssistantState("card", title, explanation, anchor + " · " + loc.ElapsedMs + "ms", 0, 9000, null, "", null, false);

                if (target != null)
                {
                    annotator.ShowAnnotation(new ScreenAnnotationRequest
                    {
                        MonitorBoundsPx = liveCap.MonitorBounds,
                        TargetBoundsPx = target,
                        FallbackDpiScale = liveCap.DpiScale,
                        CapturedForegroundHwnd = liveCap.ForegroundHwnd,
                        Title = title,
                        Explanation = explanation,
                        BadgeText = "JARVIS · " + anchor,
                        ThemeId = themeId,
                        HoldAfterSpeechMs = Math.Max(500, holdMs),
                        MaxLifetimeMs = 28000
                    });
                }

                if (!noTts && !settings.MuteTts && settings.AllowPrivateCloudSpeech)
                {
                    string ttsKey = store.ResolveMiniMaxApiKey();
                    if (!String.IsNullOrWhiteSpace(ttsKey) && !String.IsNullOrWhiteSpace(settings.VoiceId))
                    {
                        try
                        {
                            VoiceService voice = new VoiceService(store);
                            voice.SpeakSegmented(settings, ttsKey, explanation, null, true, null, null);
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine("[播报降级] " + ex.Message);
                        }
                    }
                }

                if (target != null)
                {
                    annotator.NotifySpeechFinished();
                    annotator.WaitForClose(Math.Max(10000, holdMs + 6000));
                }
                Console.WriteLine("L2-A 标注层已自动销毁。");
                return 0;
            }
        }


        private static int CmdFreefall(SettingsStore store, AssistantSettings settings, List<string> args)
        {
            if (args.Count > 0 && args[0].Equals("test", StringComparison.OrdinalIgnoreCase))
            {
                args.RemoveAt(0);
                bool live = PopFlag(args, "--live");
                bool dry = PopFlag(args, "--dry-run");
                bool offline = PopFlag(args, "--offline");
                bool hasBg = args.Exists(a => a.Equals("--background", StringComparison.OrdinalIgnoreCase));
                string bgApp = PopOptionValue(args, "--background");
                string text = String.Join(" ", args).Trim();
                if (live && dry || hasBg && String.IsNullOrWhiteSpace(bgApp) || args.Exists(a => a.StartsWith("--")))
                { Console.Error.WriteLine("参数冲突或缺少目标。"); return 2; }
                string reason;
                if (HighRiskActionGuard.IsForbiddenText(text, out reason) || L2ActionParser.IsNegated(text))
                { Console.Error.WriteLine("操作已拦截。" + reason); return 1; }
                L2ActionRequest req;
                if (L2ActionParser.TryParseSendMessage(text, out req))
                {
                    if (hasBg || live) { Console.Error.WriteLine("消息只能走 act 的两段式草稿确认。"); return 2; }
                    return CmdAct(store, settings, new List<string> { text, "--dry-run" });
                }
                if (!L2ActionParser.TryParseDirectDesktopTask(text, out req) ||
                    HighRiskActionGuard.Classify(req, out reason) == ActionRiskLevel.Forbidden ||
                    hasBg && !String.Equals(bgApp, req.PrivateAppName, StringComparison.OrdinalIgnoreCase))
                { Console.Error.WriteLine("后台目标不匹配或操作不可用，请指定唯一空白记事本和单行内容。"); return 2; }
                if (live && (!settings.EnableL2ActionAgent || offline || req.ActionType == "lume_control"))
                { Console.Error.WriteLine("未执行。请检查离线模式和代操作开关。Lume 仅在常驻助手中接受单次授权。"); return 1; }
                req.DryRun = !live;
                using (var runner = new FreefallDesktopRunner(settings, store))
                using (var bridge = LocalDesktopBridge.ForCli(store, live ? new AssistantPopupCard() : null))
                {
                    var result = live ? runner.RunInteractive(req, bridge, false, null) : runner.RunDirectTask(req, true);
                    Console.WriteLine(result.Summary);
                    return result.Success ? 0 : 1;
                }
            }

            AppLauncher launcher = AppLauncher.CreateDefault(store, settings, null);
            using (L2ActionCoordinator coord = new L2ActionCoordinator(
                settings,
                new FreefallMcpBackend(settings, null),
                new BuiltinSafeUiActionBackend(launcher, null),
                null))
            using (FreefallDesktopRunner runner = new FreefallDesktopRunner(settings, store))
            {
                Console.WriteLine("=== L2-B 跨软件与 Lume 代操作后端状态 ===");
                Console.WriteLine("Freefall 0.3.2：" + runner.DescribeStatus());
                Console.WriteLine("消息草稿后端  ：" + coord.DescribeBackendStatus());
                Console.WriteLine("默认只读。仅支持可核验的后台记事本及常驻助手单次许可的 Lume 操作。");
                Console.WriteLine("安全门禁：支付/会员购买/删文件/改密/关机强制拦截；发微信/QQ 强制两段式草稿 + 右下角确认卡二次确认。");
                return 0;
            }
        }

        private static int CmdAct(SettingsStore store, AssistantSettings settings, List<string> args)
        {
            bool dryRun = PopFlag(args, "--dry-run");
            PopFlag(args, "--no-tts");
            if (args.Exists(a => a.Equals("--live", StringComparison.OrdinalIgnoreCase))) return 2;
            int timeoutSec = 15;
            string tStr = PopOptionValue(args, "--timeout");
            if (!String.IsNullOrWhiteSpace(tStr)) Int32.TryParse(tStr, out timeoutSec);
            string text = String.Join(" ", args).Trim();
            if (String.IsNullOrWhiteSpace(text))
            {
                Console.WriteLine("用法：DesktopAssistant.exe act \"帮我给测试联系人发微信说测试消息\" [--dry-run] [--timeout 15] [--no-tts]");
                return 2;
            }

            L2ActionRequest req;
            string reason;
            if (timeoutSec <= 0 || timeoutSec > 15 || !settings.EnableL2ActionAgent ||
                HighRiskActionGuard.IsForbiddenText(text, out reason) || !L2ActionParser.TryParseSendMessage(text, out req) ||
                HighRiskActionGuard.Classify(req, out reason) == ActionRiskLevel.Forbidden)
            {
                Console.WriteLine("无法解析代发消息参数，示例：帮我给张三发微信说我晚十分钟到");
                return 2;
            }
            req.DryRun = dryRun;

            AppLauncher launcher = AppLauncher.CreateDefault(store, settings, null);
            if (dryRun)
            {
                using (var backend = new BuiltinSafeUiActionBackend(launcher, null))
                {
                    var draft = backend.PlanAndPrepareDraft(req);
                    Console.WriteLine(draft.Success ? "本机演练通过。未打开窗口、写入草稿或发送消息。" : "未通过草稿校验。");
                    return draft.Success ? 0 : 1;
                }
            }
            using (var island = LocalDesktopBridge.ForCli(store, new AssistantPopupCard()))
            using (L2ActionCoordinator coord = new L2ActionCoordinator(
                settings,
                new FreefallMcpBackend(settings, null),
                new BuiltinSafeUiActionBackend(launcher, null),
                null))
            {
                Console.WriteLine("草稿就绪后可在浮卡确认或取消，或在控制台输入完整口令「确认发送」。");

                // 控制台输入并行监听（允许 CLI 演示手动输入确认或取消）
                Thread inputThread = new Thread(delegate ()
                {
                    try
                    {
                        while (true)
                        {
                            string line = Console.ReadLine();
                            if (line == null) break;
                            ConfirmationDecision dec;
                            if (coord.SubmitTextDecision(line, out dec, GetConsoleWindow()))
                                break;
                            if (coord.HasPendingConfirmation)
                                Console.WriteLine("[门禁提示] 请明确输入「确认发送」或「取消」：");
                        }
                    }
                    catch { }
                }) { IsBackground = true };
                if (!Console.IsInputRedirected) inputThread.Start();
                CommitActionResult result = coord.ExecuteTwoPhaseAction(req, island, null, null, timeoutSec * 1000, 250);
                Console.WriteLine(String.Format("[结论] Decision={0} | Committed={1} | Backend={2}",
                    result.Decision, result.Committed, result.BackendName));
                Console.WriteLine(result.Message);
                return result.Committed ? 0 : 1;
            }
        }

        private static int CmdLoop(SettingsStore store, AssistantSettings settings, List<string> args)
        {
            string mode = PopOptionValue(args, "--mode");
            if (String.IsNullOrWhiteSpace(mode)) mode = settings.WakeMode;
            bool muteTts = PopFlag(args, "--no-tts");

            AppLauncher launcher = AppLauncher.CreateDefault(store, settings, null);
            VoiceService voice = new VoiceService(store);
            BrainService brain = new BrainService();
            string apiKey = store.ResolveMiniMaxApiKey();
            string scriptPath = ListenerHost.DefaultScriptPath();

            Console.WriteLine("=== Stage A0 贾维斯最小交互闭环 ===");
            Console.WriteLine("支持：语音唤醒（「嘿，贾维斯，打开微信」）/ 全局热键(" + settings.Hotkey + ") / 控制台直接输入指令");
            Console.WriteLine("示例指令：打开微信 | 打开QQ音乐 | 看看屏幕上这个按钮是什么 | stats | quit");

            bool pttRecording = false;
            using (var bridge = LocalDesktopBridge.ForCli(store, new AssistantPopupCard()))
            using (ListenerHost host = new ListenerHost(settings.PythonPath, scriptPath))
            using (GlobalHotkeyMonitor hotkey = new GlobalHotkeyMonitor(settings.Hotkey))
            {
                Action<string, string> speakIfConfigured = delegate (string replyText, string spokenText)
                {
                    Console.WriteLine("[贾维斯] " + replyText);
                    if (muteTts || settings.MuteTts || String.IsNullOrWhiteSpace(spokenText) ||
                        String.IsNullOrWhiteSpace(settings.VoiceId) || String.IsNullOrWhiteSpace(apiKey))
                        return;
                    try
                    {
                        voice.SpeakSegmented(
                            settings,
                            apiKey,
                            spokenText,
                            null,
                            true,
                            delegate { host.Hold(); },
                            delegate { host.Resume(); });
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("[播报降级] " + ex.Message);
                    }
                };

                Action<string> handleUtterance = delegate (string utterance)
                {
                    if (String.IsNullOrWhiteSpace(utterance)) return;
                    var router = new IntentRouter(store, settings, launcher, bridge, new WeatherMcpClient(store.WeatherCachePath, null),
                        new ReminderScheduler(new ReminderStore(store.RemindersPath), store, null, null), brain, null);
                    var response = router.Route(utterance.Trim(), false, true);
                    if (response.Channel == RouteChannel.L2ScreenExplain || response.Channel == RouteChannel.L2ActionRequest)
                        Console.WriteLine("请使用常驻助手完成本次操作和确认。");
                    else if (response.PrivateReply) Console.WriteLine("请在文字指令框查看私人结果。");
                    else speakIfConfigured(response.ReplyText, response.EffectiveSpokenText);
                };

                host.EventReceived += delegate (ListenerEvent ev)
                {
                    if (ev.Type == "level") return;
                    if (ev.Type == "wake")
                    {
                        string cmdText = ev.GetString("command");
                        Console.WriteLine("[唤醒] " + ev.GetInt("latency_ms") + " ms");
                        if (String.IsNullOrWhiteSpace(cmdText))
                        {
                            speakIfConfigured("嗯，我在。", "嗯，我在。");
                        }
                        else
                        {
                            handleUtterance(cmdText);
                        }
                    }
                    else if (ev.Type == "transcript")
                    {
                        string src = ev.GetString("source");
                        string txt = ev.GetString("text");
                        if (src != "dismiss" && !String.IsNullOrWhiteSpace(txt))
                            handleUtterance(txt);
                    }
                    else
                    {
                        Console.WriteLine("[Listener] " + ev.RawJson);
                    }
                };

                try
                {
                    host.Start(mode, settings.ResumeDelayMs, settings.WakeWords, false);
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[语音未启动，仅文本交互模式] " + ex.Message);
                }

                if (hotkey.Start())
                {
                    hotkey.HotkeyPressed += delegate
                    {
                        if (!host.IsRunning) return;
                        pttRecording = !pttRecording;
                        if (pttRecording) host.StartPushToTalk();
                        else host.StopPushToTalk();
                    };
                }

                string input;
                while ((input = Console.ReadLine()) != null)
                {
                    string t = input.Trim();
                    if (String.IsNullOrEmpty(t)) continue;
                    if (t.Equals("quit", StringComparison.OrdinalIgnoreCase) || t.Equals("exit", StringComparison.OrdinalIgnoreCase))
                        break;
                    if (t.Equals("stats", StringComparison.OrdinalIgnoreCase))
                    {
                        host.RequestStats();
                        continue;
                    }
                    if (t.StartsWith("mode ", StringComparison.OrdinalIgnoreCase))
                    {
                        host.SendCommand(t, null);
                        continue;
                    }
                    handleUtterance(t);
                }
                host.Stop();
            }
            return 0;
        }

    }
}
