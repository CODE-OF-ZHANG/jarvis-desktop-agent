using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DesktopAssistant
{
    internal static class VoiceStreamingInterruptTests
    {
        private sealed class FakePopup : IAssistantPopupPresenter
        {
            private readonly object gate = new object();
            public readonly List<string> States = new List<string>();
            public readonly List<string> Texts = new List<string>();
            public readonly List<string> ConfirmIds = new List<string>();
            public string LastConfirmId = "";
            public Action<string, string, string> LastCallback;
            public readonly Dictionary<string, Action<string, string, string>> CallbacksById =
                new Dictionary<string, Action<string, string, string>>(StringComparer.Ordinal);
            public int ClearCount;

            public void ShowState(
                string state,
                string title,
                string text,
                string subtext,
                int level,
                int ttlMs,
                string confirmId,
                List<AssistantCardAction> actions,
                Action<string, string, string> onActionResolved)
            {
                lock (gate)
                {
                    States.Add(state ?? "");
                    Texts.Add(text ?? "");
                    string id = confirmId ?? "";
                    ConfirmIds.Add(id);
                    if (!String.IsNullOrEmpty(id))
                    {
                        LastConfirmId = id;
                        LastCallback = onActionResolved;
                        CallbacksById[id] = onActionResolved;
                    }
                }
            }

            public bool TriggerButton(string confirmId, string status, string actionId)
            {
                Action<string, string, string> cb = null;
                lock (gate)
                {
                    if (!String.IsNullOrEmpty(confirmId))
                        CallbacksById.TryGetValue(confirmId, out cb);
                    else
                        cb = LastCallback;
                }
                if (cb == null) return false;
                cb(String.IsNullOrEmpty(confirmId) ? LastConfirmId : confirmId, status, actionId);
                return true;
            }

            public void Clear() { Interlocked.Increment(ref ClearCount); }
            public void Dispose() { }
        }

        private sealed class FakeListener : IListenerController
        {
            private readonly object gate = new object();
            public bool IsRunning { get; set; }
            public bool VoiceListenerReady { get; set; }
            public int HoldCount;
            public int ResumeCount;
            public int BargeInStartCount;
            public int BargeInEndCount;
            public int FollowUpCount;
            public int ActiveBargeInGeneration;
            public bool BargeInActive;
            public readonly List<string> EchoHints = new List<string>();

            public event Action<ListenerEvent> EventReceived;

            public FakeListener(bool running, bool ready)
            {
                IsRunning = running;
                VoiceListenerReady = ready;
            }

            public void Hold() { Interlocked.Increment(ref HoldCount); }
            public void Resume() { Interlocked.Increment(ref ResumeCount); }

            public int BeginPlaybackBargeIn(string echoHint)
            {
                lock (gate)
                {
                    BargeInStartCount++;
                    ActiveBargeInGeneration++;
                    BargeInActive = true;
                    EchoHints.Add(echoHint ?? "");
                    return ActiveBargeInGeneration;
                }
            }

            public void UpdatePlaybackEchoHint(int generation, string echoHint)
            {
                lock (gate)
                {
                    if (BargeInActive && generation == ActiveBargeInGeneration)
                        EchoHints.Add(echoHint ?? "");
                }
            }

            public void EndPlaybackBargeIn(int generation)
            {
                lock (gate)
                {
                    if (generation > 0 && generation != ActiveBargeInGeneration) return;
                    if (BargeInActive) BargeInEndCount++;
                    BargeInActive = false;
                }
            }

            public void StartFollowUpWindow(int durationMs) { Interlocked.Increment(ref FollowUpCount); }
            public void ListenForDecision(int remainingMs) { }

            public bool EmitInterrupt(string action, string text, int generation, int latencyMs)
            {
                bool allowed;
                lock (gate)
                {
                    allowed = BargeInActive && generation == ActiveBargeInGeneration;
                    if (allowed) BargeInActive = false;
                }
                if (!allowed) return false;

                ListenerEvent ev = new ListenerEvent
                {
                    Type = "interrupt",
                    Fields = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
                    {
                        { "type", "interrupt" },
                        { "action", action },
                        { "text", text },
                        { "generation", generation },
                        { "latency_ms", latencyMs }
                    }
                };
                Action<ListenerEvent> handler = EventReceived;
                if (handler != null) handler(ev);
                return true;
            }
        }

        private sealed class FakeAudioSystem : ILocalAudioBackend
        {
            public int Percent = 45;
            public bool Muted;
            public int SetCalls;

            public bool GetState(out AudioStateInfo state)
            {
                state = new AudioStateInfo { Available = true, Device = "Fake", Percent = Percent, Volume = Percent / 100.0, Muted = Muted };
                return true;
            }
            public bool SetVolumePercent(int percent) { SetCalls++; Percent = percent; return true; }
            public bool AdjustVolumeDelta(int delta) { SetCalls++; Percent = Math.Max(0, Math.Min(100, Percent + delta)); return true; }
            public bool SetMute(bool? muted) { Muted = muted ?? !Muted; return true; }
        }

        private sealed class FakeMediaSystem : ILocalMediaBackend
        {
            public bool GetState(out MediaStateInfo state)
            {
                state = new MediaStateInfo { Available = true, HasSession = true, IsPlaying = false, Title = "Test" };
                return true;
            }
            public bool Play() { return true; }
            public bool Pause() { return true; }
            public bool PlayPause() { return true; }
            public bool Next() { return true; }
            public bool Previous() { return true; }
        }

        private sealed class FakeSearchTransport : IWebSearchTransport
        {
            public int SearchCalls;
            public int DelayMs;

            public List<WebSearchResultItem> Search(string query, int maxResults, int timeoutMs)
            {
                Interlocked.Increment(ref SearchCalls);
                if (DelayMs > 0) Thread.Sleep(DelayMs);
                return new List<WebSearchResultItem>
                {
                    new WebSearchResultItem
                    {
                        Title = "测试公开说明",
                        Url = "https://example.org/doc",
                        Snippet = "公开资料显示该项目支持离线运行。",
                        PublishedDate = "2026-12-20",
                        SourceDomain = "example.org"
                    }
                };
            }

            public WebPageFetchResult FetchPage(string url, int timeoutMs, int maxChars)
            {
                return new WebPageFetchResult
                {
                    Success = true,
                    Url = url,
                    Title = "测试公开说明",
                    PublishedDate = "2026-12-20",
                    Excerpt = "公开资料显示该项目支持离线运行，并且提供跨平台接口。"
                };
            }
        }

        private static void Assert(bool cond, string msg)
        {
            if (!cond) throw new Exception(msg);
        }

        private static string FakeTtsResponseJson()
        {
            // 320 字节 PCM 静音 hex（合法 WAV 载荷，零真实计费）
            return "{\"base_resp\":{\"status_code\":0},\"data\":{\"audio\":\"" + new string('0', 640) + "\"}}";
        }

        private static string SseDeltaLine(string content)
        {
            string escaped = (content ?? "")
                .Replace("\\", "\\\\")
                .Replace("\"", "\\\"")
                .Replace("\n", "\\n")
                .Replace("\r", "");
            return "data: {\"choices\":[{\"delta\":{\"content\":\"" + escaped + "\"}}]}";
        }

        public static void T36_StreamingFirstSentenceAndVoiceInterrupt()
        {
            TestStreamingSentenceSplitter();
            TestVoiceInterruptMatcher();
            TestFirstSentencePlaysBeforeDelayedTail();
            TestNonStreamingFallbackAndLatency();
            TestSearchTransitionDoesNotDragOrOverlapConclusion();
            TestVoiceBargeInStopSpeechAndEchoRejection();
            TestListenerHostBargeInGenerationFilter();
            TestCancelTaskStopsSubsequentStepsAndReportsEffects();
            TestButtonHotkeyLockOffModeAndTaskSwitch();
            TestTtsFailureNoDuplicateActionAndPrivacyGuard();
        }

        private static void TestStreamingSentenceSplitter()
        {
            List<string> emitted = new List<string>();
            List<string> emotions = new List<string>();
            StreamingSentenceSplitter splitter = new StreamingSentenceSplitter();

            Action<string, string> collect = delegate (string s, string emo)
            {
                emitted.Add(s);
                emotions.Add(emo ?? "");
            };

            // 模拟 <think> 和 [emotion:gentle] 跨分片到达，内部思考绝不能吐出
            splitter.AppendDelta("<thi", collect);
            splitter.AppendDelta("nk>先思考一下怎么回答，不要念出来。", collect);
            Assert(emitted.Count == 0, "<think> 内文本绝不能触发首句播报");
            splitter.AppendDelta("</thi", collect);
            splitter.AppendDelta("nk>[emo", collect);
            splitter.AppendDelta("tion:gentle]第一句**结论**已经好了。", collect);
            Assert(emitted.Count == 1, "首个完整句到达后必须立即吐出，实际=" + emitted.Count);
            Assert(emitted[0] == "第一句结论已经好了。", "首句应剥离思考、标签和 Markdown：" + emitted[0]);
            Assert(emotions[0] == "gentle", "应正确解析情绪标签：" + emotions[0]);

            // 含敏感凭证的句子必须被流式口播拦截
            splitter.AppendDelta("你的密钥是 api_key=sk-secret-1234567890。", collect);
            Assert(emitted.Count == 1, "含敏感凭证的流式句不得交给口播");

            splitter.AppendDelta("第二句补充说明", collect);
            Assert(emitted.Count == 1, "未到句末标点时不应提前切碎");
            splitter.Flush(collect);
            Assert(emitted.Count == 2 && emitted[1] == "第二句补充说明", "Flush 应吐出尾部剩余句");
        }

        private static void TestVoiceInterruptMatcher()
        {
            Assert(VoiceInterruptMatcher.Classify("不用说了") == VoiceInterruptKind.StopSpeech, "「不用说了」应为仅停播");
            Assert(VoiceInterruptMatcher.Classify("嘿，贾维斯，别说了！") == VoiceInterruptKind.StopSpeech, "带唤醒词的「别说了」应为仅停播");
            Assert(VoiceInterruptMatcher.Classify("停止播报") == VoiceInterruptKind.StopSpeech, "「停止播报」应为仅停播");
            Assert(VoiceInterruptMatcher.Classify("取消任务") == VoiceInterruptKind.CancelTask, "「取消任务」应为取消任务");
            Assert(VoiceInterruptMatcher.Classify("贾维斯，停止操作。") == VoiceInterruptKind.CancelTask, "带唤醒词的「停止操作」应为取消任务");
            Assert(VoiceInterruptMatcher.Classify("停下") == VoiceInterruptKind.CancelTask, "「停下」应为取消任务");

            // 防误触负例：普通指令、回声片段、取消静音、确认发送均不得误判为打断
            Assert(VoiceInterruptMatcher.Classify("取消静音") == VoiceInterruptKind.None, "「取消静音」不得误判为取消任务");
            Assert(VoiceInterruptMatcher.Classify("已取消") == VoiceInterruptKind.None, "回声「已取消」不得误判");
            Assert(VoiceInterruptMatcher.Classify("打开微信") == VoiceInterruptKind.None, "普通指令不得误判");
            Assert(VoiceInterruptMatcher.Classify("确认发送") == VoiceInterruptKind.None, "「确认发送」不得误判");
            Assert(VoiceInterruptMatcher.Classify("如需取消请说取消任务") == VoiceInterruptKind.None, "提示句回声不得误判");
        }

        private static void TestFirstSentencePlaysBeforeDelayedTail()
        {
            string dir = Path.Combine(Path.GetTempPath(), "DesktopAssistant_T36_Stream_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(dir);
            try
            {
                SettingsStore store = new SettingsStore(dir);
                store.SaveSecrets(new SecretPayload { MiniMaxApiKey = "sk-fake-stream-test" });
                AssistantSettings settings = new AssistantSettings { VoiceId = "fake_voice", Persona = "butler" };

                ManualResetEventSlim firstAudioStarted = new ManualResetEventSlim(false);
                ManualResetEventSlim releaseTail = new ManualResetEventSlim(false);
                List<string> synthTexts = new List<string>();
                List<string> playedPaths = new List<string>();
                long firstAudioStartMs = -1;
                long tailReleaseMs = -1;
                Stopwatch overallWatch = Stopwatch.StartNew();

                VoiceService fakeVoice = new VoiceService(
                    store,
                    delegate (string url, string key, string body, int timeout)
                    {
                        lock (synthTexts) synthTexts.Add(body);
                        Thread.Sleep(10);
                        return FakeTtsResponseJson();
                    },
                    delegate (string wavPath, CancellationToken ct)
                    {
                        lock (playedPaths)
                        {
                            playedPaths.Add(wavPath);
                            if (firstAudioStartMs < 0)
                            {
                                firstAudioStartMs = overallWatch.ElapsedMilliseconds;
                                firstAudioStarted.Set();
                            }
                        }
                        ct.WaitHandle.WaitOne(90);
                    });

                BrainService delayedStreamBrain = new BrainService(
                    delegate { throw new InvalidOperationException("流式可用时不应退回非流式"); },
                    delegate (string url, string key, string body, int timeout, CancellationToken ct, Action<string> onLine)
                    {
                        onLine(SseDeltaLine("<think>模型内部思考不应播报</think>[emotion:calm]第一句核心结论已经生成。"));
                        // 故意延迟模型后半段（等待外部放行，模拟尾段慢到达）
                        releaseTail.Wait(3000, ct);
                        tailReleaseMs = overallWatch.ElapsedMilliseconds;
                        onLine(SseDeltaLine("这是故意延迟到达的第二句补充。"));
                        onLine("data: [DONE]");
                        return true;
                    });

                FakePopup popup = new FakePopup();
                FakeListener listener = new FakeListener(true, true);
                using (LocalDesktopBridge bridge = new LocalDesktopBridge(popup, new FakeAudioSystem(), new FakeMediaSystem(), null))
                {
                    IntentRouter router = new IntentRouter(
                        store, settings, null, bridge,
                        new WeatherMcpClient(store.WeatherCachePath, null),
                        new ReminderScheduler(new ReminderStore(store.RemindersPath), store, null, null),
                        delayedStreamBrain,
                        delegate { return new DateTime(2026, 12, 30, 14, 0, 0); },
                        null,
                        new LumeDataReader(dir));

                    VoiceTurnCoordinator coord = new VoiceTurnCoordinator(
                        settings, store, router, bridge, bridge, fakeVoice,
                        delegate { return listener; },
                        delegate { return "voice"; },
                        delegate { return false; },
                        delegate { return false; },
                        null);

                    Task<TurnExecutionResult> runTask = Task.Factory.StartNew(delegate
                    {
                        return coord.ExecuteTurn("请解释一下为什么冬天容易起静电", true, null, null);
                    });

                    // 关键验收 A02：尾段还未放行时，首句实际音频必须已经开始播放且 < 1000ms！
                    bool playedBeforeTail = firstAudioStarted.Wait(1000);
                    Assert(playedBeforeTail, "流式路径必须在尾段返回前就开始播放首句结论（1秒目标）");
                    Assert(!runTask.IsCompleted, "尾段未放行时整轮不应已结束");

                    // 模拟模型后半段确实晚于首音到达
                    Thread.Sleep(60);
                    releaseTail.Set();
                    Assert(runTask.Wait(4000), "放行尾段后整轮应及时完成");
                    TurnExecutionResult res = runTask.Result;

                    Assert(res.RouteResult != null && res.RouteResult.UsedStreaming && !res.RouteResult.StreamingFallback,
                        "应标记真实流式通道而非回退");
                    Assert(res.SpeechResult != null && res.SpeechResult.PlayedChunkCount == 2,
                        "两句均应播放且首句不重复，实际=" + (res.SpeechResult != null ? res.SpeechResult.PlayedChunkCount : -1));
                    Assert(res.SpeechResult.FirstAudioStartMs >= 0 && res.SpeechResult.FirstAudioStartMs < 1000,
                        "应记录实际首音启动耗时且 <1000ms，实际=" + res.SpeechResult.FirstAudioStartMs);
                    Assert(firstAudioStartMs < tailReleaseMs,
                        String.Format("首音启动({0}ms)必须早于尾段到达({1}ms)", firstAudioStartMs, tailReleaseMs));
                    Assert(synthTexts.Count == 2 && !synthTexts[0].Contains("内部思考"),
                        "仅合成两句安全结论，不含思考文本");
                    Assert(listener.BargeInStartCount == 1 && listener.BargeInEndCount == 1,
                        "语音模式流式播报应启停一次 barge-in 监听");
                }
            }
            finally
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
            }
        }

        private static void TestNonStreamingFallbackAndLatency()
        {
            string dir = Path.Combine(Path.GetTempPath(), "DesktopAssistant_T36_Fallback_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(dir);
            try
            {
                SettingsStore store = new SettingsStore(dir);
                store.SaveSecrets(new SecretPayload { MiniMaxApiKey = "sk-fake-fallback-test" });
                AssistantSettings settings = new AssistantSettings { VoiceId = "fake_voice", Persona = "butler" };

                int played = 0;
                VoiceService fakeVoice = new VoiceService(
                    store,
                    delegate { return FakeTtsResponseJson(); },
                    delegate (string wavPath, CancellationToken ct)
                    {
                        Interlocked.Increment(ref played);
                        ct.WaitHandle.WaitOne(20);
                    });

                // 模拟不支持流式的模型：stream 委托返回 false，平滑退回非流式并单独记延迟
                BrainService nonStreamBrain = new BrainService(
                    delegate
                    {
                        Thread.Sleep(25);
                        return "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"这是回退后的第一句说明。这是第二句补充。\"}}]}";
                    },
                    delegate { return false; });

                FakePopup popup = new FakePopup();
                using (LocalDesktopBridge bridge = new LocalDesktopBridge(popup, new FakeAudioSystem(), new FakeMediaSystem(), null))
                {
                    IntentRouter router = new IntentRouter(
                        store, settings, null, bridge,
                        new WeatherMcpClient(store.WeatherCachePath, null),
                        new ReminderScheduler(new ReminderStore(store.RemindersPath), store, null, null),
                        nonStreamBrain,
                        delegate { return new DateTime(2026, 12, 30, 14, 0, 0); },
                        null,
                        new LumeDataReader(dir));

                    VoiceTurnCoordinator coord = new VoiceTurnCoordinator(
                        settings, store, router, bridge, bridge, fakeVoice,
                        delegate { return null; },
                        delegate { return "off"; },
                        delegate { return false; },
                        delegate { return false; },
                        null);

                    TurnExecutionResult res = coord.ExecuteTurn("解释一下什么是缓存", true, null, null);
                    Assert(res.RouteResult != null && !res.RouteResult.UsedStreaming && res.RouteResult.StreamingFallback,
                        "不支持流式时应回退非流式并标记 StreamingFallback");
                    Assert(res.SpeechResult != null && res.SpeechResult.PlayedChunkCount >= 1 && played >= 1,
                        "回退后仍应按分句播报并记录首音");
                    Assert(res.SpeechResult.FirstAudioStartMs >= 0, "回退路径应单独记录首音耗时");
                }
            }
            finally
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
            }
        }

        private static void TestVoiceBargeInStopSpeechAndEchoRejection()
        {
            string dir = Path.Combine(Path.GetTempPath(), "DesktopAssistant_T36_BargeIn_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(dir);
            try
            {
                SettingsStore store = new SettingsStore(dir);
                store.SaveSecrets(new SecretPayload { MiniMaxApiKey = "sk-fake-bargein-test" });
                AssistantSettings settings = new AssistantSettings { VoiceId = "fake_voice", Persona = "butler" };

                ManualResetEventSlim chunk1Playing = new ManualResetEventSlim(false);
                ManualResetEventSlim chunk1Stopped = new ManualResetEventSlim(false);
                int playedCount = 0;

                VoiceService fakeVoice = new VoiceService(
                    store,
                    delegate { return FakeTtsResponseJson(); },
                    delegate (string wavPath, CancellationToken ct)
                    {
                        int idx = Interlocked.Increment(ref playedCount);
                        if (idx == 1) chunk1Playing.Set();
                        ct.WaitHandle.WaitOne(1200);
                        if (idx == 1 && ct.IsCancellationRequested) chunk1Stopped.Set();
                    });

                BrainService longReplyBrain = new BrainService(
                    delegate
                    {
                        return "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"第一句很长的讲解内容用于测试播放中打断功能。第二句不应该在打断后继续播出来。第三句也必须被彻底丢弃。\"}}]}";
                    },
                    delegate { return false; });

                FakePopup popup = new FakePopup();
                FakeListener listener = new FakeListener(true, true);
                int externalCancels = 0;

                using (LocalDesktopBridge bridge = new LocalDesktopBridge(popup, new FakeAudioSystem(), new FakeMediaSystem(), null))
                {
                    IntentRouter router = new IntentRouter(
                        store, settings, null, bridge,
                        new WeatherMcpClient(store.WeatherCachePath, null),
                        new ReminderScheduler(new ReminderStore(store.RemindersPath), store, null, null),
                        longReplyBrain,
                        delegate { return new DateTime(2026, 12, 30, 14, 0, 0); },
                        null,
                        new LumeDataReader(dir));

                    VoiceTurnCoordinator coord = new VoiceTurnCoordinator(
                        settings, store, router, bridge, bridge, fakeVoice,
                        delegate { return listener; },
                        delegate { return "voice"; },
                        delegate { return false; },
                        delegate { return false; },
                        delegate { Interlocked.Increment(ref externalCancels); });

                    listener.EventReceived += delegate (ListenerEvent ev) { coord.HandleListenerEvent(ev); };

                    Task<TurnExecutionResult> task = Task.Factory.StartNew(delegate
                    {
                        return coord.ExecuteTurn("详细讲讲计算机体系结构", true, null, null);
                    });

                    Assert(chunk1Playing.Wait(2000), "应进入第一句播放");
                    Assert(listener.BargeInActive && listener.ActiveBargeInGeneration > 0, "播放中应开启 barge-in 监听");

                    // 迟到旧 generation 的中断事件必须被丢弃
                    Assert(!listener.EmitInterrupt("stop_speech", "不用说了", listener.ActiveBargeInGeneration - 1, 20),
                        "旧 generation 中断事件必须被拒绝");

                    // 正常语音打断「不用说了」：应在 500ms 内静音、不续播旧句、不取消外部任务
                    Stopwatch sw = Stopwatch.StartNew();
                    bool emitted = listener.EmitInterrupt("stop_speech", "不用说了", listener.ActiveBargeInGeneration, 35);
                    Assert(emitted, "有效 generation 的「不用说了」应被接收");
                    Assert(chunk1Stopped.Wait(500), "从收到停止事件至静音必须在 500ms 内完成");
                    long silenceMs = sw.ElapsedMilliseconds;
                    Assert(silenceMs < 500, "静音耗时超标：" + silenceMs + "ms");

                    Assert(task.Wait(1500), "打断后整轮应迅速退出");
                    TurnExecutionResult res = task.Result;
                    Assert(res.SpeechResult != null && res.SpeechResult.Interrupted, "播报结果应标记 Interrupted");
                    Assert(playedCount == 1 && res.SpeechResult.DiscardedChunkCount >= 2,
                        String.Format("打断后严禁续播旧句：played={0}, discarded={1}", playedCount, res.SpeechResult.DiscardedChunkCount));
                    Assert(externalCancels == 0, "「不用说了」只停播，不得取消外部任务");
                    Assert(listener.FollowUpCount == 0, "被打断停播后不应自动开启续听窗");
                }
            }
            finally
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
            }
        }

        private static void TestCancelTaskStopsSubsequentStepsAndReportsEffects()
        {
            string dir = Path.Combine(Path.GetTempPath(), "DesktopAssistant_T36_Cancel_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(dir);
            try
            {
                string desktop = Path.Combine(dir, "desktop");
                Directory.CreateDirectory(desktop);
                File.WriteAllBytes(Path.Combine(desktop, "微信.lnk"), new byte[] { 1, 2, 3 });

                SettingsStore store = new SettingsStore(dir);
                store.SaveSecrets(new SecretPayload { MiniMaxApiKey = "sk-fake-cancel-test" });
                AssistantSettings settings = new AssistantSettings { VoiceId = "fake_voice", Persona = "butler" };
                AppLauncher launcher = new AppLauncher(desktop, "", "", Path.Combine(dir, "aliases.json"));

                FakePopup popup = new FakePopup();
                FakeAudioSystem audio = new FakeAudioSystem();
                VoiceTurnCoordinator coord = null;
                int launchCount = 0;
                int externalCancels = 0;

                VoiceService fakeVoice = new VoiceService(
                    store,
                    delegate { return FakeTtsResponseJson(); },
                    delegate (string wavPath, CancellationToken ct) { ct.WaitHandle.WaitOne(200); });

                using (LocalDesktopBridge bridge = new LocalDesktopBridge(popup, audio, new FakeMediaSystem(), null))
                {
                    IntentRouter router = new IntentRouter(
                        store, settings, launcher, bridge,
                        new WeatherMcpClient(store.WeatherCachePath, null),
                        new ReminderScheduler(new ReminderStore(store.RemindersPath), store, null, null),
                        new BrainService(),
                        delegate { return new DateTime(2026, 12, 30, 14, 0, 0); },
                        delegate (ProcessStartInfo psi)
                        {
                            launchCount++;
                            // 第一步打开微信刚发生，立刻触发「取消任务」
                            if (coord != null) coord.CancelActiveTask("voice", false);
                        },
                        new LumeDataReader(dir));

                    coord = new VoiceTurnCoordinator(
                        settings, store, router, bridge, bridge, fakeVoice,
                        delegate { return null; },
                        delegate { return "voice"; },
                        delegate { return false; },
                        delegate { return false; },
                        delegate { Interlocked.Increment(ref externalCancels); });

                    TurnExecutionResult res = coord.ExecuteTurn("打开微信顺便把音量调到30", true, null, null);
                    Assert(launchCount == 1, "第一步打开微信应已执行");
                    Assert(audio.SetCalls == 0, "取消任务后第二步调整音量绝不得执行");
                    Assert(res.TaskCancelled, "整轮结果应标记为已取消");
                    Assert(res.CompletedEffects.Count >= 1, "必须记录已发生的效果");
                    Assert(res.CancelSummary.Contains("取消") && res.CancelSummary.Contains("微信"),
                        "取消回复必须说明已发生的效果：" + res.CancelSummary);
                    Assert(externalCancels >= 1, "取消任务应同步触发外部任务取消");
                }

                // 延迟流式生成中途取消任务：立即中止流式读取、静音、不退回离线兜底文案
                ManualResetEventSlim streamEntered = new ManualResetEventSlim(false);
                ManualResetEventSlim streamAborted = new ManualResetEventSlim(false);
                BrainService slowStreamBrain = new BrainService(
                    delegate { throw new InvalidOperationException("取消时不应回退非流式"); },
                    delegate (string url, string key, string body, int timeout, CancellationToken ct, Action<string> onLine)
                    {
                        onLine(SseDeltaLine("正在开始回答第一句。"));
                        streamEntered.Set();
                        try
                        {
                            ct.WaitHandle.WaitOne(5000);
                            ct.ThrowIfCancellationRequested();
                        }
                        catch (OperationCanceledException)
                        {
                            streamAborted.Set();
                            throw;
                        }
                        onLine(SseDeltaLine("取消后绝不该到达的第二句。"));
                        onLine("data: [DONE]");
                        return true;
                    });

                using (LocalDesktopBridge bridge2 = new LocalDesktopBridge(popup, audio, new FakeMediaSystem(), null))
                {
                    IntentRouter router2 = new IntentRouter(
                        store, settings, launcher, bridge2,
                        new WeatherMcpClient(store.WeatherCachePath, null),
                        new ReminderScheduler(new ReminderStore(store.RemindersPath), store, null, null),
                        slowStreamBrain,
                        delegate { return new DateTime(2026, 12, 30, 14, 0, 0); },
                        null,
                        new LumeDataReader(dir));

                    VoiceTurnCoordinator coord2 = new VoiceTurnCoordinator(
                        settings, store, router2, bridge2, bridge2, fakeVoice,
                        delegate { return null; },
                        delegate { return "off"; },
                        delegate { return false; },
                        delegate { return false; },
                        null);

                    Task<TurnExecutionResult> streamTask = Task.Factory.StartNew(delegate
                    {
                        return coord2.ExecuteTurn("请长篇分析一下分布式一致性", true, null, null);
                    });

                    Assert(streamEntered.Wait(2000), "应进入流式响应");
                    Stopwatch cancelSw = Stopwatch.StartNew();
                    InterruptOutcome outcome = coord2.CancelActiveTask("hotkey", false);
                    Assert(streamAborted.Wait(500), "取消任务应在 500ms 内中止流式模型读取");
                    Assert(streamTask.Wait(1500), "流式取消后任务应立即结束");
                    Assert(cancelSw.ElapsedMilliseconds < 500 && outcome.SilenceLatencyMs < 500, "取消与静音耗时应在 500ms 内");
                    Assert(streamTask.Result.TaskCancelled, "流式取消应返回 TaskCancelled=true");
                }
            }
            finally
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
            }
        }

        private static void TestButtonHotkeyLockOffModeAndTaskSwitch()
        {
            string dir = Path.Combine(Path.GetTempPath(), "DesktopAssistant_T36_Entries_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(dir);
            try
            {
                SettingsStore store = new SettingsStore(dir);
                store.SaveSecrets(new SecretPayload { MiniMaxApiKey = "sk-fake-entries-test" });
                AssistantSettings settings = new AssistantSettings { VoiceId = "fake_voice", Persona = "butler" };

                // 1. 浮卡「停止播报」按钮 + 关麦模式不主动开麦
                ManualResetEventSlim playing = new ManualResetEventSlim(false);
                ManualResetEventSlim stopped = new ManualResetEventSlim(false);
                VoiceService fakeVoice = new VoiceService(
                    store,
                    delegate { return FakeTtsResponseJson(); },
                    delegate (string wavPath, CancellationToken ct)
                    {
                        playing.Set();
                        ct.WaitHandle.WaitOne(1500);
                        if (ct.IsCancellationRequested) stopped.Set();
                    });

                BrainService brain = new BrainService(
                    delegate
                    {
                        return "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"第一句按钮测试内容。第二句不应播报。\"}}]}";
                    },
                    delegate { return false; });

                FakePopup popup = new FakePopup();
                FakeListener offListener = new FakeListener(false, false);
                bool locked = false;
                string mode = "off";

                using (LocalDesktopBridge bridge = new LocalDesktopBridge(popup, new FakeAudioSystem(), new FakeMediaSystem(), null))
                {
                    IntentRouter router = new IntentRouter(
                        store, settings, null, bridge,
                        new WeatherMcpClient(store.WeatherCachePath, null),
                        new ReminderScheduler(new ReminderStore(store.RemindersPath), store, null, null),
                        brain,
                        delegate { return new DateTime(2026, 12, 30, 14, 0, 0); },
                        null,
                        new LumeDataReader(dir));

                    VoiceTurnCoordinator coord = new VoiceTurnCoordinator(
                        settings, store, router, bridge, bridge, fakeVoice,
                        delegate { return mode == "off" ? null : offListener; },
                        delegate { return mode; },
                        delegate { return false; },
                        delegate { return locked; },
                        null);

                    Task<TurnExecutionResult> btnTask = Task.Factory.StartNew(delegate
                    {
                        return coord.ExecuteTurn("解释一下 TCP 握手", true, null, null);
                    });

                    Assert(playing.Wait(2000), "应开始播放");
                    Assert(offListener.BargeInStartCount == 0, "关麦模式绝不得主动开麦或启 barge-in");

                    string turn1SpeakCardId = popup.LastConfirmId;
                    Assert(!String.IsNullOrEmpty(turn1SpeakCardId), "播报浮卡应带动作回调 ID");
                    Stopwatch btnSw = Stopwatch.StartNew();
                    Assert(popup.TriggerButton(turn1SpeakCardId, "cancelled", "stop_speech"), "点击浮卡停止播报按钮应触发回调");
                    Assert(stopped.Wait(500) && btnSw.ElapsedMilliseconds < 500, "按钮停止播报应在 500ms 内静音");
                    Assert(btnTask.Wait(1500) && btnTask.Result.SpeechResult.Interrupted, "按钮停播应标记 Interrupted");

                    // 2. 锁屏立即静音且不弹新卡，同时拒绝旧卡迟到回调
                    playing.Reset();
                    stopped.Reset();
                    Task<TurnExecutionResult> lockTask = Task.Factory.StartNew(delegate
                    {
                        return coord.ExecuteTurn("解释一下 HTTP 协议", true, null, null);
                    });
                    Assert(playing.Wait(2000), "锁屏测试应进入播放");
                    int cardsBeforeLock = popup.States.Count;
                    locked = true;
                    Stopwatch lockSw = Stopwatch.StartNew();
                    coord.CancelActiveTask("lock", true);
                    bridge.CancelActionCards();
                    Assert(stopped.Wait(500) && lockSw.ElapsedMilliseconds < 500, "锁屏应在 500ms 内静音");
                    Assert(lockTask.Wait(1500), "锁屏取消后任务应快速退出");
                    Assert(popup.States.Count == cardsBeforeLock, "锁屏静默取消后不得再弹出任何新浮卡");
                    locked = false;

                    // 3. 切换任务丢弃旧音频、旧卡迟到回调不误杀新任务
                    playing.Reset();
                    stopped.Reset();
                    int turn2Plays = 0;
                    ManualResetEventSlim turn2Entered = new ManualResetEventSlim(false);
                    ManualResetEventSlim turn2Release = new ManualResetEventSlim(false);

                    VoiceService switchVoice = new VoiceService(
                        store,
                        delegate { return FakeTtsResponseJson(); },
                        delegate (string wavPath, CancellationToken ct)
                        {
                            int n = Interlocked.Increment(ref turn2Plays);
                            if (n == 1)
                            {
                                playing.Set();
                                ct.WaitHandle.WaitOne(1500);
                                if (ct.IsCancellationRequested) stopped.Set();
                            }
                            else
                            {
                                turn2Entered.Set();
                                turn2Release.Wait(1500, ct);
                            }
                        });

                    VoiceTurnCoordinator switchCoord = new VoiceTurnCoordinator(
                        settings, store, router, bridge, bridge, switchVoice,
                        delegate { return null; },
                        delegate { return "off"; },
                        delegate { return false; },
                        delegate { return false; },
                        null);

                    Task<TurnExecutionResult> t1 = Task.Factory.StartNew(delegate
                    {
                        return switchCoord.ExecuteTurn("解释一下内存分页", true, null, null);
                    });
                    Assert(playing.Wait(2000), "任务 1 应先进入播放");
                    string oldTurn1CardId = popup.LastConfirmId;

                    // 切换到任务 2：必须先立即打断任务 1
                    Task<TurnExecutionResult> t2 = Task.Factory.StartNew(delegate
                    {
                        switchCoord.CancelPreviousTurnForSwitch();
                        return switchCoord.ExecuteTurn("解释一下进程调度", true, null, null);
                    });
                    Assert(stopped.Wait(500), "切换任务应在 500ms 内静音旧任务");
                    Assert(turn2Entered.Wait(2000), "任务 2 应开始播放");

                    // 任务 1 的旧卡迟到点击绝不能打断任务 2
                    popup.TriggerButton(oldTurn1CardId, "cancelled", "stop_speech");
                    Assert(!t2.IsCompleted, "旧任务的迟到按钮回调绝不能打断新任务");
                    turn2Release.Set();
                    Assert(t1.Wait(1500) && t2.Wait(1500), "两个任务均应正常收尾");
                    Assert(t1.Result.SpeechResult.Interrupted, "旧任务应被切换打断");
                    Assert(!t2.Result.SpeechResult.Interrupted && !t2.Result.TaskCancelled, "新任务应完整播完不受旧回调干扰");
                }
            }
            finally
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
            }
        }

        private static void TestTtsFailureNoDuplicateActionAndPrivacyGuard()
        {
            string dir = Path.Combine(Path.GetTempPath(), "DesktopAssistant_T36_Safety_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(dir);
            try
            {
                SettingsStore store = new SettingsStore(dir);
                store.SaveSecrets(new SecretPayload { MiniMaxApiKey = "sk-fake-safety-test" });
                AssistantSettings settings = new AssistantSettings { VoiceId = "fake_voice", Persona = "butler" };

                FakeAudioSystem audio = new FakeAudioSystem();
                FakePopup popup = new FakePopup();
                int ttsCalls = 0;

                // TTS 合成失败：必须保留本地结果，禁止为补播重复执行动作
                VoiceService failingVoice = new VoiceService(
                    store,
                    delegate
                    {
                        Interlocked.Increment(ref ttsCalls);
                        throw new InvalidOperationException("simulated tts failure");
                    },
                    delegate { });

                using (LocalDesktopBridge bridge = new LocalDesktopBridge(popup, audio, new FakeMediaSystem(), null))
                {
                    IntentRouter router = new IntentRouter(
                        store, settings, null, bridge,
                        new WeatherMcpClient(store.WeatherCachePath, null),
                        new ReminderScheduler(new ReminderStore(store.RemindersPath), store, null, null),
                        new BrainService(),
                        delegate { return new DateTime(2026, 12, 30, 14, 0, 0); },
                        null,
                        new LumeDataReader(dir));

                    VoiceTurnCoordinator coord = new VoiceTurnCoordinator(
                        settings, store, router, bridge, bridge, failingVoice,
                        delegate { return null; },
                        delegate { return "off"; },
                        delegate { return false; },
                        delegate { return false; },
                        null);

                    TurnExecutionResult res = coord.ExecuteTurn("音量调到60", true, null, null);
                    Assert(audio.SetCalls == 1 && audio.Percent == 60, "TTS 失败时动作只能执行 1 次，严禁重复执行");
                    Assert(ttsCalls >= 1 && !String.IsNullOrWhiteSpace(res.VoiceError), "应记录语音合成失败原因");
                    Assert(popup.Texts.Count > 0 && popup.Texts[popup.Texts.Count - 1].Contains("60"),
                        "合成失败时必须保留本机文字结果");

                    // 隐私内容（待办列表）：PrivateReply=true 绝不得调用云端 TTS 合成
                    int ttsBeforePrivate = ttsCalls;
                    TurnExecutionResult priv = coord.ExecuteTurn("我还有哪些待办", true, null, null);
                    Assert(priv.RouteResult != null && priv.RouteResult.PrivateReply, "待办回复必须标记 PrivateReply");
                    Assert(ttsCalls == ttsBeforePrivate, "隐私回复绝不得外发至云端 TTS");

                    // 私密朗读（SpeakPrivate）：可毫秒级打断且绝不向监听进程透传私密回声提示
                    ManualResetEventSlim privPlaying = new ManualResetEventSlim(false);
                    ManualResetEventSlim privStopped = new ManualResetEventSlim(false);
                    VoiceService privVoice = new VoiceService(
                        store,
                        null,
                        null,
                        delegate (string text, CancellationToken ct)
                        {
                            privPlaying.Set();
                            ct.WaitHandle.WaitOne(1500);
                            if (ct.IsCancellationRequested) privStopped.Set();
                        });
                    FakeListener privListener = new FakeListener(true, true);
                    AssistantSettings privSettings = new AssistantSettings { VoiceId = "fake_voice", ReadPrivateAloud = true, MuteTts = false };
                    VoiceTurnCoordinator privCoord = new VoiceTurnCoordinator(
                        privSettings, store, router, bridge, bridge, privVoice,
                        delegate { return privListener; },
                        delegate { return "voice"; },
                        delegate { return false; },
                        delegate { return false; },
                        null);

                    Task privSpeakTask = Task.Factory.StartNew(delegate { privCoord.SpeakPrivateStandalone("机密待办：明天和财务核对合同"); });
                    Assert(privPlaying.Wait(1500), "私密朗读应启动");
                    Assert(privListener.EchoHints.Count == 1 && privListener.EchoHints[0] == "",
                        "私密朗读绝不得把正文发往监听子进程作为回声提示");
                    Stopwatch privStopSw = Stopwatch.StartNew();
                    privCoord.StopSpeakingOnly("hotkey");
                    Assert(privStopped.Wait(500) && privStopSw.ElapsedMilliseconds < 500, "私密朗读应在 500ms 内被打断静音");
                    Assert(privSpeakTask.Wait(1500), "私密朗读打断后应干净结束");
                    Assert(privListener.BargeInEndCount == 1, "私密朗读结束后应退出 barge-in");
                }
            }
            finally
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
            }
        }

        private static void TestListenerHostBargeInGenerationFilter()
        {
            string echoExe = typeof(Tests).Assembly.Location;
            using (ListenerHost host = new ListenerHost(echoExe, echoExe))
            {
                List<ListenerEvent> receivedInterrupts = new List<ListenerEvent>();
                AutoResetEvent stateEvent = new AutoResetEvent(false);
                host.EventReceived += delegate (ListenerEvent ev)
                {
                    if (ev.Type == "interrupt")
                    {
                        lock (receivedInterrupts) receivedInterrupts.Add(ev);
                    }
                    else if (ev.Type == "ready" || ev.Type == "state")
                    {
                        stateEvent.Set();
                    }
                };
                host.Start("voice", 250, null, false);

                host.SendCommand(@"{""type"":""ready"",""mode"":""voice""}", null);
                Assert(stateEvent.WaitOne(2000) && host.VoiceListenerReady, "ready(voice) 应置就绪态");
                host.SendCommand(@"{""type"":""state"",""state"":""barge_in""}", null);
                Assert(stateEvent.WaitOne(2000) && host.VoiceListenerReady, "barge_in 态应保持 VoiceListenerReady=true");

                int g1 = host.BeginPlaybackBargeIn("第一句测试");
                int g2 = host.BeginPlaybackBargeIn("第二句测试");
                Assert(g2 > g1, "barge-in generation 必须单调递增");

                // 旧 generation 的迟到中断事件必须被 ListenerHost 过滤
                host.SendCommand("{\"type\":\"interrupt\",\"action\":\"stop_speech\",\"generation\":" + g1 + "}", null);
                Thread.Sleep(80);
                lock (receivedInterrupts)
                    Assert(receivedInterrupts.Count == 0, "旧 generation 的中断事件必须丢弃");

                // 当前 generation 仅放行一次，重复到达的同 generation 事件也必须丢弃
                host.SendCommand("{\"type\":\"interrupt\",\"action\":\"stop_speech\",\"generation\":" + g2 + ",\"latency_ms\":28}", null);
                host.SendCommand("{\"type\":\"interrupt\",\"action\":\"stop_speech\",\"generation\":" + g2 + ",\"latency_ms\":29}", null);
                Assert(SpinWait.SpinUntil(delegate { lock (receivedInterrupts) return receivedInterrupts.Count > 0; }, 1500),
                    "有效 generation 的中断事件应送达");
                Thread.Sleep(80);
                lock (receivedInterrupts)
                    Assert(receivedInterrupts.Count == 1 && receivedInterrupts[0].GetString("action") == "stop_speech",
                        "同 generation 中断只能触发一次，实际=" + receivedInterrupts.Count);

                // EndPlaybackBargeIn 后迟到事件不得触发
                int g3 = host.BeginPlaybackBargeIn("第三句测试");
                host.EndPlaybackBargeIn(g3);
                host.SendCommand("{\"type\":\"interrupt\",\"action\":\"cancel_task\",\"generation\":" + g3 + "}", null);
                Thread.Sleep(80);
                lock (receivedInterrupts)
                    Assert(receivedInterrupts.Count == 1, "结束 barge-in 后的迟到中断必须丢弃");

                host.Stop();
            }
        }

        private static void TestSearchTransitionDoesNotDragOrOverlapConclusion()
        {
            string dir = Path.Combine(Path.GetTempPath(), "DesktopAssistant_T36_SearchTrans_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(dir);
            try
            {
                SettingsStore store = new SettingsStore(dir);
                store.SaveSecrets(new SecretPayload { MiniMaxApiKey = "sk-fake-search-test" });
                AssistantSettings settings = new AssistantSettings { VoiceId = "fake_voice", Persona = "butler" };

                int activePlayers = 0;
                int maxConcurrentPlayers = 0;
                int transitionCancelled = 0;
                int playSeq = 0;
                List<string> synthesizedBodies = new List<string>();

                VoiceService fakeVoice = new VoiceService(
                    store,
                    delegate (string url, string key, string body, int timeout)
                    {
                        lock (synthesizedBodies) synthesizedBodies.Add(body);
                        return FakeTtsResponseJson();
                    },
                    delegate (string wavPath, CancellationToken ct)
                    {
                        int cur = Interlocked.Increment(ref activePlayers);
                        lock (synthesizedBodies) { if (cur > maxConcurrentPlayers) maxConcurrentPlayers = cur; }
                        try
                        {
                            int n = Interlocked.Increment(ref playSeq);
                            // 模拟过渡语长达 2500ms，真实结论到达后必须立即中断过渡语而不拖延或叠加
                            int dur = (n == 1) ? 2500 : 40;
                            ct.WaitHandle.WaitOne(dur);
                            if (n == 1 && ct.IsCancellationRequested) Interlocked.Increment(ref transitionCancelled);
                        }
                        finally
                        {
                            Interlocked.Decrement(ref activePlayers);
                        }
                    });

                FakeSearchTransport searchTransport = new FakeSearchTransport { DelayMs = 120 };
                FakePopup popup = new FakePopup();
                using (LocalDesktopBridge bridge = new LocalDesktopBridge(popup, new FakeAudioSystem(), new FakeMediaSystem(), null))
                {
                    IntentRouter router = new IntentRouter(
                        store, settings, null, bridge,
                        new WeatherMcpClient(store.WeatherCachePath, null),
                        new ReminderScheduler(new ReminderStore(store.RemindersPath), store, null, null),
                        new BrainService(delegate { return "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"测试公开结论：该项目支持离线运行。\"}}]}"; }, delegate { return false; }),
                        delegate { return new DateTime(2026, 12, 30, 14, 0, 0); },
                        null,
                        new LumeDataReader(dir));
                    router.WebSearchTransport = searchTransport;

                    VoiceTurnCoordinator coord = new VoiceTurnCoordinator(
                        settings, store, router, bridge, bridge, fakeVoice,
                        delegate { return null; },
                        delegate { return "off"; },
                        delegate { return false; },
                        delegate { return false; },
                        null);

                    Stopwatch sw = Stopwatch.StartNew();
                    TurnExecutionResult res = coord.ExecuteTurn("上网查一下离线语音项目", true, null, null);
                    sw.Stop();

                    Assert(res.RouteResult != null && res.RouteResult.IntentName == "web.search", "应命中联网搜索");
                    Assert(maxConcurrentPlayers <= 1, "过渡语与结论绝不能叠加播放，maxConcurrent=" + maxConcurrentPlayers);
                    Assert(sw.ElapsedMilliseconds < 1500, "过渡语不得拖住结论（不应等待 2500ms/4500ms），实际=" + sw.ElapsedMilliseconds + "ms");
                    Assert(res.SpeechResult != null && res.SpeechResult.PlayedChunkCount >= 1, "真实结论必须正常播报");
                    // 注意：A02「我查一下」过渡语不计入最终结论的首音计时
                    Assert(res.SpeechResult.FirstAudioStartMs >= 0, "结论应独立记录首音耗时");

                    // 敏感查询不得显示原词、不得请求搜索、不得触发过渡语
                    int searchBefore = searchTransport.SearchCalls;
                    int synthBefore = synthesizedBodies.Count;
                    TurnExecutionResult sens = coord.ExecuteTurn("上网查一下 api_key=sk-secret-999999", true, null, null);
                    Assert(searchTransport.SearchCalls == searchBefore, "敏感查询不得请求搜索");
                    Assert(synthesizedBodies.Count == synthBefore || !String.Join(" ", synthesizedBodies.ToArray()).Contains("sk-secret-999999"),
                        "敏感原词绝不能出现在语音合成中");
                    Assert(sens.RouteResult != null && sens.RouteResult.Channel == RouteChannel.SecurityBlocked, "敏感查询应被安全拦截");
                }
            }
            finally
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
            }
        }
    }
}
