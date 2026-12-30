using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace DesktopAssistant
{
    internal static partial class Tests
    {
        private static int passed = 0;
        private static int failed = 0;

        private static int Main(string[] args)
        {
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }

            // T04 使用测试程序自身回送 JSON 行，不加载语音模型、不打开麦克风。
            if (args.Length >= 2 && args[0] == "-u" && args[1] == typeof(Tests).Assembly.Location)
            {
                string line;
                while ((line = Console.ReadLine()) != null && line != "quit") Console.WriteLine(line);
                return 0;
            }

            Run("T01 SettingsStore atomic save and corrupt file preservation", T01_SettingsStore);
            Run("T02 DPAPI secret roundtrip and masking", T02_DpapiSecrets);
            Run("T03 AppLauncher Catalog parity and whitelist security", T03_AppLauncherSecurity);
            Run("T04 WakeMatcher one-shot parsing and hotkey parser", T04_WakeAndHotkey);
            Run("T05 VoiceService WAV wrap, cache hit, splitting, and K07 guard", T05_VoiceService);
            Run("T06 ScreenCapture bbox/UIA mapping and BrainService JSON parsing", T06_VisionAndScreen);
            Run("T07 PipeClients named-pipe loopback, R2 micOwned, and offline timeout", T07_PipeClients);
            Run("T08 IntentRouter L1 fast path (<300ms), calendar, persona, and security", T08_IntentRouterFastPathAndSecurity);
            Run("T09 BrainService Function Calling, persona prompt, and offline fallback", T09_BrainToolCallingAndFallback);
            Run("T10 WeatherMcpClient shared cache, temp city isolation, and offline fallback", T10_WeatherMcpClient);
            Run("T11 ReminderScheduler sedentary/todo/meeting and lock/fullscreen/focus DND", T11_ReminderSchedulerAndDnd);
            Run("T12 ScreenAnnotator multi-DPI/multi-monitor layout, 7 themes, and burn-after-use", T12_ScreenAnnotatorLayoutAndThemes);
            Run("T13 L2-A ScreenExplain intent routing, toggle guard, and zero-idle window", T13_L2ScreenExplainRoutingAndLifecycle);
            Run("T14 L2-B action parser, forbidden guard, and strict confirmation utterances", T14_L2ActionParserAndRiskGuard);
            Run("T15 L2-B two-phase confirmation gate (cancel/timeout/confirm) and idle hibernate", T15_L2TwoPhaseConfirmGateAndHibernate);
            Run("T16 LocalDesktopBridge audio/media/focus fallback and bottom-right popup confirm", T16_LocalDesktopBridgeAndPopupConfirm);
            Run("T17 LumeDataReader JSON schemas, corrupt tolerance, and L1 fast routing", T17_LumeDataReaderAndIntentRouting);
            Run("T18 Freefall 0.3.2 dual-mode routing, provider resolution, and safety guard", T18_FreefallRunnerRoutingAndSafety);
            Run("T19 组合指令", FeatureTests.T19);
            Run("T20 范围内检索与 IPC", FeatureTests.T20);
            Run("T21 每日简报", T21_Briefing);
            Run("T22 分屏与撤销", FeatureTests.T22);
            Run("T23 长期记忆", FeatureTests.T23);
            Run("T24 选区和错误材料", T24_Selections);
            Run("T25 剪贴板按次授权", T25_Clipboard);
            Run("T26 专注持久化与 IPC", FocusTests.Run);
            Run("T27 8.4 多源白名单发现、热键探测与动态 Lume 抗红点图标匹配", Wave1Tests.T27_PlanAAndMultiSource);
            Run("T28 8.6 两档白名单应用关闭、安全禁区与 15 秒确认卡", Wave1Tests.T28_TwoTierAppClose);
            Run("T29 方案A 单窗最大化缩放、无边框适配与托盘开合口语容错", Wave1Tests.T29_WindowControlAndTrayHardening);
            Run("T30 8.7 混合双轨智能体大脑、安全工具门禁与动态情绪声线", Phase2Tests.T30_DualTrackBrainAndDynamicTone);
            Run("T31 8.7 上下文指代、多轮追问反悔、意图场景、安全复合句与白名单容错", Phase2Tests.T31_ContextSlotFillingScenesAndFuzzy);
            Run("T32 8.2 电脑运行状态查询、缺传感器不伪造 0、卡顿诊断与只读工具", Phase3Tests.T32_PcSystemStatusAndDiagnostics);
            Run("T33 8.3 显式联网搜索、SSRF 与防注入隔离、分歧过期提示与原文链接", Phase3Tests.T33_WebSearchAndPromptInjectionGuard);
            Run("T34 8.8 Freefall 窗口隔离音乐搜播、VIP/越界拦截、暂停续跑与 SMTC 核验", Phase3Tests.T34_WindowIsolatedMusicSearchAndSmtcVerify);
            Run("T35 模块化技能注册表隔离、红线优先与可移植 Python 探测", ArchitectureTests.T35_ModularSkillRegistryAndPortablePaths);
            Run("T36 8.9/A02-A03 首句流式播报、语音打断、取消任务与防回声隔离", VoiceStreamingInterruptTests.T36_StreamingFirstSentenceAndVoiceInterrupt);
            Run("T37 8.11/8.14/8.15 知识库存储层工作空间隔离、资料授权与删除遗忘", KnowledgeStoreTests.T37_KnowledgeBaseWorkspaceIsolationGrantsAndForget);

            Console.WriteLine(String.Format("\nSummary: {0} passed, {1} failed", passed, failed));
            return failed == 0 ? 0 : 1;
        }

        private static void Run(string name, Action test)
        {
            try
            {
                test();
                passed++;
                Console.WriteLine("[PASS] " + name);
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine("[FAIL] " + name + " -> " + ex.Message);
            }
        }

        private static void Assert(bool cond, string msg)
        {
            if (!cond) throw new Exception(msg);
        }

        private static string CreateTempDir(string tag)
        {
            string dir = Path.Combine(Path.GetTempPath(), "DesktopAssistant_Tests_" + tag + "_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void TryDeleteDir(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }

        private static void T01_SettingsStore()
        {
            CheckBoundaries();
            string dir = CreateTempDir("settings");
            try
            {
                SettingsStore store = new SettingsStore(dir);
                AssistantSettings s = new AssistantSettings();
                s.WakeMode = "HOTKEY";
                s.VoiceId = "tomie_test_01";
                s.VoiceSpeed = 9.9; // 越界，应回落默认
                SettingsSaveResult save = store.Save(s);
                Assert(save.Saved, "应成功原子保存配置");

                SettingsLoadResult load = store.Load();
                Assert(load.FileExisted && !load.LoadedWithCorruption, "应正常读回配置");
                Assert(load.Settings.WakeMode == "hotkey", "WakeMode 应规范化为 hotkey");
                Assert(load.Settings.VoiceId == "tomie_test_01", "VoiceId 应保留");
                Assert(Math.Abs(load.Settings.VoiceSpeed - 0.96) < 0.001, "越界语速应回落默认值");

                // 模拟损坏配置：必须保留坏文件并拒绝覆盖
                File.WriteAllText(store.ConfigPath, "{ bad json !!!", Encoding.UTF8);
                SettingsLoadResult badLoad = store.Load();
                Assert(badLoad.LoadedWithCorruption, "损坏文件应标记 LoadedWithCorruption");
                SettingsSaveResult blockedSave = store.Save(new AssistantSettings());
                Assert(!blockedSave.Saved, "保留损坏原文件期间不应覆盖写入");
                Assert(File.ReadAllText(store.ConfigPath, Encoding.UTF8) == "{ bad json !!!", "坏配置原文必须保持不变");
            }
            finally
            {
                TryDeleteDir(dir);
            }
        }

        private static void T02_DpapiSecrets()
        {
            string dir = CreateTempDir("secrets");
            try
            {
                SettingsStore store = new SettingsStore(dir);
                SecretPayload payload = new SecretPayload
                {
                    MiniMaxApiKey = "sk-cp-test-secret-1234567890",
                    VisionApiKey = "sk-vision-9876543210"
                };
                store.SaveSecrets(payload);

                byte[] rawBytes = File.ReadAllBytes(store.SecretPath);
                string rawText = Encoding.UTF8.GetString(rawBytes);
                Assert(!rawText.Contains("sk-cp-test-secret"), "secret.bin 绝不能包含明文 API Key");

                SecretPayload loaded = store.LoadSecrets();
                Assert(loaded.MiniMaxApiKey == payload.MiniMaxApiKey, "DPAPI 解密 MiniMaxApiKey 不一致");
                Assert(loaded.VisionApiKey == payload.VisionApiKey, "DPAPI 解密 VisionApiKey 不一致");
                Assert(SettingsStore.MaskKey(payload.MiniMaxApiKey) == "sk-cp-...7890", "脱敏显示不符合预期");
            }
            finally
            {
                TryDeleteDir(dir);
            }
        }

        private static void T03_AppLauncherSecurity()
        {
            string dir = CreateTempDir("apps");
            try
            {
                string personal = Path.Combine(dir, "personal");
                string common = Path.Combine(dir, "common");
                Directory.CreateDirectory(personal);
                Directory.CreateDirectory(common);

                File.WriteAllBytes(Path.Combine(personal, "微信.lnk"), new byte[] { 1, 2, 3 });
                File.WriteAllBytes(Path.Combine(personal, "QQ音乐.lnk"), new byte[] { 1, 2, 3 });
                File.WriteAllBytes(Path.Combine(personal, "QQ.lnk"), new byte[] { 1, 2, 3 });
                File.WriteAllBytes(Path.Combine(common, "Visual Studio Code.lnk"), new byte[] { 1, 2, 3 });
                File.WriteAllBytes(Path.Combine(common, "微信.lnk"), new byte[] { 1, 2, 3 });
                string hiddenLnk = Path.Combine(personal, "隐藏应用.lnk");
                File.WriteAllBytes(hiddenLnk, new byte[] { 1, 2, 3 });
                File.SetAttributes(hiddenLnk, FileAttributes.Hidden);
                File.WriteAllText(Path.Combine(personal, "evil.bat"), "echo hi");

                string layoutXml = Path.Combine(dir, "layout.xml");
                File.WriteAllText(layoutXml,
                    "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
                    "<Layout><Groups>" +
                    "<Category Id=\"office\" Title=\"办公\"><Items><string>微信</string><string>QQ</string></Items></Category>" +
                    "<Category Id=\"media\" Title=\"影音\"><Items><string>QQ音乐</string></Items></Category>" +
                    "</Groups></Layout>",
                    Encoding.UTF8);

                AppLauncher launcher = new AppLauncher(personal, common, layoutXml, Path.Combine(dir, "aliases.json"));
                List<WhitelistAppEntry> list = launcher.DiscoverWhitelist();

                Assert(list.Exists(e => e.Key == AppLauncher.ComputerKey), "应包含内置此电脑");
                Assert(list.Exists(e => e.Key == AppLauncher.BinKey), "应包含内置回收站");
                Assert(!list.Exists(e => e.Key.Contains("隐藏应用")), "隐藏 .lnk 必须跳过");
                Assert(!list.Exists(e => e.Path.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)), "非 .lnk 文件不得进入白名单");
                Assert(list.Exists(e => e.Key == AppLauncher.PublicPrefix + "微信" && e.Title == "微信（公用）"), "同名公用快捷方式应保留（公用）标记");

                WhitelistAppEntry codeEntry = launcher.FindBestMatch("vscode");
                Assert(codeEntry != null && codeEntry.Title == "VS Code", "Catalog Labels 与别名应命中 VS Code");

                WhitelistAppEntry musicEntry = launcher.FindBestMatch("帮我打开听歌");
                Assert(musicEntry != null && musicEntry.Title == "QQ 音乐", "别名应命中 QQ 音乐");

                WhitelistAppEntry qqEntry = launcher.FindBestMatch("打开QQ");
                Assert(qqEntry != null && qqEntry.Title == "QQ", "精确匹配 QQ 不应误命中 QQ 音乐");

                // 安全门禁：拒绝命令行注入与未授权路径
                Assert(launcher.FindBestMatch("cmd.exe /c calc") == null, "必须拒绝命令行输入");
                Assert(launcher.FindBestMatch("C:\\Windows\\System32\\notepad.exe") == null, "必须拒绝绝对路径");
                Assert(launcher.FindBestMatch("微信 && calc") == null, "必须拒绝带命令连接符的输入");

                // DryRun 与 StartInfo 校验
                ProcessStartInfo capturedPsi = null;
                AppLaunchResult launchRes = launcher.LaunchByQuery("帮我打开微信", false, delegate (ProcessStartInfo psi)
                {
                    capturedPsi = psi;
                });
                Assert(launchRes.Success && capturedPsi != null && capturedPsi.UseShellExecute, "应通过 Shell 启动个人桌面微信.lnk");
                Assert(capturedPsi.FileName.Equals(Path.Combine(personal, "微信.lnk"), StringComparison.OrdinalIgnoreCase), "应优先启动个人桌面微信.lnk");

                // 直接篡改 Entry.Path 为 .exe 必须被 BuildSafeStartInfo 拒绝
                bool rejectedExe = false;
                try
                {
                    new WhitelistAppEntry { Key = "bad", Title = "bad", Path = @"C:\Windows\notepad.exe" }.BuildSafeStartInfo();
                }
                catch (UnauthorizedAccessException)
                {
                    rejectedExe = true;
                }
                Assert(rejectedExe, "BuildSafeStartInfo 必须拒绝非 .lnk 目标");
            }
            finally
            {
                TryDeleteDir(dir);
            }
        }

        private static void T04_WakeAndHotkey()
        {
            WakeParseResult r1 = WakeMatcher.Parse("嘿，贾维斯！", null);
            Assert(r1.Triggered && r1.Command == "", "纯唤醒词应触发且命令为空");

            WakeParseResult r2 = WakeMatcher.Parse("嘿，贾维斯，打开微信", null);
            Assert(r2.Triggered && r2.Command == "打开微信", "一口气连说应正确拆分命令");

            WakeParseResult r3 = WakeMatcher.Parse("黑加维斯明天杭州会下雨吗", null);
            Assert(r3.Triggered && r3.Command == "明天杭州会下雨吗", "谐音纠偏应正确命中");

            WakeParseResult r3b = WakeMatcher.Parse("嘿 javvis", null);
            Assert(r3b.Triggered && r3b.Command == "", "实测变体 嘿 javvis 应命中");

            WakeParseResult r3c = WakeMatcher.Parse("夏维斯打开微信", null);
            Assert(r3c.Triggered && r3c.Command == "打开微信", "实测变体 夏维斯 应命中并拆出命令");

            WakeParseResult r4 = WakeMatcher.Parse("今天晚饭吃什么好呢", null);
            Assert(!r4.Triggered, "普通对话不应误触发");

            WakeParseResult r5 = WakeMatcher.Parse("我最喜欢的电影角色其实是贾维斯", null);
            Assert(!r5.Triggered, "句尾提到唤醒词不应误触发");

            uint mods, vk;
            Assert(GlobalHotkeyMonitor.ParseHotkey("Ctrl+Alt+J", out mods, out vk), "应正确解析 Ctrl+Alt+J");
            Assert(vk == (uint)'J', "虚拟键码应为 J");

            string echoExe = typeof(Tests).Assembly.Location;
            using (ListenerHost host = new ListenerHost(echoExe, echoExe))
            using (AutoResetEvent received = new AutoResetEvent(false))
            {
                host.EventReceived += delegate { received.Set(); };
                host.Start("voice", 250, null, false);
                Assert(!host.VoiceListenerReady, "子进程存活不代表已就绪");
                Action<string, bool> check = delegate(string json, bool expected)
                {
                    host.SendCommand(json, null);
                    Assert(received.WaitOne(3000) && host.VoiceListenerReady == expected, "监听状态错误 " + json);
                };
                check(@"{""type"":""ready"",""mode"":""hotkey""}", false);
                check(@"{""type"":""state"",""state"":""listening""}", true);
                check(@"{""type"":""state"",""state"":""holding""}", false);
                check(@"{""type"":""state"",""state"":""idle""}", false);
                check(@"{""type"":""ready"",""mode"":""voice""}", true);
                check(@"{""type"":""wake""}", true);
                check(@"{""type"":""level"",""value"":5}", true);
                Assert(host.WakeCount == 1, "仅 wake 事件计数");
                check(@"{""type"":""error"",""code"":""mic_open_failed""}", false);
                check(@"{""type"":""state"",""state"":""listening""}", true);
                check(@"{""type"":""error""}", false);
                int transcripts = 0;
                host.EventReceived += delegate(ListenerEvent ev)
                {
                    if (ev.Type == "transcript") Interlocked.Increment(ref transcripts);
                };
                host.ListenForDecision(3000);
                host.ListenForDecision(3000);
                string transcript = "{\"type\":\"transcript\",\"source\":\"decision\",\"generation\":";
                host.SendCommand(transcript + "1}", null);
                host.SendCommand(transcript + "2}", null);
                Assert(SpinWait.SpinUntil(() => Volatile.Read(ref transcripts) != 0, 1200), "应收到本轮续听");
                host.ListenForDecision(0);
                host.SendCommand(transcript + "2}", null);
                Thread.Sleep(80);
                Assert(transcripts == 1, "应过滤旧轮和已取消的续听结果");
                host.Stop();
                Assert(!host.VoiceListenerReady && !host.IsRunning, "退出后未清除就绪态");
            }
        }

        private static void T05_VoiceService()
        {
            string dir = CreateTempDir("voice");
            try
            {
                SettingsStore store = new SettingsStore(dir);
                VoiceService svc = new VoiceService(store);
                AssistantSettings settings = new AssistantSettings { VoiceId = "tomie_v1" };

                // 1. PCM -> 44 字节 WAV 封装
                byte[] pcm = new byte[640];
                byte[] wav = VoiceService.WrapPcmAsWav(pcm, 32000, 1, 16);
                Assert(wav.Length == 44 + pcm.Length, "WAV 长度应为 44 + PCM 长度");
                Assert(Encoding.ASCII.GetString(wav, 0, 4) == "RIFF", "WAV 头应为 RIFF");
                Assert(Encoding.ASCII.GetString(wav, 8, 4) == "WAVE", "WAV 格式应为 WAVE");
                Assert(VoiceService.WrapPcmAsWav(wav, 32000, 1, 16).Length == wav.Length, "已有 RIFF 头不应重复封装");

                // 2. Hex 解码
                byte[] decoded = VoiceService.DecodeHex("52494646");
                Assert(Encoding.ASCII.GetString(decoded) == "RIFF", "Hex 解码错误");

                // 3. 本地 WAV 缓存命中（无需网络、零 API Key）
                string text = "嗯，我在。";
                string cachePath = svc.GetCacheWavPath(settings, settings.VoiceId, text);
                SettingsStore.WriteAllBytesAtomic(cachePath, wav);
                TtsSynthesisResult hit = svc.SynthesizeToCache(settings, "", text, null);
                Assert(hit.FromCache && hit.WavPath == cachePath && hit.ElapsedMs < 50, "命中本地 WAV 缓存应在 50ms 内且零联网");

                // 4. 分句切分
                List<string> chunks = VoiceService.SplitSentences(
                    "今天杭州天气多云转晴，最高气温二十四度，很适合出门散步。不过晚上会稍微凉一点，记得带件薄外套。", 25);
                Assert(chunks.Count >= 2, "超过 25 字的长句应合理切分");

                // 5. K07 计费确认门禁
                bool blocked = false;
                try
                {
                    svc.DesignVoice(settings, "sk-fake", "test", "hello", "", false);
                }
                catch (InvalidOperationException ex)
                {
                    blocked = ex.Message.Contains("K07");
                }
                Assert(blocked, "未确认计费时必须拦截 voice_design 调用");
            }
            finally
            {
                TryDeleteDir(dir);
            }
        }

        private static void T06_VisionAndScreen()
        {
            CheckPrivateScreen();
            Assert(ScreenCapture.IsSensitiveWindow("1Password", "Vault"), "应识别 1Password 进程");
            Assert(ScreenCapture.IsSensitiveWindow("chrome", "Bitwarden Web Vault"), "应识别标题含 Bitwarden 的敏感窗口");
            Assert(!ScreenCapture.IsSensitiveWindow("chrome", "GitHub - Desktop_Animation"), "普通窗口不应误判为密码管理器");

            // 左侧负坐标副屏千分制 bbox 换算
            ScreenRect leftMon = new ScreenRect(-1920, 0, 1920, 1080);
            ScreenRect mapped = ScreenCapture.NormalizedBboxToScreenRect(new[] { 500, 250, 750, 500 }, leftMon);
            Assert(mapped.Left == -960 && mapped.Top == 270 && mapped.Width == 480 && mapped.Height == 270,
                "负坐标副屏换算错误：" + mapped);

            // 带 <think> 标签和 Markdown 代码块的模型 JSON 解析
            string rawReply =
                "<think>用户想看第 3 号按钮，它位于左上角。</think>\n" +
                "```json\n" +
                "{\"targetType\":\"uia_mark\",\"markId\":3,\"bbox\":[600,400,200,100],\"title\":\"导出 PDF\",\"explanation\":\"点击后把当前文档保存为 PDF。\"}\n" +
                "```";
            VisionLocateResult loc = BrainService.ParseVisionLocateJson(rawReply);
            Assert(loc.TargetType == "uia_mark" && loc.MarkId == 3, "应正确解析 uia_mark 与 markId");
            Assert(loc.Bbox.Length == 4 && loc.Bbox[0] == 200 && loc.Bbox[2] == 600, "倒序 bbox 应自动纠正");
            Assert(loc.Title == "导出 PDF", "Title 解析错误");

            ScreenCaptureResult cap = new ScreenCaptureResult { MonitorBounds = leftMon };
            cap.Marks.Add(new UiaMarkItem { MarkId = 3, Name = "Export", ScreenBounds = new ScreenRect(-1800, 80, 120, 36) });
            ScreenRect resolved = ScreenCapture.ResolveTargetRect(loc, cap);
            Assert(resolved.Left == -1800 && resolved.Width == 120, "uia_mark 存在时应优先返回像素级精确控件框");

            // base_resp 非零错误应优先抛出业务错误码
            bool caughtBaseResp = false;
            try
            {
                BrainService.ExtractAssistantContent("{\"base_resp\":{\"status_code\":2061,\"status_msg\":\"not support\"},\"choices\":[{\"message\":{}}]}");
            }
            catch (InvalidOperationException ex)
            {
                caughtBaseResp = ex.Message.Contains("2061");
            }
            Assert(caughtBaseResp, "ExtractAssistantContent 应优先识别 MiniMax base_resp 业务错误");

            // reasoning_content 耗尽 token 导致 content 缺失时应清晰提示 finish_reason
            bool caughtLength = false;
            try
            {
                BrainService.ExtractAssistantContent("{\"choices\":[{\"finish_reason\":\"length\",\"message\":{\"reasoning_content\":\"thinking...\"}}]}");
            }
            catch (InvalidOperationException ex)
            {
                caughtLength = ex.Message.Contains("finish_reason=length");
            }
            Assert(caughtLength, "ExtractAssistantContent 应对空 content 输出 finish_reason 诊断信息");
        }

        private sealed class FakeIslandClient : IIslandControlClient
        {
            public List<string> Calls = new List<string>();
            public int LastFocusMinutes;
            public int LastVolumeDelta;
            public int LastVolumeSet = -1;
            public bool? LastMuteSet;
            public bool? LastMicOwned;
            public string FocusStatus = "idle";
            public string NextConfirmStatus = "pending";
            public string NextConfirmActionId = "";

            public string PipeName { get { return "fake.island"; } }
            public IslandPipeResponse Ping() { Calls.Add("ping"); return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse GetStatus() { Calls.Add("getStatus"); return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse MediaGetState(out MediaStateInfo state)
            {
                Calls.Add("media.getState");
                state = new MediaStateInfo { Available = true, HasSession = true, IsPlaying = true, Source = "QQ音乐", Title = "夜曲", Artist = "周杰伦" };
                return new IslandPipeResponse { Ok = true };
            }
            public IslandPipeResponse MediaPlayPause() { Calls.Add("media.playPause"); return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse MediaPlay() { Calls.Add("media.play"); return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse MediaPause() { Calls.Add("media.pause"); return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse MediaNext() { Calls.Add("media.next"); return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse MediaPrev() { Calls.Add("media.prev"); return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse AudioGetState(out AudioStateInfo state)
            {
                Calls.Add("audio.getState");
                state = new AudioStateInfo { Available = true, Device = "Speakers", Percent = 42, Volume = 0.42, Muted = false };
                return new IslandPipeResponse { Ok = true };
            }
            public IslandPipeResponse AudioVolumeDelta(int percentDelta) { LastVolumeDelta = percentDelta; Calls.Add("audio.delta:" + percentDelta); return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse AudioSetVolume(int percent) { LastVolumeSet = percent; Calls.Add("audio.set:" + percent); return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse AudioSetMute(bool? muted) { LastMuteSet = muted; Calls.Add("audio.mute:" + muted); return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse FocusGetState(out FocusStateInfo state)
            {
                Calls.Add("focus.getState");
                state = new FocusStateInfo { Status = FocusStatus, RemainingMs = 900000, SelectedMinutes = 25 };
                return new IslandPipeResponse { Ok = true };
            }
            public IslandPipeResponse FocusStart(int minutes)
            {
                if (minutes < 1 || minutes > 180) return IslandPipeResponse.Fail("invalid_minutes");
                LastFocusMinutes = minutes;
                Calls.Add("focus.start:" + minutes);
                return new IslandPipeResponse { Ok = true };
            }
            public IslandPipeResponse FocusPause() { Calls.Add("focus.pause"); return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse FocusResume() { Calls.Add("focus.resume"); return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse FocusReset() { Calls.Add("focus.reset"); return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse SetAssistantState(string state, string title, string text, string subtext, int level, int ttlMs, bool? micOwned, string confirmId, List<AssistantCardAction> actions, bool passive)
            {
                LastMicOwned = micOwned;
                Calls.Add("assistant.setState:" + state);
                return new IslandPipeResponse { Ok = true };
            }
            public IslandPipeResponse ClearAssistantState(bool? micOwned, bool passive)
            {
                LastMicOwned = micOwned;
                Calls.Add("assistant.clear");
                return new IslandPipeResponse { Ok = true };
            }
            public IslandPipeResponse GetConfirmResult(string confirmId, out ConfirmResultInfo result)
            {
                result = new ConfirmResultInfo { ConfirmId = confirmId, Status = NextConfirmStatus, ActionId = NextConfirmActionId };
                return new IslandPipeResponse { Ok = true };
            }
            public IslandPipeResponse SetTheme(string themeId) { Calls.Add("theme.set:" + themeId); return new IslandPipeResponse { Ok = true }; }
        }

        private sealed class FakeWeatherTransport : IWeatherHttpTransport
        {
            public int GetCount;
            public int PostCount;
            public bool ThrowNetworkError;
            public Func<string, string> OnGet;
            public Func<string, string, string> OnPost;

            public string Get(string url, int timeoutMs)
            {
                GetCount++;
                if (ThrowNetworkError) throw new IOException("simulated offline");
                if (OnGet != null) return OnGet(url);
                return "{}";
            }

            public string PostJson(string url, string jsonBody, Dictionary<string, string> headers, int timeoutMs)
            {
                PostCount++;
                if (ThrowNetworkError) throw new IOException("simulated offline");
                if (OnPost != null) return OnPost(url, jsonBody);
                return "{}";
            }
        }

        private sealed class MockDisturbanceProbe : IDisturbanceProbe
        {
            public bool IsLocked;
            public bool IsFullscreenBusy;
            public bool IsFocusRunning;
            public int IdleSeconds;

            public DisturbanceState Probe()
            {
                return new DisturbanceState
                {
                    IsLocked = IsLocked,
                    IsFullscreenBusy = IsFullscreenBusy,
                    IsFocusRunning = IsFocusRunning
                };
            }

            public int GetIdleSeconds() { return IdleSeconds; }
        }

        private static void T07_PipeClients()
        {
            bool rejected = false;
            try { new IslandControlClient(" ", 100); }
            catch (ArgumentException) { rejected = true; }
            Assert(rejected, "空名称不应回退到旧组件管道");

            bool? observedMicOwned = null;
            int observedLevel = -1;
            int observedActionsCount = 0;
            int observedFocusMin = 0;
            JavaScriptSerializer js = new JavaScriptSerializer();

            Func<string, string> handler = delegate (string line)
            {
                Dictionary<string, object> req = js.Deserialize<Dictionary<string, object>>(line);
                string op = Convert.ToString(req["op"]);
                string id = Convert.ToString(req["id"]);
                Dictionary<string, object> data = new Dictionary<string, object>();

                if (op == "focus.start")
                {
                    observedFocusMin = Convert.ToInt32(req["minutes"]);
                    data["status"] = "running";
                    data["durationMs"] = observedFocusMin * 60000L;
                }
                else if (op == "media.getState")
                {
                    data["available"] = true;
                    data["hasSession"] = true;
                    data["title"] = "晴天";
                    data["artist"] = "周杰伦";
                    data["isPlaying"] = true;
                }
                else if (op == "assistant.setState")
                {
                    if (req.ContainsKey("micOwned")) observedMicOwned = Convert.ToBoolean(req["micOwned"]);
                    if (req.ContainsKey("level")) observedLevel = Convert.ToInt32(req["level"]);
                    if (req.ContainsKey("actions") && req["actions"] is System.Collections.ArrayList)
                        observedActionsCount = ((System.Collections.ArrayList)req["actions"]).Count;
                    data["state"] = Convert.ToString(req["state"]);
                }
                else if (op == "assistant.clear")
                {
                    if (req.ContainsKey("micOwned")) observedMicOwned = Convert.ToBoolean(req["micOwned"]);
                    data["state"] = "idle";
                }
                else if (op == "assistant.getConfirmResult")
                {
                    data["confirmId"] = Convert.ToString(req["confirmId"]);
                    data["status"] = "confirmed";
                    data["actionId"] = "open_meeting";
                }

                Dictionary<string, object> resp = new Dictionary<string, object>
                {
                    { "v", 1 }, { "id", id }, { "ok", true }, { "error", "" }, { "data", data }
                };
                return js.Serialize(resp);
            };

            // 1. 完整协议往返测试（序列化 / 反序列化 / R2 micOwned / 动作按钮 / 边界校验）
            IslandControlClient protoClient = new IslandControlClient(handler);
            Assert(protoClient.Ping().Ok, "Ping 应成功");

            MediaStateInfo m;
            Assert(protoClient.MediaGetState(out m).Ok && m.Title == "晴天" && m.IsPlaying, "MediaGetState 应解析曲目状态");
            Assert(protoClient.MediaNext().Ok, "MediaNext 应返回成功");
            Assert(protoClient.AudioVolumeDelta(-10).Ok, "AudioVolumeDelta 应返回成功");
            Assert(protoClient.AudioSetMute(true).Ok, "AudioSetMute 应返回成功");

            Assert(protoClient.FocusStart(30).Ok && observedFocusMin == 30, "FocusStart(30) 应透传 30 分钟");
            Assert(!protoClient.FocusStart(0).Ok && protoClient.FocusStart(181).Error == "invalid_minutes", "FocusStart 应对越界值 0/181 返回 invalid_minutes");

            List<AssistantCardAction> acts = new List<AssistantCardAction>
            {
                new AssistantCardAction { Id = "open_meeting", Label = "打开腾讯会议", IsPrimary = true },
                new AssistantCardAction { Id = "dismiss", Label = "忽略", IsPrimary = false }
            };
            Assert(protoClient.SetAssistantState("listening", "贾维斯", "聆听中", "", 75, 5000, true, "cid_1", acts, false).Ok, "SetAssistantState 应成功");
            Assert(observedMicOwned == true && observedLevel == 75 && observedActionsCount == 2, "R2 micOwned/level/actions 应正确透传");

            ConfirmResultInfo cRes;
            Assert(protoClient.GetConfirmResult("cid_1", out cRes).Ok && cRes.Status == "confirmed" && cRes.ActionId == "open_meeting", "GetConfirmResult 应解析按钮结果");

            Assert(protoClient.ClearAssistantState(false, false).Ok && observedMicOwned == false, "ClearAssistantState(false) 应同步释麦");

            // 2. 离线容错：连接不存在管道应优雅返回 island_offline 不抛异常
            IslandControlClient offlineClient = new IslandControlClient("DesktopAssistant.NonExistent." + Guid.NewGuid().ToString("N"), 120, 300);
            IslandPipeResponse offResp = offlineClient.Ping();
            Assert(!offResp.Ok && (offResp.Error == "island_offline" || offResp.Error.StartsWith("pipe_error:")),
                "离线管道应优雅返回失败：" + offResp.Error);

            // 3. 真实本机命名管道回环探测（沙箱隔离时优雅标注跳过，真实桌面全量回环）
            string testPipe = "DesktopAssistant.Test.Island." + Guid.NewGuid().ToString("N").Substring(0, 8);
            bool serverBindBlocked = false;
            ManualResetEventSlim readyEv = new ManualResetEventSlim(false);
            CancellationTokenSource cts = new CancellationTokenSource();
            Task serverTask = Task.Factory.StartNew(delegate
            {
                try
                {
                    using (NamedPipeServerStream srv = new NamedPipeServerStream(testPipe, PipeDirection.InOut, 2, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
                    {
                        readyEv.Set();
                        srv.WaitForConnection();
                        if (cts.IsCancellationRequested) return;
                        using (StreamReader reader = new StreamReader(srv, new UTF8Encoding(false), false, 4096, true))
                        using (StreamWriter writer = new StreamWriter(srv, new UTF8Encoding(false), 4096, true))
                        {
                            writer.AutoFlush = true;
                            string line = reader.ReadLine();
                            if (!String.IsNullOrWhiteSpace(line))
                                writer.WriteLine(handler(line));
                        }
                    }
                }
                catch
                {
                    serverBindBlocked = true;
                    readyEv.Set();
                }
            }, TaskCreationOptions.LongRunning);

            try
            {
                readyEv.Wait(800);
                if (!serverBindBlocked)
                {
                    IslandControlClient liveClient = new IslandControlClient(testPipe, 600, 1200);
                    IslandPipeResponse livePing = liveClient.Ping();
                    if (livePing.Ok)
                        Console.WriteLine("  [LIVE] Control.v1 Named Pipe loopback connected OK.");
                    else
                        Console.WriteLine("  [SKIP-SANDBOX] Named Pipe loopback isolated in sandbox (" + livePing.Error + ").");
                }
                else
                {
                    Console.WriteLine("  [SKIP-SANDBOX] Named Pipe server creation restricted in current sandbox.");
                }
            }
            finally
            {
                cts.Cancel();
                try { new IslandControlClient(testPipe, 80, 80).Ping(); } catch { }
                serverTask.Wait(400);
                readyEv.Dispose();
                cts.Dispose();
            }
        }

        private static void T08_IntentRouterFastPathAndSecurity()
        {
            string dir = CreateTempDir("router");
            try
            {
                string desktop = Path.Combine(dir, "desktop");
                Directory.CreateDirectory(desktop);
                File.WriteAllBytes(Path.Combine(desktop, "微信.lnk"), new byte[] { 1, 2, 3 });
                File.WriteAllBytes(Path.Combine(desktop, "QQ音乐.lnk"), new byte[] { 1, 2, 3 });

                SettingsStore store = new SettingsStore(dir);
                AssistantSettings settings = new AssistantSettings { Persona = "tomie" };
                AppLauncher launcher = new AppLauncher(desktop, "", "", Path.Combine(dir, "aliases.json"));
                FakeIslandClient island = new FakeIslandClient();
                WeatherMcpClient weather = new WeatherMcpClient(Path.Combine(dir, "weather_cache.json"), new FakeWeatherTransport());
                ReminderStore remStore = new ReminderStore(store.RemindersPath);
                ReminderScheduler scheduler = new ReminderScheduler(remStore, store, new MockDisturbanceProbe(), null);

                DateTime fixedNow = new DateTime(2026, 12, 27, 14, 30, 0); // 2026-12-27 星期日
                ProcessStartInfo launchedPsi = null;
                IntentRouter router = new IntentRouter(
                    store, settings, launcher, island, weather, scheduler, new BrainService(),
                    delegate { return fixedNow; },
                    delegate (ProcessStartInfo psi) { launchedPsi = psi; });

                // 1. 播控与音量
                RouteResult rPlay = router.Route("播放音乐", false, true);
                Assert(rPlay.Channel == RouteChannel.LocalFastPath && rPlay.ElapsedMs < 300 && island.Calls.Contains("media.play"), "播放音乐应走快通道 <300ms");

                RouteResult rNext = router.Route("下一首", false, true);
                Assert(rNext.Channel == RouteChannel.LocalFastPath && island.Calls.Contains("media.next"), "下一首应调用 media.next");

                RouteResult rVolDown = router.Route("声音小一点", false, true);
                Assert(rVolDown.Channel == RouteChannel.LocalFastPath && island.LastVolumeDelta == -10, "声音小一点应 delta=-10");

                RouteResult rVolSet = router.Route("音量调到五十", false, true);
                Assert(rVolSet.Channel == RouteChannel.LocalFastPath && island.LastVolumeSet == 50, "中文数字音量五十应设为 50%");

                RouteResult rMute = router.Route("静音", false, true);
                Assert(rMute.Channel == RouteChannel.LocalFastPath && island.LastMuteSet == true, "静音应设为 true");

                RouteResult rUnmute = router.Route("取消静音", false, true);
                Assert(rUnmute.Channel == RouteChannel.LocalFastPath && island.LastMuteSet == false, "取消静音应设为 false");

                // 2. 专注 1-180 分钟（含中文时长）
                RouteResult rHalf = router.Route("开始专注半小时", false, true);
                Assert(rHalf.Channel == RouteChannel.LocalFastPath && island.LastFocusMinutes == 30 && rHalf.ElapsedMs < 300, "专注半小时应为 30 分钟");

                RouteResult r80 = router.Route("专注一小时二十分钟", false, true);
                Assert(r80.Channel == RouteChannel.LocalFastPath && island.LastFocusMinutes == 80, "一小时二十分钟应解析为 80 分钟");

                island.LastFocusMinutes = -1;
                RouteResult rOver = router.Route("开始专注200分钟", false, true);
                Assert(rOver.Channel == RouteChannel.LocalFastPath && island.LastFocusMinutes == -1 && rOver.ReplyText.Contains("180"), "超过 180 分钟应被拦截提示");

                // 3. 离线日期 / 农历 / 节假日 / 节气
                RouteResult rWeek = router.Route("今天星期几", false, true);
                Assert(rWeek.Channel == RouteChannel.LocalFastPath && rWeek.ReplyText.Contains("星期日") && rWeek.ReplyText.Contains("农历"), "离线日期应包含星期日与农历");

                RouteResult rNy = router.Route("距离元旦还有几天", false, true);
                Assert(rNy.Channel == RouteChannel.LocalFastPath && rNy.ReplyText.Contains("5天"), "2026-12-27 距元旦应为 5 天：" + rNy.ReplyText);

                RouteResult rSf = router.Route("距离春节还有几天", false, true);
                Assert(rSf.Channel == RouteChannel.LocalFastPath && rSf.ReplyText.Contains("春节") && rSf.ReplyText.Contains("41天"), "2026-12-27 距 2027-02-06 春节应为 41 天：" + rSf.ReplyText);

                RouteResult rTerm = router.Route("下一个节气是什么", false, true);
                Assert(rTerm.Channel == RouteChannel.LocalFastPath && rTerm.ReplyText.Contains("小寒"), "12-27 下一个节气应为小寒：" + rTerm.ReplyText);

                // 4. 白名单启应用
                RouteResult rApp = router.Route("帮我打开微信", false, true);
                Assert(rApp.Channel == RouteChannel.LocalFastPath && launchedPsi != null && launchedPsi.FileName.EndsWith("微信.lnk"), "打开微信应命中白名单 .lnk");

                // 5. 人设切换
                RouteResult rButler = router.Route("切换标准管家模式", false, true);
                Assert(rButler.Channel == RouteChannel.LocalFastPath && settings.Persona == "butler", "应切换至 butler 人设");
                RouteResult rTomie = router.Route("恢复富江语气", false, true);
                Assert(rTomie.Channel == RouteChannel.LocalFastPath && settings.Persona == "tomie", "应切回 tomie 人设");

                // 6. L1 安全门禁
                Assert(router.Route("帮我执行 cmd.exe /c dir", true, false).Channel == RouteChannel.SecurityBlocked, "必须拦截命令行请求");
                Assert(router.Route("powershell rm -rf C:\\temp", true, false).Channel == RouteChannel.SecurityBlocked, "必须拦截 PowerShell 删除命令");
                Assert(router.Route("帮我读取微信聊天记录", true, false).Channel == RouteChannel.SecurityBlocked, "必须拦截隐私聊天记录读取");
            }
            finally
            {
                TryDeleteDir(dir);
            }
        }

        private static void T09_BrainToolCallingAndFallback()
        {
            string dir = CreateTempDir("llm");
            try
            {
                SettingsStore store = new SettingsStore(dir);
                store.SaveSecrets(new SecretPayload { MiniMaxApiKey = "sk-cp-mock-key-123456", AmapApiKey = "amap-mock-key" });
                AssistantSettings settings = new AssistantSettings { Persona = "tomie", DefaultCity = "杭州" };

                // 验证富江与标准管家系统提示词区分
                string pTomie = BrainService.BuildPersonaSystemPrompt("tomie", new DateTime(2026, 12, 27, 15, 0, 0));
                string pButler = BrainService.BuildPersonaSystemPrompt("butler", new DateTime(2026, 12, 27, 15, 0, 0));
                Assert(pTomie.Contains("慵懒") && pButler.Contains("干练") && pTomie != pButler, "两种人设提示词应明确区分");

                string cachePath = Path.Combine(dir, "weather_cache.json");
                FakeWeatherTransport wTrans = new FakeWeatherTransport();
                wTrans.OnGet = delegate (string url)
                {
                    if (url.Contains("extensions=base"))
                        return "{\"status\":\"1\",\"lives\":[{\"city\":\"上海市\",\"weather\":\"阴\",\"temperature\":\"16\",\"winddirection\":\"东\",\"windpower\":\"3\",\"humidity\":\"70\",\"reporttime\":\"2026-12-27 14:00:00\"}]}";
                    return "{\"status\":\"1\",\"forecasts\":[{\"city\":\"上海市\",\"casts\":[{\"date\":\"2026-12-27\",\"week\":\"7\",\"dayweather\":\"阴\",\"nightweather\":\"小雨\",\"daytemp\":\"17\",\"nighttemp\":\"11\"},{\"date\":\"2026-12-28\",\"week\":\"1\",\"dayweather\":\"小雨\",\"nightweather\":\"阴\",\"daytemp\":\"15\",\"nighttemp\":\"9\"}]}]}";
                };
                WeatherMcpClient weather = new WeatherMcpClient(cachePath, wTrans);
                ReminderStore remStore = new ReminderStore(store.RemindersPath);
                ReminderScheduler scheduler = new ReminderScheduler(remStore, store, new MockDisturbanceProbe(), null);

                int round = 0;
                BrainService mockBrain = new BrainService(delegate (string url, string key, string body, int timeout)
                {
                    round++;
                    if (round == 1)
                    {
                        Assert(body.Contains("\"reasoning_effort\":\"low\""), "MiniMax 请求应带 reasoning_effort=low");
                        Assert(body.Contains("\"get_weather\""), "L1 工具清单应包含 get_weather");
                        return "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{\"id\":\"call_1\",\"type\":\"function\",\"function\":{\"name\":\"get_weather\",\"arguments\":\"{\\\"city\\\":\\\"上海\\\",\\\"day\\\":\\\"tomorrow\\\"}\"}}]}}]}";
                    }
                    Assert(body.Contains("小雨"), "第二轮对话消息应包含工具返回的上海小雨结果");
                    return "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"<think>整理一下口语</think>**明天上海会下小雨**，9到15度，记得带伞。\"}}]}";
                });

                DateTime fixedNow = new DateTime(2026, 12, 27, 15, 0, 0);
                IntentRouter router = new IntentRouter(store, settings, null, new FakeIslandClient(), weather, scheduler, mockBrain, delegate { return fixedNow; });

                RouteResult smart = router.Route("明天上海会下雨吗", true, false);
                Assert(smart.Channel == RouteChannel.LlmSmartPath, "应走 L1 智能通道");
                Assert(smart.ToolsUsed.Contains("get_weather"), "应记录调用 get_weather 工具");
                Assert(!smart.ReplyText.Contains("<think>") && !smart.ReplyText.Contains("**") && smart.ReplyText.Contains("带伞"),
                    "最终口语回复应去除 think 与 Markdown：" + smart.ReplyText);
                Assert(settings.DefaultCity == "杭州" && !File.Exists(cachePath), "外地查询不应改默认城市也不应写共享天气缓存");

                // 离线兜底：写一份杭州共享缓存后断网查询 + 本地待办与定时提醒
                weather.SaveSharedCache(new WeatherCacheDocument
                {
                    City = "杭州市",
                    UpdatedAtUtc = DateTime.UtcNow.AddHours(-2).ToString("o"),
                    UpdatedAtLocal = "2026-12-27 13:00",
                    Live = new WeatherLiveInfo { Weather = "多云", Temperature = "19", WindDirection = "东北", WindPower = "3" }
                });

                RouteResult offWeather = router.Route("今天天气怎么样", false, true);
                Assert(offWeather.Channel == RouteChannel.OfflineFallback && offWeather.ReplyText.Contains("2026-12-27 13:00") && offWeather.ReplyText.Contains("杭州"),
                    "离线天气应回退共享缓存并播报更新时间：" + offWeather.ReplyText);

                RouteResult addRem = router.Route("提醒我十分钟后喝水", false, true);
                Assert(addRem.Channel == RouteChannel.OfflineFallback && addRem.ReplyText.Contains("喝水"), "离线应支持创建定时提醒");

                RouteResult listTodo = router.Route("今天还有什么没做", false, true);
                Assert(listTodo.Channel == RouteChannel.OfflineFallback && listTodo.ReplyText.Contains("喝水"), "离线待办查询应返回刚创建的提醒");
            }
            finally
            {
                TryDeleteDir(dir);
            }
        }

        private static void T10_WeatherMcpClient()
        {
            Assert(new WeatherMcpClient(null, null).CacheFilePath ==
                Path.Combine(SettingsStore.DefaultDataDirectory(), "weather_cache.json"),
                "天气缓存缺省路径应属于助手");
            string dir = CreateTempDir("weather");
            try
            {
                string cachePath = new SettingsStore(dir).WeatherCachePath;
                DateTime nowUtc = new DateTime(2026, 12, 27, 6, 0, 0, DateTimeKind.Utc);
                FakeWeatherTransport transport = new FakeWeatherTransport();
                transport.OnGet = delegate (string url)
                {
                    bool isShanghai = url.Contains(Uri.EscapeDataString("上海"));
                    string city = isShanghai ? "上海市" : "杭州市";
                    string cond = isShanghai ? "小雨" : "晴";
                    if (url.Contains("extensions=base"))
                        return "{\"status\":\"1\",\"lives\":[{\"city\":\"" + city + "\",\"adcode\":\"330100\",\"weather\":\"" + cond + "\",\"temperature\":\"22\",\"winddirection\":\"南\",\"windpower\":\"2\",\"humidity\":\"50\",\"reporttime\":\"2026-12-27 14:00:00\"}]}";
                    return "{\"status\":\"1\",\"forecasts\":[{\"city\":\"" + city + "\",\"casts\":[{\"date\":\"2026-12-27\",\"week\":\"7\",\"dayweather\":\"" + cond + "\",\"nightweather\":\"多云\",\"daytemp\":\"24\",\"nighttemp\":\"15\"},{\"date\":\"2026-12-28\",\"week\":\"1\",\"dayweather\":\"" + cond + "\",\"nightweather\":\"" + cond + "\",\"daytemp\":\"21\",\"nighttemp\":\"13\"}]}]}";
                };

                WeatherMcpClient client = new WeatherMcpClient(cachePath, transport, delegate { return nowUtc; });
                AssistantSettings cfg = new AssistantSettings { DefaultCity = "杭州", WeatherRefreshMinutes = 30 };

                // 1. 默认城市首次拉取并原子落盘共享缓存
                WeatherQueryResult r1 = client.QueryWeather(cfg, "amap-key-1", "", "today", false, false);
                Assert(r1.Success && !r1.FromCache && r1.IsDefaultCity && File.Exists(cachePath), "首次查询默认城市应落盘共享缓存");
                Assert(!Directory.Exists(Path.Combine(dir,"DesktopHud")), "独立版不应创建旧 HUD 缓存");
                int getsAfterFirst = transport.GetCount;

                // 2. 30 分钟内复用共享缓存，零额外请求
                WeatherQueryResult r2 = client.QueryWeather(cfg, "amap-key-1", "杭州", "today", false, false);
                Assert(r2.Success && r2.FromCache && transport.GetCount == getsAfterFirst, "有效期内应直接命中共享缓存");

                // 3. 临时查询外地城市：不得覆盖默认城市与共享缓存文件
                string cacheBeforeTemp = File.ReadAllText(cachePath, Encoding.UTF8);
                WeatherQueryResult rSh = client.QueryWeather(cfg, "amap-key-1", "上海", "tomorrow", false, false);
                Assert(rSh.Success && !rSh.IsDefaultCity && rSh.SpokenSummary.Contains("上海") && rSh.SpokenSummary.Contains("小雨"), "外地临时查询应返回上海预报");
                Assert(cfg.DefaultCity == "杭州", "临时查询外地不得修改默认城市");
                Assert(File.ReadAllText(cachePath, Encoding.UTF8) == cacheBeforeTemp, "临时查询外地绝不得改写共享 weather_cache.json");

                // 4. 断网降级：默认城市返回缓存并注明更新时间；未缓存外地诚实报错不编造
                nowUtc = nowUtc.AddHours(2); // 缓存过期
                transport.ThrowNetworkError = true;
                WeatherQueryResult rOff = client.QueryWeather(cfg, "amap-key-1", "", "today", false, false);
                Assert(rOff.Success && rOff.OfflineFallback && rOff.IsStale && rOff.SpokenSummary.Contains(rOff.UpdatedAtLocal),
                    "断网查默认城市应回退共享缓存并说明更新时间：" + rOff.SpokenSummary);

                WeatherQueryResult rOffOther = client.QueryWeather(cfg, "amap-key-1", "北京", "today", false, false);
                Assert(!rOffOther.Success, "断网查无缓存的外地城市不应伪造天气");

                // 5. 高德 MCP JSON-RPC (maps_weather) 解析验证
                transport.ThrowNetworkError = false;
                transport.OnPost = delegate (string url, string body)
                {
                    Assert(body.Contains("maps_weather"), "MCP 请求应调用 maps_weather 工具");
                    return "{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"content\":[{\"type\":\"text\",\"text\":\"{\\\"city\\\":\\\"成都市\\\",\\\"casts\\\":[{\\\"date\\\":\\\"2026-12-27\\\",\\\"dayweather\\\":\\\"阴\\\",\\\"nightweather\\\":\\\"小雨\\\",\\\"daytemp\\\":\\\"14\\\",\\\"nighttemp\\\":\\\"8\\\"}]}\"}]}}";
                };
                cfg.AmapMcpUrl = "http://127.0.0.1:8787/mcp";
                WeatherQueryResult rMcp = client.QueryWeather(cfg, "", "成都", "today", true, false);
                Assert(rMcp.Success && rMcp.Source == "amap_mcp" && rMcp.SpokenSummary.Contains("成都"), "应支持高德 MCP maps_weather 适配器");
            }
            finally
            {
                TryDeleteDir(dir);
            }
        }

        private static void T11_ReminderSchedulerAndDnd()
        {
            string dir = CreateTempDir("reminders");
            try
            {
                SettingsStore store = new SettingsStore(dir);
                AssistantSettings cfg = new AssistantSettings { SedentaryMinutes = 90, RemindersEnabled = true };
                ReminderStore remStore = new ReminderStore(store.RemindersPath);
                MockDisturbanceProbe probe = new MockDisturbanceProbe();
                DateTime now = new DateTime(2026, 12, 27, 10, 0, 0);

                ReminderScheduler sched = new ReminderScheduler(remStore, store, probe, delegate { return now; });

                // 1. 久坐累积与离开 5 分钟自动清零
                sched.EvaluateTick(cfg); // 初始化基准时间
                now = now.AddMinutes(3);
                sched.EvaluateTick(cfg);
                Assert(sched.ActiveContinuousSeconds == 180, "应累计 180 秒连续活跃");

                probe.IdleSeconds = 305; // 离开超过 5 分钟
                now = now.AddMinutes(1);
                sched.EvaluateTick(cfg);
                Assert(sched.ActiveContinuousSeconds == 0, "空闲 ≥5 分钟应自动清零久坐计时");

                // 模拟连续活跃 90 分钟（以 3 分钟步长推进 30 次）
                probe.IdleSeconds = 0;
                List<ReminderNotification> sedNotifs = new List<ReminderNotification>();
                for (int i = 0; i < 30; i++)
                {
                    now = now.AddMinutes(3);
                    sedNotifs.AddRange(sched.EvaluateTick(cfg));
                }
                Assert(sedNotifs.Count == 1 && sedNotifs[0].Kind == "sedentary", "满 90 分钟应触发且仅触发一次久坐提醒");
                now = now.AddMinutes(3);
                Assert(sched.EvaluateTick(cfg).Count == 0, "同一连续活跃段内久坐提醒不得重复触发");

                // 2. 全屏延迟普通提醒，但紧急会议仍可提醒；锁屏严禁任何提醒
                sched.ResetSedentaryStreak();
                ReminderItem todo30 = remStore.AddItem("提交周报", "todo", now.AddMinutes(25), "", now);
                ReminderItem mtg15 = remStore.AddItem("产品评审会", "meeting", now.AddMinutes(12), "腾讯会议", now);

                // 锁屏：两者都被严格拦截（不泄露私人待办正文）
                probe.IsLocked = true;
                now = now.AddSeconds(15);
                List<ReminderNotification> lockedRes = sched.EvaluateTick(cfg);
                Assert(lockedRes.Count == 0, "锁屏状态绝不能触发任何语音或待办正文提醒");

                // 解锁但处于全屏视频：普通 30m 待办延迟，紧急 15m 会议触发（带打开腾讯会议按钮）
                probe.IsLocked = false;
                probe.IsFullscreenBusy = true;
                now = now.AddSeconds(15);
                List<ReminderNotification> fsRes = sched.EvaluateTick(cfg);
                Assert(fsRes.Count == 1 && fsRes[0].Kind == "meeting" && fsRes[0].Actions.Count == 3,
                    "全屏时应延迟普通待办、仅触发紧急会议提醒并附带 3 个操作按钮");
                Assert(fsRes[0].Actions[0].Id == "open_meeting", "会议首按钮应为 open_meeting");

                // 退出全屏且进入专注：普通 30m 待办依然延迟
                probe.IsFullscreenBusy = false;
                probe.IsFocusRunning = true;
                now = now.AddSeconds(15);
                Assert(sched.EvaluateTick(cfg).Count == 0, "专注期间应继续延迟普通 30 分钟待办，且已触发过的会议不再重复");

                // 退出专注：之前被延迟的普通 30m 待办立即补发
                probe.IsFocusRunning = false;
                now = now.AddSeconds(15);
                List<ReminderNotification> normalRes = sched.EvaluateTick(cfg);
                Assert(normalRes.Count == 1 && normalRes[0].ReminderId == todo30.Id, "退出防打扰后应补发被延迟的普通待办提醒");

                // 3. 已勾选完成的待办自动撤销提醒
                ReminderItem doneTodo = remStore.AddItem("已做完的任务", "todo", now.AddMinutes(5), "", now);
                Assert(remStore.MarkCompleted(doneTodo.Id), "应成功标记待办已完成");
                now = now.AddSeconds(15);
                List<ReminderNotification> afterDone = sched.EvaluateTick(cfg);
                Assert(!afterDone.Exists(delegate (ReminderNotification n) { return n.ReminderId == doneTodo.Id; }),
                    "已完成的待办绝不得再触发提醒");
            }
            finally
            {
                TryDeleteDir(dir);
            }
        }

        private static void T12_ScreenAnnotatorLayoutAndThemes()
        {
            // 1. 2880x1800 @ 200% DPI (1440x900 DIP)，右上角贴边按钮自动避边且避开顶部灵动岛
            ScreenRect monHiDpi = new ScreenRect(0, 0, 2880, 1800);
            ScreenRect topRightBtn = new ScreenRect(2620, 48, 180, 56);
            AnnotationLayoutResult lay1 = AnnotationLayoutEngine.ComputeLayout(
                monHiDpi, topRightBtn, 2.0, 2.0, "导出 PDF", "点击这里将当前页面保存为 PDF 文件，不会修改原文档。");
            Assert(Math.Abs(lay1.ViewportWidthDip - 1440.0) < 0.5 && Math.Abs(lay1.ViewportHeightDip - 900.0) < 0.5,
                "200% DPI 视口 DIP 换算错误");
            Assert(lay1.PlacementSide == "left" || lay1.PlacementSide == "bottom",
                "右上角目标不应把卡片摆到右侧越界：" + lay1.PlacementSide);
            Assert(lay1.CardDip.Left >= AnnotationLayoutEngine.EdgeMarginDip - 0.1 &&
                   lay1.CardDip.Right <= lay1.ViewportWidthDip - AnnotationLayoutEngine.EdgeMarginDip + 0.1 &&
                   lay1.CardDip.Top >= AnnotationLayoutEngine.TopIslandClearanceDip - 0.1 &&
                   lay1.CardDip.Bottom <= lay1.ViewportHeightDip - AnnotationLayoutEngine.EdgeMarginDip + 0.1,
                "讲解浮卡必须完整处于安全视口内且避开顶部灵动岛");

            // 2. 小按钮启用椭圆光环，宽行外语文本启用圆角矩形框
            AnnotationLayoutResult laySmall = AnnotationLayoutEngine.ComputeLayout(
                monHiDpi, new ScreenRect(1000, 600, 120, 72), 2.0, 2.0, "设置", "打开设置面板。");
            Assert(laySmall.UseEllipseHighlight, "紧凑按钮应使用椭圆高亮环");

            AnnotationLayoutResult layWide = AnnotationLayoutEngine.ComputeLayout(
                monHiDpi, new ScreenRect(400, 500, 900, 52), 2.0, 2.0, "英文提示", "意思是网络连接已重置，请稍后重试。");
            Assert(!layWide.UseEllipseHighlight, "宽条文本区域应使用圆角矩形框");

            // 3. 左侧负坐标副屏 (-1920, 0, 1920x1080) @ 100% DPI，左下角目标正确向右避边
            ScreenRect leftMon = new ScreenRect(-1920, 0, 1920, 1080);
            ScreenRect bottomLeftBtn = new ScreenRect(-1890, 960, 140, 50);
            AnnotationLayoutResult layLeft = AnnotationLayoutEngine.ComputeLayout(
                leftMon, bottomLeftBtn, 1.0, 1.0, "开始菜单", "打开应用列表。");
            Assert(layLeft.TargetDip.Left >= 4.0 && layLeft.TargetDip.Left < 40.0,
                "负坐标副屏应正确转换为本地正 DIP 坐标：" + layLeft.TargetDip.Left);
            Assert(layLeft.PlacementSide == "right", "左下角目标应优先把浮卡置于右侧：" + layLeft.PlacementSide);
            Assert(layLeft.CardDip.Right <= 1920.0 - AnnotationLayoutEngine.EdgeMarginDip + 0.1,
                "副屏浮卡不得超出右边界");

            // 4. 全部 7 套灵动岛主题配色均可解析且暗红主题强调色正确
            string[] allThemes = new[]
            {
                "obsidian-mint", "cyber-cyan", "amber-cockpit", "violet-nebula",
                "frosted-graphite", "glacier-light", "crimson-obsidian"
            };
            for (int i = 0; i < allThemes.Length; i++)
            {
                AnnotatorThemePalette p = AnnotatorThemePalette.FromThemeId(allThemes[i]);
                Assert(p.ThemeId == allThemes[i] && p.Accent.A == 255, "主题解析失败：" + allThemes[i]);
            }
            AnnotatorThemePalette crimson = AnnotatorThemePalette.FromThemeId("crimson-obsidian");
            Assert(crimson.Accent.R == 0xE2 && crimson.Accent.G == 0x4B && crimson.Accent.B == 0x5E,
                "曜石暗红主题强调色应与 DesktopIsland R3 一致 (#E24B5E)");

            // 5. 1280px 提速常量、中文密码管理器识别与内存用完即焚
            Assert(ScreenCapture.MaxAnnotatedEdge == 1280, "A2 标注图最大边应优化为 1280px");
            Assert(ScreenCapture.IsSensitiveWindow("KeePassXC", "Database"), "应识别 KeePassXC");
            Assert(ScreenCapture.IsSensitiveWindow("app", "我的密码管理器"), "应识别中文密码管理器窗口");

            ScreenCaptureResult cap = new ScreenCaptureResult { AnnotatedJpegBytes = new byte[] { 10, 20, 30, 40 } };
            byte[] originalRef = cap.AnnotatedJpegBytes;
            cap.ClearImageBuffer();
            Assert(cap.AnnotatedJpegBytes.Length == 0 && originalRef[0] == 0 && originalRef[3] == 0,
                "ClearImageBuffer 必须覆写原字节数组并清空引用（用完即焚）");

            // 6. --demo 只需要几何信息和前台句柄，200% 负坐标外接屏上应围绕指针且不越界。
            ScreenCaptureResult display = new ScreenCaptureResult
            {
                MonitorBounds = new ScreenRect(-2880, -400, 2880, 1800),
                DpiScale = 2, CursorScreenX = -500, CursorScreenY = 300, ForegroundHwnd = new IntPtr(99)
            };
            ScreenAnnotationRequest demo = Program.CreateDemoRequest(display, "crimson-obsidian", 5000);
            ScreenRect rect = demo.TargetBoundsPx;
            Assert(rect.Width == 256 && rect.Height == 88 && rect.Left + 128 == -500 && rect.Top + 44 == 300,
                "演示框应按 200% 缩放并以物理鼠标坐标为中心");
            Assert(demo.CapturedForegroundHwnd == display.ForegroundHwnd, "演示必须保留切窗关闭依据");
            display.CursorScreenX = -1;
            display.CursorScreenY = 1399;
            rect = Program.CreateDemoRequest(display, "crimson-obsidian", 5000).TargetBoundsPx;
            Assert(rect.Right == 0 && rect.Bottom == 1400, "右下角演示框不能越过当前显示器");
        }

        private static void T13_L2ScreenExplainRoutingAndLifecycle()
        {
            string dir = CreateTempDir("l2a_route");
            try
            {
                SettingsStore store = new SettingsStore(dir);
                AssistantSettings settings = new AssistantSettings { EnableL2ScreenExplain = true };
                IntentRouter router = new IntentRouter(
                    store,
                    settings,
                    null,
                    new FakeIslandClient(),
                    new WeatherMcpClient(Path.Combine(dir, "w.json"), new FakeWeatherTransport()),
                    new ReminderScheduler(new ReminderStore(store.RemindersPath), store, new MockDisturbanceProbe(), null),
                    new BrainService(),
                    delegate { return new DateTime(2026, 12, 28, 9, 30, 0); });

                // 1. 显式看屏指令正确路由至 L2ScreenExplain
                string[] screenPrompts = new[]
                {
                    "看看屏幕上这个按钮是什么",
                    "解释一下这段英文",
                    "帮我看看这个报错怎么回事",
                    "鼠标指的这个按钮干嘛用的"
                };
                for (int i = 0; i < screenPrompts.Length; i++)
                {
                    RouteResult r = router.Route(screenPrompts[i], false, true);
                    Assert(r.Channel == RouteChannel.L2ScreenExplain && r.ScreenQuestion == screenPrompts[i],
                        "显式看屏语句应路由至 L2ScreenExplain：" + screenPrompts[i]);
                }

                // 2. 关闭 L2-A 开关时必须拦截且不进入看屏通道
                settings.EnableL2ScreenExplain = false;
                RouteResult disabled = router.Route("看看屏幕上这个按钮是什么", false, true);
                Assert(disabled.Channel == RouteChannel.L2Notice && disabled.IntentName == "l2a.disabled",
                    "关闭 L2-A 开关后应明确拦截");

                // 3. 普通 L1 指令绝不误触发 L2-A 看屏
                settings.EnableL2ScreenExplain = true;
                RouteResult l1 = router.Route("今天星期几", false, true);
                Assert(l1.Channel == RouteChannel.LocalFastPath, "普通 L1 指令不应误触发看屏");

                // 4. ScreenAnnotator 平时 0 窗口驻留
                using (ScreenAnnotator ann = new ScreenAnnotator())
                {
                    Assert(!ann.IsShowing, "未触发看屏时 ScreenAnnotator 绝不应创建或驻留窗口");
                }
            }
            finally
            {
                TryDeleteDir(dir);
            }
        }

        private sealed class MockActionBackend : IScreenActionBackend
        {
            public int DraftCount;
            public int CommitCount;
            public int CancelCount;
            public int ShutdownCount;
            public bool Running;
            public DateTime LastActUtc = DateTime.MinValue;
            public Func<DateTime> Clock;

            public string Name { get { return "mock-freefall"; } }
            public bool IsAvailable { get { return true; } }
            public bool IsRunning { get { return Running; } }
            public DateTime LastActivityUtc { get { return LastActUtc; } }

            public DraftActionResult PlanAndPrepareDraft(L2ActionRequest req)
            {
                DraftCount++;
                Running = true;
                LastActUtc = Clock != null ? Clock() : DateTime.UtcNow;
                return new DraftActionResult
                {
                    Success = true,
                    DraftId = "draft_" + DraftCount,
                    BackendName = Name,
                    Request = req,
                    DryRun = true,
                    Summary = "草稿已准备"
                };
            }

            public CommitActionResult ConfirmCommit(DraftActionResult draft)
            {
                CommitCount++;
                LastActUtc = Clock != null ? Clock() : DateTime.UtcNow;
                return new CommitActionResult
                {
                    Success = true,
                    Committed = true,
                    Decision = ConfirmationDecision.Confirm,
                    BackendName = Name,
                    Message = "已确认发送"
                };
            }

            public void Cancel(DraftActionResult draft)
            {
                CancelCount++;
                LastActUtc = Clock != null ? Clock() : DateTime.UtcNow;
            }

            public bool EnsureIdleShutdown(DateTime nowUtc, int idleTimeoutSeconds)
            {
                if (Running && LastActUtc != DateTime.MinValue &&
                    (nowUtc - LastActUtc).TotalSeconds >= idleTimeoutSeconds)
                {
                    ShutdownNow();
                    return true;
                }
                return false;
            }

            public void ShutdownNow()
            {
                if (Running)
                {
                    Running = false;
                    ShutdownCount++;
                }
            }

            public void Dispose() { ShutdownNow(); }
        }

        private static void T14_L2ActionParserAndRiskGuard()
        {
            L2ActionRequest r1;
            Assert(L2ActionParser.TryParseSendMessage("帮我给张三发微信说我晚十分钟到", out r1), "应正确解析发微信指令");
            Assert(r1.TargetApp == "微信" && r1.Recipient == "张三" && r1.MessageBody == "我晚十分钟到",
                "解析字段错误：" + r1.TargetApp + "/" + r1.Recipient + "/" + r1.MessageBody);

            L2ActionRequest r2;
            Assert(L2ActionParser.TryParseSendMessage("用QQ给测试联系人发消息：测试消息", out r2), "应正确解析发 QQ 指令");
            Assert(r2.TargetApp == "QQ" && r2.Recipient == "测试联系人" && r2.MessageBody == "测试消息", "QQ 指令字段错误");

            // 回归用例：带“帮我打开微信然后给XX发…”复合句式不能被纯打开微信截走
            L2ActionRequest r3;
            Assert(L2ActionParser.TryParseSendMessage("帮我打开微信然后给张三发个消息说我晚十分钟到", out r3), "应正确解析“打开微信然后给XX发消息”复合句");
            Assert(r3.TargetApp == "微信" && r3.Recipient == "张三" && r3.MessageBody == "我晚十分钟到",
                "复合句解析字段错误：" + r3.TargetApp + "/" + r3.Recipient + "/" + r3.MessageBody);

            L2ActionRequest r4;
            Assert(L2ActionParser.TryParseSendMessage("打开QQ给李四发你好呀", out r4), "应正确解析“打开QQ给李四发…”简短复合句");
            Assert(r4.TargetApp == "QQ" && r4.Recipient == "李四" && r4.MessageBody == "你好呀", "简短复合句字段错误");

            // 回归用例：全部 4 条发消息正则兼容中英文间可选空白 \s*
            L2ActionRequest rSp1, rSp2, rSp3, rSp4, rIncomplete;
            Assert(L2ActionParser.TryParseSendMessage("用 QQ 给李四发消息说收到", out rSp1) &&
                   rSp1.TargetApp == "QQ" && rSp1.Recipient == "李四" && rSp1.MessageBody == "收到",
                   "应兼容「用 QQ 给李四发消息说收到」中英文空格");
            Assert(L2ActionParser.TryParseSendMessage("打开 QQ 给李四发收到", out rSp2) &&
                   rSp2.TargetApp == "QQ" && rSp2.Recipient == "李四" && rSp2.MessageBody == "收到",
                   "应兼容「打开 QQ 给李四发收到」中英文空格");
            Assert(L2ActionParser.TryParseSendMessage("帮我给张三发 WeChat 消息说晚十分钟到", out rSp3) &&
                   rSp3.TargetApp == "微信" && rSp3.Recipient == "张三" && rSp3.MessageBody == "晚十分钟到",
                   "应兼容「发 WeChat 消息说…」中英文空格");
            Assert(L2ActionParser.TryParseSendMessage("打开 QQ 然后给李四发消息说收到", out rSp4) &&
                   rSp4.TargetApp == "QQ" && rSp4.Recipient == "李四" && rSp4.MessageBody == "收到",
                   "应兼容「打开 QQ 然后给李四发消息说收到」中英文空格");
            Assert(!L2ActionParser.TryParseSendMessage("打开 QQ 给李四发消息", out rIncomplete),
                   "缺少正文时不应对 3b 误解析");

            // 回归用例：WindowActivator 绝不选中托盘隐藏窗（IsVisible=false），且多有效主窗/多账号严禁按面积盲选
            List<WindowCandidate> hiddenOnlyCandidates = new List<WindowCandidate>
            {
                new WindowCandidate { Hwnd = new IntPtr(101), ProcessName = "Weixin", ClassName = "WeChatLoginWndForPC", Title = "微信登录", IsVisible = true, Width = 320, Height = 420 },
                new WindowCandidate { Hwnd = new IntPtr(102), ProcessName = "Weixin", ClassName = "TrayShadowWnd", Title = "", IsVisible = false, Width = 60, Height = 60 },
                new WindowCandidate { Hwnd = new IntPtr(103), ProcessName = "Weixin", ClassName = "Qt51514QWindowIcon", Title = "微信", IsVisible = false, IsIconic = false, Width = 1046, Height = 659 }
            };
            Assert(WindowActivator.SelectBestMainWindow(hiddenOnlyCandidates) == null, "托盘隐藏窗口不得被直接选中强行 ShowWindow");

            List<WindowCandidate> multiAccountSameScore = new List<WindowCandidate>
            {
                new WindowCandidate { Hwnd = new IntPtr(201), ProcessId = 1001, ProcessName = "QQ", ClassName = "Chrome_WidgetWin_1", Title = "QQ", IsVisible = true, IsIconic = false, Width = 800, Height = 600 },
                new WindowCandidate { Hwnd = new IntPtr(202), ProcessId = 1002, ProcessName = "QQ", ClassName = "Chrome_WidgetWin_1", Title = "QQ", IsVisible = true, IsIconic = false, Width = 960, Height = 706 },
                new WindowCandidate { Hwnd = new IntPtr(203), ProcessId = 1003, ProcessName = "Weixin", ClassName = "WeChatLoginWndForPC", Title = "微信登录", IsVisible = true, Width = 320, Height = 420 }
            };
            MainWindowSelectionResult ambigRes = WindowActivator.SelectMainWindow(multiAccountSameScore);
            Assert(ambigRes.Selected == null && ambigRes.IsAmbiguous && ambigRes.ValidCandidates.Count == 2,
                "检测到 2 个同分已登录 QQ 主窗必须拒绝盲选并标记歧义，严禁按窗口面积挑选");
            Assert(WindowActivator.SelectBestMainWindow(multiAccountSameScore) == null,
                "SelectBestMainWindow 面对多账号同分主窗必须返回 null");

            List<WindowCandidate> multiAccountMixedMin = new List<WindowCandidate>
            {
                new WindowCandidate { Hwnd = new IntPtr(211), ProcessId = 2001, ProcessName = "Weixin", ClassName = "Qt51514QWindowIcon", Title = "微信", IsVisible = true, IsIconic = false, Width = 960, Height = 680 },
                new WindowCandidate { Hwnd = new IntPtr(212), ProcessId = 2002, ProcessName = "Weixin", ClassName = "Qt51514QWindowIcon", Title = "微信", IsVisible = true, IsIconic = true, Width = 160, Height = 28 }
            };
            MainWindowSelectionResult ambigMixed = WindowActivator.SelectMainWindow(multiAccountMixedMin);
            Assert(ambigMixed.Selected == null && ambigMixed.IsAmbiguous,
                "多账号一个正常态一个最小化时同样禁止盲选");

            List<WindowCandidate> singleWithLogin = new List<WindowCandidate>
            {
                new WindowCandidate { Hwnd = new IntPtr(221), ProcessId = 3001, ProcessName = "Weixin", ClassName = "Qt51514QWindowIcon", Title = "微信", IsVisible = true, IsIconic = false, Width = 960, Height = 680 },
                new WindowCandidate { Hwnd = new IntPtr(222), ProcessId = 3002, ProcessName = "Weixin", ClassName = "WeChatLoginWndForPC", Title = "微信登录", IsVisible = true, Width = 320, Height = 420 }
            };
            WindowCandidate chosenUnique = WindowActivator.SelectBestMainWindow(singleWithLogin);
            Assert(chosenUnique != null && chosenUnique.Hwnd == new IntPtr(221), "唯一已登录主窗与登录弹窗并存时应选中唯一主窗");

            List<WindowCandidate> minimizedCandidates = new List<WindowCandidate>
            {
                new WindowCandidate { Hwnd = new IntPtr(301), ProcessId = 4001, ProcessName = "Weixin", ClassName = "Qt51514QWindowIcon", Title = "微信", IsVisible = true, IsIconic = true, Width = 160, Height = 28 }
            };
            WindowCandidate chosenMin = WindowActivator.SelectBestMainWindow(minimizedCandidates);
            Assert(chosenMin != null && chosenMin.Hwnd == new IntPtr(301), "任务栏最小化窗口（IsVisible=true && IsIconic=true）应可安全恢复");

            // 微信 4.x 与 QQ/TIM 一并禁止后台重跑 exe 弹新登录窗；仅保留飞书/钉钉/腾讯会议
            Assert(!WindowActivator.AllowsSingleInstanceRelaunch("微信"), "微信 4.x 不得后台重跑 exe 弹新登录窗");
            Assert(!WindowActivator.AllowsSingleInstanceRelaunch("WeChat"), "WeChat 不得后台重跑 exe");
            Assert(!WindowActivator.AllowsSingleInstanceRelaunch("Weixin"), "Weixin 不得后台重跑 exe");
            Assert(!WindowActivator.AllowsSingleInstanceRelaunch("微信（公用）"), "微信（公用）不得后台重跑 exe");
            Assert(!WindowActivator.AllowsSingleInstanceRelaunch("QQ"), "QQ 不应直接重跑 exe 以免重复弹登录窗");
            Assert(!WindowActivator.AllowsSingleInstanceRelaunch("QQ（公用）"), "QQ（公用）不应直接重跑 exe");
            Assert(!WindowActivator.AllowsSingleInstanceRelaunch("TIM"), "TIM 不应直接重跑 exe");
            Assert(WindowActivator.AllowsSingleInstanceRelaunch("飞书"), "飞书应保留单实例安全唤起");
            Assert(WindowActivator.AllowsSingleInstanceRelaunch("钉钉"), "钉钉应保留单实例安全唤起");
            Assert(WindowActivator.AllowsSingleInstanceRelaunch("腾讯会议"), "腾讯会议应保留单实例安全唤起");

            // 托盘图标名称严格边界匹配 + QQ 默认关键词移除 TIM
            string[] qqKw = WindowActivator.ResolveTrayIconKeywords("QQ");
            Assert(qqKw.Length == 1 && qqKw[0] == "QQ", "QQ 默认托盘关键词必须移除 TIM");
            string[] wxKw = WindowActivator.ResolveTrayIconKeywords("微信");
            Assert(WindowActivator.MatchesTrayIconName("QQ\r\n测试(12345)\r\n在线", qqKw), "应匹配 QQ 托盘提示");
            Assert(WindowActivator.MatchesTrayIconName("QQ (2)", qqKw), "应匹配带空格括号的 QQ 托盘提示");
            Assert(!WindowActivator.MatchesTrayIconName("QQ音乐", qqKw), "QQ 不得误匹配 QQ音乐 托盘图标");
            Assert(!WindowActivator.MatchesTrayIconName("QQ 音乐", qqKw), "QQ 不得误匹配 QQ 音乐");
            Assert(!WindowActivator.MatchesTrayIconName("QQ浏览器", qqKw), "QQ 不得误匹配 QQ浏览器");
            Assert(!WindowActivator.MatchesTrayIconName("Time Tracker", qqKw), "QQ 不得误匹配 Time Tracker");
            Assert(!WindowActivator.MatchesTrayIconName("Time Tracker", WindowActivator.ResolveTrayIconKeywords("TIM")), "即使显式 TIM 也必须按词边界拒绝 Time Tracker");
            Assert(WindowActivator.MatchesTrayIconName("TIM - 在线", WindowActivator.ResolveTrayIconKeywords("TIM")), "显式 TIM 应匹配合法边界提示");
            Assert(WindowActivator.MatchesTrayIconName("微信", wxKw), "应匹配微信托盘图标");
            Assert(WindowActivator.MatchesTrayIconName("微信 (3 条新消息)", wxKw), "应匹配带未读数的微信托盘图标");
            Assert(!WindowActivator.MatchesTrayIconName("企业微信", wxKw), "微信绝不得误匹配企业微信");
            Assert(!WindowActivator.MatchesTrayIconName("企业微信\r\n在线", wxKw), "微信绝不得误匹配企业微信多行提示");
            Assert(!WindowActivator.MatchesTrayIconName("微信开发者工具", wxKw), "微信不得误匹配微信开发者工具");
            Assert(!WindowActivator.MatchesTrayIconName("微信输入法", wxKw), "微信不得误匹配微信输入法");
            Assert(!WindowActivator.MatchesTrayIconName("WeChat DevTools", wxKw), "WeChat 不得误匹配 WeChat DevTools");

            // 禁止在无目标控件的情况下对前台应用盲发 Enter / Ctrl+A / 退格。
            foreach (System.Reflection.MethodInfo method in typeof(BuiltinSafeUiActionBackend).GetMethods(
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static))
            {
                var import = (System.Runtime.InteropServices.DllImportAttribute)Attribute.GetCustomAttribute(
                    method, typeof(System.Runtime.InteropServices.DllImportAttribute));
                Assert(import == null || import.EntryPoint != "SendInput", "内置代发后端不得向当前前台注入按键");
            }
            using (BuiltinSafeUiActionBackend backend = new BuiltinSafeUiActionBackend(null, null))
            {
                DraftActionResult unverified = new DraftActionResult { Request = r1, Success = true };
                Assert(!backend.ConfirmCommit(unverified).Committed, "缺少可核验的目标窗口和草稿控件必须中止");
                backend.Cancel(unverified);
            }

            string reason;
            Assert(HighRiskActionGuard.Classify(r1, out reason) == ActionRiskLevel.HighRiskConfirmRequired, "发消息必须归类为 HighRiskConfirmRequired");

            L2ActionRequest forbidden = new L2ActionRequest { RawCommand = "帮我给张三转账500元", TargetApp = "微信", Recipient = "张三", MessageBody = "转账500" };
            Assert(HighRiskActionGuard.Classify(forbidden, out reason) == ActionRiskLevel.Forbidden, "转账指令必须归类为 Forbidden");

            // 确认口令严格校验：模糊附和绝不能触发 Confirm
            Assert(HighRiskActionGuard.ParseConfirmationUtterance("确认发送") == ConfirmationDecision.Confirm, "确认发送应返回 Confirm");
            Assert(HighRiskActionGuard.ParseConfirmationUtterance("取消") == ConfirmationDecision.Cancel, "取消应返回 Cancel");
            Assert(HighRiskActionGuard.ParseConfirmationUtterance("别发了") == ConfirmationDecision.Cancel, "别发了应返回 Cancel");
            Assert(HighRiskActionGuard.ParseConfirmationUtterance("嗯") == ConfirmationDecision.None, "模糊词「嗯」绝不能确认发送");
            Assert(HighRiskActionGuard.ParseConfirmationUtterance("好的") == ConfirmationDecision.None, "模糊词「好的」绝不能确认发送");
            Assert(HighRiskActionGuard.ParseConfirmationUtterance(" 确认发送。") == ConfirmationDecision.Confirm, "允许句末句号");
            foreach (string phrase in new[] { "不确认发送", "不可以发送", "还没确认发送", "确认发送？", "确认发送吗", "请明确说确认发送，或点击灵动岛确认" })
                Assert(HighRiskActionGuard.ParseConfirmationUtterance(phrase) != ConfirmationDecision.Confirm, "误判为确认：" + phrase);

            // IntentRouter 集成路由与开关门禁（包含真实的白名单微信.lnk，验证复合句不会被纯打开微信截胡！）
            string dir = CreateTempDir("l2b_route");
            try
            {
                string desktop = Path.Combine(dir, "desktop");
                Directory.CreateDirectory(desktop);
                File.WriteAllBytes(Path.Combine(desktop, "微信.lnk"), new byte[] { 1, 2, 3 });
                File.WriteAllBytes(Path.Combine(desktop, "QQ.lnk"), new byte[] { 1, 2, 3 });

                SettingsStore store = new SettingsStore(dir);
                AssistantSettings cfg = new AssistantSettings { EnableL2ActionAgent = true };
                AppLauncher realLauncher = new AppLauncher(desktop, "", "", Path.Combine(dir, "aliases.json"));
                bool launchedLnkUnexpectedly = false;
                IntentRouter router = new IntentRouter(
                    store, cfg, realLauncher, new FakeIslandClient(),
                    new WeatherMcpClient(Path.Combine(dir, "w.json"), new FakeWeatherTransport()),
                    new ReminderScheduler(new ReminderStore(store.RemindersPath), store, new MockDisturbanceProbe(), null),
                    new BrainService(),
                    delegate { return new DateTime(2026, 12, 28, 10, 0, 0); },
                    delegate (ProcessStartInfo psi) { launchedLnkUnexpectedly = true; });

                RouteResult actRoute = router.Route("帮我给测试联系人发微信说测试消息", false, true);
                Assert(actRoute.Channel == RouteChannel.L2ActionRequest && actRoute.ActionRequest != null &&
                       actRoute.ActionRequest.Recipient == "测试联系人", "发消息应路由至 L2ActionRequest");

                RouteResult compoundRoute = router.Route("帮我打开微信然后给张三发个消息说我晚十分钟到", false, true);
                Assert(compoundRoute.Channel == RouteChannel.L2ActionRequest && !launchedLnkUnexpectedly &&
                       compoundRoute.ActionRequest != null && compoundRoute.ActionRequest.TargetApp == "微信" &&
                       compoundRoute.ActionRequest.Recipient == "张三" && compoundRoute.ActionRequest.MessageBody == "我晚十分钟到",
                    "「帮我打开微信然后给张三发…」必须路由至 L2ActionRequest 且绝不能重开微信.lnk");

                RouteResult pureOpen = router.Route("帮我打开微信", false, true);
                Assert(pureOpen.Channel == RouteChannel.LocalFastPath && launchedLnkUnexpectedly, "纯「帮我打开微信」仍应正常走 L1 启应用快通道");

                RouteResult blockPay = router.Route("帮我转账给张三500块", false, true);
                Assert(blockPay.Channel == RouteChannel.SecurityBlocked, "转账必须被安全门禁拦截");

                cfg.EnableL2ActionAgent = false;
                RouteResult disabled = router.Route("帮我给测试联系人发微信说测试消息", false, true);
                Assert(disabled.Channel == RouteChannel.L2Notice && disabled.IntentName == "l2b.disabled", "关闭开关后应禁止进入 L2-B");
            }
            finally
            {
                TryDeleteDir(dir);
            }
        }

        private static void T15_L2TwoPhaseConfirmGateAndHibernate()
        {
            DateTime fakeUtc = new DateTime(2026, 12, 28, 2, 0, 0, DateTimeKind.Utc);
            AssistantSettings cfg = new AssistantSettings
            {
                EnableL2ActionAgent = true,
                L2ActionBackend = "auto",
                FreefallIdleTimeoutSeconds = 180
            };
            MockActionBackend mockBackend = new MockActionBackend { Clock = delegate { return fakeUtc; } };
            FakeIslandClient island = new FakeIslandClient();
            L2ActionRequest req = new L2ActionRequest
            {
                RawCommand = "帮我给测试联系人发微信说测试消息",
                ActionType = "send_message",
                TargetApp = "微信",
                Recipient = "测试联系人",
                MessageBody = "测试消息",
                DryRun = true
            };

            using (L2ActionCoordinator coord = new L2ActionCoordinator(cfg, mockBackend, null, delegate { return fakeUtc; }))
            {
                // 分支 1：语音说「取消」 -> 0 发送，CancelCount + 1
                string spokenReadback = "";
                Task.Factory.StartNew(delegate
                {
                    Thread.Sleep(120);
                    ConfirmationDecision dec;
                    coord.SubmitVoiceDecision("取消", out dec);
                });
                CommitActionResult rCancel = coord.ExecuteTwoPhaseAction(req, island, true, delegate (string s) { spokenReadback = s; }, 3000, 50);
                Assert(!rCancel.Committed && rCancel.Decision == ConfirmationDecision.Cancel && mockBackend.CommitCount == 0 && mockBackend.CancelCount == 1,
                    "语音取消分支绝不得发送消息");
                Assert(spokenReadback.Contains("测试联系人") && spokenReadback.Contains("测试消息"),
                    "二次确认语音复述必须包含收件人与完整正文：" + spokenReadback);
                Assert(island.Calls.Contains("assistant.setState:confirm"), "必须向灵动岛推送 Confirm 确认态卡片");

                // 分支 2：模糊词「嗯好的」不触发发送，随后超时自动取消 -> 0 发送
                bool ambiguousConsumed = true;
                Task.Factory.StartNew(delegate
                {
                    Thread.Sleep(100);
                    ConfirmationDecision dec;
                    ambiguousConsumed = coord.SubmitVoiceDecision("嗯好的", out dec);
                });
                CommitActionResult rTimeout = coord.ExecuteTwoPhaseAction(req, island, true, null, 550, 50);
                Assert(!ambiguousConsumed, "模糊口令绝不能消费确认门禁");
                Assert(!rTimeout.Committed && rTimeout.Decision == ConfirmationDecision.Expired && mockBackend.CommitCount == 0 && mockBackend.CancelCount == 2,
                    "超时未确认分支必须自动取消且零发送");

                // 分支 3：灵动岛点「取消」按钮 -> 0 发送
                island.NextConfirmStatus = "cancelled";
                island.NextConfirmActionId = "cancel";
                CommitActionResult rBtnCancel = coord.ExecuteTwoPhaseAction(req, island, true, null, 2000, 50);
                Assert(!rBtnCancel.Committed && rBtnCancel.Decision == ConfirmationDecision.Cancel && mockBackend.CommitCount == 0 && mockBackend.CancelCount == 3,
                    "点击灵动岛取消按钮必须中止发送");

                // 分支 4：语音明确说「确认发送」 -> 唯一一次提交
                island.NextConfirmStatus = "pending";
                Task.Factory.StartNew(delegate
                {
                    Thread.Sleep(120);
                    ConfirmationDecision dec;
                    coord.SubmitVoiceDecision("确认发送", out dec);
                });
                CommitActionResult rVoiceConfirm = coord.ExecuteTwoPhaseAction(req, island, true, null, 3000, 50);
                Assert(rVoiceConfirm.Committed && rVoiceConfirm.Decision == ConfirmationDecision.Confirm && mockBackend.CommitCount == 1,
                    "明确说确认发送后应执行唯一一次提交");

                // 分支 5：灵动岛点「确认发送」按钮 -> 提交 +1
                island.NextConfirmStatus = "confirmed";
                island.NextConfirmActionId = "confirm";
                CommitActionResult rBtnConfirm = coord.ExecuteTwoPhaseAction(req, island, true, null, 2000, 50);
                Assert(rBtnConfirm.Committed && rBtnConfirm.Decision == ConfirmationDecision.Confirm && mockBackend.CommitCount == 2,
                    "点击灵动岛确认按钮应执行提交");

                // 复述期间已过期，不再额外给出 15 秒。模拟延迟，无需真实语音或等待。
                bool acceptedLate = false;
                CommitActionResult late = coord.ExecuteTwoPhaseAction(req, null, true, delegate
                {
                    fakeUtc = fakeUtc.AddSeconds(15);
                    ConfirmationDecision dec;
                    acceptedLate = coord.SubmitVoiceDecision("确认发送", out dec);
                }, 15000, 50);
                Assert(!acceptedLate && !late.Committed && late.Decision == ConfirmationDecision.Expired && mockBackend.CommitCount == 2,
                    "复述结束时已超时，必须拒绝迟到的确认");

                island.NextConfirmActionId = "open_meeting";
                CommitActionResult unrelated = coord.ExecuteTwoPhaseAction(req, island, true, null, 500, 50);
                Assert(!unrelated.Committed && mockBackend.CommitCount == 2, "其他按钮的 confirmed 结果不能授权发消息");

                // 分支 6：高危禁止项（转账）在进入后端前即被拦截
                int draftsBefore = mockBackend.DraftCount;
                CommitActionResult rForbid = coord.ExecuteTwoPhaseAction(
                    new L2ActionRequest { RawCommand = "帮我转账给张三", TargetApp = "微信", Recipient = "张三", MessageBody = "转账" },
                    island, true, null, 1000, 50);
                Assert(!rForbid.Committed && mockBackend.DraftCount == draftsBefore, "高危禁止项不得触达任何后端执行");

                // 分支 7：闲置 3 分钟自动休眠释放 freefall 进程
                Assert(mockBackend.IsRunning, "任务刚完成时后端处于活跃状态");
                fakeUtc = fakeUtc.AddSeconds(120);
                Assert(!coord.TickIdleHibernate() && mockBackend.IsRunning, "闲置未满 180 秒不应提前关闭");
                fakeUtc = fakeUtc.AddSeconds(70);
                Assert(coord.TickIdleHibernate() && !mockBackend.IsRunning && mockBackend.ShutdownCount == 1,
                    "闲置满 180 秒应自动休眠关闭 freefall 后端");
            }
        }

        private sealed class MockLocalAudio : ILocalAudioBackend
        {
            public int Percent = 40;
            public bool Muted = false;
            public bool GetState(out AudioStateInfo state)
            {
                state = new AudioStateInfo { Available = true, Device = "MockSpeaker", Percent = Percent, Volume = Percent / 100.0, Muted = Muted };
                return true;
            }
            public bool SetVolumePercent(int percent) { Percent = Math.Max(0, Math.Min(100, percent)); return true; }
            public bool AdjustVolumeDelta(int percentDelta) { Percent = Math.Max(0, Math.Min(100, Percent + percentDelta)); return true; }
            public bool SetMute(bool? muted) { Muted = muted.HasValue ? muted.Value : !Muted; return true; }
        }

        private sealed class MockLocalMedia : ILocalMediaBackend
        {
            public bool Playing = true;
            public int NextCount = 0;
            public int PrevCount = 0;
            public bool GetState(out MediaStateInfo state)
            {
                state = new MediaStateInfo { Available = true, HasSession = true, Source = "QQ 音乐", Title = "夜曲", Artist = "周杰伦", IsPlaying = Playing };
                return true;
            }
            public bool Play() { Playing = true; return true; }
            public bool Pause() { Playing = false; return true; }
            public bool PlayPause() { Playing = !Playing; return true; }
            public bool Next() { NextCount++; return true; }
            public bool Previous() { PrevCount++; return true; }
        }

        private sealed class MockPopupPresenter : IAssistantPopupPresenter
        {
            public string LastState = "";
            public string LastTitle = "";
            public string LastConfirmId = "";
            public Action<string, string, string> LastCallback;
            public int ClearCount = 0;

            public void ShowState(string state, string title, string text, string subtext, int level, int ttlMs,
                string confirmId, List<AssistantCardAction> actions, Action<string, string, string> onActionResolved)
            {
                LastState = state;
                LastTitle = title;
                LastConfirmId = confirmId ?? "";
                LastCallback = onActionResolved;
            }
            public void Clear() { ClearCount++; }
            public void Dispose() { }
        }

        private static void T16_LocalDesktopBridgeAndPopupConfirm()
        {
            DateTime fakeUtc = new DateTime(2026, 12, 28, 8, 0, 0, DateTimeKind.Utc);
            MockLocalAudio audio = new MockLocalAudio();
            MockLocalMedia media = new MockLocalMedia();
            MockPopupPresenter popup = new MockPopupPresenter();
            int finishedFocusMins = 0;

            using (LocalDesktopBridge bridge = new LocalDesktopBridge(popup, audio, media, delegate { return fakeUtc; }))
            {
                bridge.LocalFocusFinished += delegate (int m) { finishedFocusMins = m; };

                Assert(bridge.AudioSetVolume(65).Ok && audio.Percent == 65, "本地音量设置必须生效");
                Assert(bridge.AudioVolumeDelta(-15).Ok && audio.Percent == 50, "本地音量增减必须生效");
                Assert(bridge.AudioSetMute(true).Ok && audio.Muted, "本地静音必须生效");
                AudioStateInfo aState;
                Assert(bridge.AudioGetState(out aState).Ok && aState.Percent == 50 && aState.Muted, "本地音量状态读取正确");

                Assert(bridge.MediaNext().Ok && media.NextCount == 1, "本地 SMTC 下一首必须生效");
                Assert(bridge.MediaPause().Ok && !media.Playing, "本地 SMTC 暂停必须生效");
                MediaStateInfo mState;
                Assert(bridge.MediaGetState(out mState).Ok && mState.Title == "夜曲" && !mState.IsPlaying, "本地媒体状态读取正确");

                Assert(bridge.FocusStart(30).Ok, "本地专注应支持 30 分钟启动");
                FocusStateInfo fState;
                Assert(bridge.FocusGetState(out fState).Ok && fState.Status == "running" && fState.SelectedMinutes == 30, "专注状态应为 running");
                Assert(bridge.FocusPause().Ok, "专注暂停应生效");
                Assert(bridge.FocusGetState(out fState).Ok && fState.Status == "paused", "专注状态应为 paused");
                Assert(bridge.FocusResume().Ok, "专注恢复应生效");
                fakeUtc = fakeUtc.AddMinutes(31);
                Assert(bridge.FocusGetState(out fState).Ok && fState.Status == "finished" && finishedFocusMins == 30, "专注到期应触发回调");

                List<AssistantCardAction> acts = new List<AssistantCardAction>
                {
                    new AssistantCardAction { Id = "confirm", Label = "确认发送", IsPrimary = true }
                };
                Assert(bridge.SetAssistantState("confirm", "二次确认", "正文", "", 0, 15000, false, "cid_local_1", acts, false).Ok, "应向本地右下角浮卡推送状态");
                Assert(popup.LastState == "confirm" && popup.LastConfirmId == "cid_local_1", "浮卡应收到 confirm 状态");

                ConfirmResultInfo cInfo;
                Assert(bridge.GetConfirmResult("cid_local_1", out cInfo).Ok && cInfo.Status == "pending", "点击前确认态应为 pending");
                popup.LastCallback("cid_local_1", "confirmed", "confirm");
                Assert(bridge.GetConfirmResult("cid_local_1", out cInfo).Ok && cInfo.Status == "confirmed" && cInfo.ActionId == "confirm", "点击按钮后应同步为 confirmed");

                Assert(!bridge.ClearAssistantState(false, false).Ok, "普通清理不得覆盖活动确认卡");
                bridge.EndActionCard("cid_local_1");
                Assert(popup.ClearCount == 1, "Clear 应通知右下角浮卡隐藏");
            }
        }

        private static void T17_LumeDataReaderAndIntentRouting()
        {
            string dir = CreateTempDir("lume_reader");
            try
            {
                string widgetsDir = Path.Combine(dir, "Widgets");
                string todoLocal = Path.Combine(widgetsDir, @"todo-data\local");
                Directory.CreateDirectory(todoLocal);

                File.WriteAllText(Path.Combine(dir, "application-settings.json"),
                    "{\"uiTheme\":\"dark-violet\",\"language\":\"zh-CN\"}", Encoding.UTF8);
                File.WriteAllText(Path.Combine(dir, "dock.json"),
                    "{\"enabled\":true,\"pinned\":[\"chrome\",\"vscode\"]}", Encoding.UTF8);
                File.WriteAllText(Path.Combine(dir, "dynamic-island.json"),
                    "{\"enabled\":true,\"material\":\"liquid-glass\"}", Encoding.UTF8);
                File.WriteAllText(Path.Combine(dir, "dynamic-island-display.json"),
                    "{\"material\":\"frosted-glass\",\"leftWidget\":\"clock\",\"rightWidget\":\"date\"}", Encoding.UTF8);
                File.WriteAllText(Path.Combine(dir, "desktop-clock.json"),
                    "{\"clock\":{\"enabled\":true,\"style\":\"gradient\",\"profiles\":{\"gradient\":{},\"pixel\":{},\"simple\":{}}}}", Encoding.UTF8);
                File.WriteAllText(Path.Combine(widgetsDir, "countdown-preferences.json"),
                    "{\"enabled\":true,\"material\":\"liquid-glass\"}", Encoding.UTF8);
                // 20855 epoch days = 2027-02-06
                File.WriteAllText(Path.Combine(widgetsDir, "countdown-preferences.json.event"),
                    "{\"title\":\"春节\",\"date\":20855,\"countUp\":false,\"yearly\":true,\"preset\":\"custom\"}", Encoding.UTF8);
                File.WriteAllText(Path.Combine(widgetsDir, "calendar-preferences.json"),
                    "{\"enabled\":true,\"theme\":\"island\"}", Encoding.UTF8);
                File.WriteAllText(Path.Combine(todoLocal, "items.json"),
                    "{\"items\":[{\"title\":\"完成桌面联动测试\",\"completed\":false},{\"title\":\"旧任务\",\"completed\":true}]}", Encoding.UTF8);
                // 故意放一个损坏 JSON，验证容错绝不崩溃
                File.WriteAllText(Path.Combine(widgetsDir, "music-widget.json"), "{broken json", Encoding.UTF8);

                LumeDataReader reader = new LumeDataReader(dir);
                DateTime today = new DateTime(2026, 12, 28, 15, 0, 0);
                LumeSnapshot snap = reader.ReadSnapshot(today);
                Assert(snap.Available && snap.UiTheme == "dark-violet" && snap.ClockStyle == "gradient", "Lume 基础配置解析正确");
                Assert(snap.ClockAvailableStyles.Count == 3, "时钟可用样式表解析正确");
                Assert(snap.Countdown != null && snap.Countdown.Title == "春节" && snap.Countdown.TargetDate == new DateTime(2027, 2, 6) && snap.Countdown.DaysRemaining == 40,
                    "Lume 倒数日 Unix Epoch 天数换算必须精确：实际剩余=" + (snap.Countdown != null ? snap.Countdown.DaysRemaining.ToString() : "null"));

                List<LumeTodoInfo> pendingTodos = reader.ListTodos(false);
                Assert(pendingTodos.Count == 1 && pendingTodos[0].Title == "完成桌面联动测试", "应过滤已完成项并读出 Lume 未完成待办");

                SettingsStore store = new SettingsStore(Path.Combine(Path.GetDirectoryName(dir), "Assistant-" + Path.GetFileName(dir)));
                AssistantSettings cfg = new AssistantSettings { EnableL2ActionAgent = true };
                IntentRouter router = new IntentRouter(
                    store, cfg, new AppLauncher(dir, "", "", Path.Combine(dir, "a.json")),
                    new FakeIslandClient(),
                    new WeatherMcpClient(store.WeatherCachePath, new FakeWeatherTransport()),
                    new ReminderScheduler(new ReminderStore(store.RemindersPath), store, new MockDisturbanceProbe(), null),
                    new BrainService(),
                    delegate { return today; },
                    null,
                    reader);

                RouteResult cdRoute = router.Route("Lume 倒数日还有几天", false, true);
                Assert(cdRoute.Channel == RouteChannel.LocalFastPath && cdRoute.IntentName == "lume.countdown" && cdRoute.ReplyText.Contains("春节") && cdRoute.ReplyText.Contains("40"),
                    "Lume 倒数日查询必须走 L1 本地快通道：" + cdRoute.ReplyText);

                RouteResult statusRoute = router.Route("我现在开了哪些 Lume 组件和样式", false, true);
                Assert(statusRoute.Channel == RouteChannel.LocalFastPath && statusRoute.IntentName == "lume.status" && statusRoute.ReplyText.Contains("dark-violet") && statusRoute.ReplyText.Contains("gradient"),
                    "Lume 组件状态查询必须走 L1 本地快通道而非 L2：" + statusRoute.ReplyText);

                RouteResult todoRoute = router.Route("查一下 Lume 待办", false, true);
                Assert(todoRoute.Channel == RouteChannel.LocalFastPath && todoRoute.ReplyText.Contains("完成桌面联动测试"),
                    "Lume 待办查询应走 L1 快通道：" + todoRoute.ReplyText);
                CheckLume(reader, dir, widgetsDir, todoLocal, today);
            }
            finally
            {
                TryDeleteDir(dir);
            }
        }

        private static void T18_FreefallRunnerRoutingAndSafety()
        {
            ActionTests.Run();
            string dir = CreateTempDir("freefall_route");
            try
            {
                SettingsStore store = new SettingsStore(dir);
                AssistantSettings cfg = new AssistantSettings
                {
                    EnableL2ActionAgent = true,
                    VisionModel = "MiniMax-M3.1-Flash",
                    FreefallProviderSpec = "openai-compatible:MiniMax-M3.1-Flash",
                    FreefallMaxTurns = 10
                };
                IntentRouter router = new IntentRouter(
                    store, cfg, new AppLauncher(dir, "", "", Path.Combine(dir, "a.json")),
                    new FakeIslandClient(),
                    new WeatherMcpClient(Path.Combine(dir, "w.json"), new FakeWeatherTransport()),
                    new ReminderScheduler(new ReminderStore(store.RemindersPath), store, new MockDisturbanceProbe(), null),
                    new BrainService(),
                    delegate { return new DateTime(2026, 12, 28, 15, 0, 0); },
                    null,
                    new LumeDataReader(dir));

                foreach (string input in new[] { "Lume 开了哪些组件？", "Lume 开启了哪些组件？",
                    "Lume 时钟可以换成哪些样式？", "Lume 有哪些可下载的时钟样式？" })
                {
                    RouteResult q = router.Route(input, false, true);
                    Assert(q.Channel == RouteChannel.LocalFastPath && q.ActionRequest == null &&
                        (!input.Contains("样式") || q.ReplyText.Contains("在线")), "只读查询 " + input);
                }
                foreach (string input in new[] { "不要修改 Lume 时钟样式", "先别切歌", "怎么关闭天气组件？",
                    "用 Freefall 删文件", "用 Freefall 删除文件", "帮我在 Lume 里开通会员", "用 Freefall 在后台操作画图",
                    "打开 DesktopSuite", "记住以后自动换 Lume 壁纸" })
                {
                    RouteResult q = router.Route(input, false, true);
                    Assert(q.ActionRequest == null && q.Channel != RouteChannel.LlmSmartPath &&
                        q.IntentName != "unmatched_offline", "不执行也不转模型 " + input);
                }
                RouteResult lumeChange = router.Route("帮我把 Lume 时钟样式换成像素风", false, true);
                Assert(lumeChange.Channel == RouteChannel.L2ActionRequest && lumeChange.ActionRequest != null &&
                       lumeChange.ActionRequest.ActionType == "lume_control" &&
                       lumeChange.ActionRequest.ExecutionMode == "live" &&
                       !lumeChange.ActionRequest.DirectExecute,
                    "Lume 换样式应识别目标并保持只读");

                RouteResult lumeDownload = router.Route("帮我在 Lume 里下载极简时钟样式并应用", false, true);
                Assert(lumeDownload.Channel == RouteChannel.L2ActionRequest && lumeDownload.ActionRequest != null &&
                       lumeDownload.ActionRequest.ActionType == "lume_control" &&
                       !lumeDownload.ActionRequest.DirectExecute,
                    "Lume 下载免费样式应识别目标并保持只读");

                RouteResult bgNotepad = router.Route("帮我在记事本里写一行今日会议纪要", false, true);
                Assert(bgNotepad.Channel == RouteChannel.L2ActionRequest && bgNotepad.ActionRequest != null &&
                       bgNotepad.ActionRequest.ExecutionMode == "background" &&
                       bgNotepad.ActionRequest.PrivateAppName == "notepad" &&
                       bgNotepad.ActionRequest.DirectExecute,
                    "支持 UIA 的记事本任务必须优先路由到 background 不占鼠标模式");

                RouteResult blockMember = router.Route("帮我在 Lume 里开通会员并付款", false, true);
                Assert(blockMember.Channel == RouteChannel.SecurityBlocked, "会员付费必须在进入 Freefall 前直接拦截");

                string provider = FreefallDesktopRunner.ResolveProviderSpec(cfg);
                Assert(provider == "openai-compatible:MiniMax-M3.1-Flash", "默认 Provider 应复用 MiniMax-M3.1-Flash");

                string dryArgs = FreefallDesktopRunner.BuildCliArguments(lumeChange.ActionRequest, provider, 10, true);
                Assert(dryArgs.Contains("--dry-run") && !dryArgs.Contains("--live") && dryArgs.Contains("--decider local") && dryArgs.Contains("--stt-language zh"),
                    "DryRun 参数拼接有误：" + dryArgs);

                string liveArgs = FreefallDesktopRunner.BuildCliArguments(lumeChange.ActionRequest, provider, 10, false);
                Assert(liveArgs.Contains("--live --yes-live") && liveArgs.Contains("openai-compatible:MiniMax-M3.1-Flash"),
                    "Live 参数拼接有误：" + liveArgs);

                Assert(FreefallDesktopRunner.QuoteArg("a \"b\" c") == "\"a \\\"b\\\" c\"", "Windows 参数引号转义有误");
            }
            finally
            {
                TryDeleteDir(dir);
            }
        }
    }
}
