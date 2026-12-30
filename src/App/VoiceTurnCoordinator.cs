using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DesktopAssistant
{
    public sealed class InterruptOutcome
    {
        public string Action { get; set; }
        public long SilenceLatencyMs { get; set; }
        public bool HadActiveWork { get; set; }
        public string Summary { get; set; }
        public List<string> CompletedEffects { get; set; }

        public InterruptOutcome()
        {
            Action = "none";
            Summary = "";
            CompletedEffects = new List<string>();
        }
    }

    public sealed class TurnExecutionResult
    {
        public RouteResult RouteResult { get; set; }
        public SpeakBatchResult SpeechResult { get; set; }
        public bool HandledAsInterrupt { get; set; }
        public bool TaskCancelled { get; set; }
        public bool SpeechStopped { get; set; }
        public string CancelSummary { get; set; }
        public string VoiceError { get; set; }
        public List<string> CompletedEffects { get; set; }

        public TurnExecutionResult()
        {
            CancelSummary = "";
            VoiceError = "";
            CompletedEffects = new List<string>();
        }
    }

    /// <summary>
    /// 语音交互回合协调器：统一管理流式首句播报、搜索过渡语中断、播放中语音打断（「不用说了」仅停播 vs 「取消任务」停止后续并汇报已发生效果）、
    /// 按钮/快捷键/锁屏立即静音、切换任务丢弃旧音频与迟到回调。
    /// </summary>
    internal sealed class VoiceTurnCoordinator
    {
        private sealed class TurnContext : IDisposable
        {
            public readonly long TurnId;
            public readonly string CardPrefix;
            public readonly CancellationTokenSource TaskCts = new CancellationTokenSource();
            public readonly CancellationTokenSource SpeechCts;
            public readonly CancellationTokenSource TransitionCts;
            public readonly Stopwatch TurnWatch = Stopwatch.StartNew();
            public readonly object StreamLock = new object();
            public readonly object EffectsLock = new object();
            public readonly List<string> CompletedEffects = new List<string>();
            public readonly StringBuilder StreamedText = new StringBuilder();

            public volatile bool TaskCancelled;
            public volatile bool SpeechStopped;
            public volatile bool RouteCompleted;
            public int TransitionStarted;
            public Task TransitionTask;
            public VoiceStreamSession StreamSession;
            public int ActiveBargeInGeneration;

            public TurnContext(long turnId)
            {
                TurnId = turnId;
                CardPrefix = "turn_" + turnId + "_";
                SpeechCts = CancellationTokenSource.CreateLinkedTokenSource(TaskCts.Token);
                TransitionCts = CancellationTokenSource.CreateLinkedTokenSource(SpeechCts.Token);
            }

            public void AddEffect(string effect)
            {
                if (String.IsNullOrWhiteSpace(effect)) return;
                string cleaned = effect.Trim().TrimEnd('。');
                if (String.IsNullOrEmpty(cleaned)) return;
                lock (EffectsLock)
                {
                    if (!CompletedEffects.Contains(cleaned))
                        CompletedEffects.Add(cleaned);
                }
            }

            public List<string> SnapshotEffects()
            {
                lock (EffectsLock)
                    return new List<string>(CompletedEffects);
            }

            public void Dispose()
            {
                try { TransitionCts.Dispose(); } catch { }
                try { SpeechCts.Dispose(); } catch { }
                try { TaskCts.Dispose(); } catch { }
            }
        }

        private readonly AssistantSettings settings;
        private readonly SettingsStore settingsStore;
        private readonly IntentRouter router;
        private readonly IIslandControlClient island;
        private readonly LocalDesktopBridge localBridge;
        private readonly VoiceService voice;
        private readonly Func<IListenerController> listenerProvider;
        private readonly Func<string> modeProvider;
        private readonly Func<bool> offlineProvider;
        private readonly Func<bool> lockedOrShuttingDownProvider;
        private readonly Action cancelExternalActions;

        private readonly object stateLock = new object();
        private long turnSequence;
        private TurnContext activeTurn;

        public bool IsSpeaking { get { return voice != null && voice.IsSpeaking; } }

        public bool HasActiveTurn
        {
            get
            {
                lock (stateLock) return activeTurn != null;
            }
        }

        public VoiceTurnCoordinator(
            AssistantSettings settings,
            SettingsStore settingsStore,
            IntentRouter router,
            IIslandControlClient island,
            LocalDesktopBridge localBridge,
            VoiceService voice,
            Func<IListenerController> listenerProvider,
            Func<string> modeProvider,
            Func<bool> offlineProvider,
            Func<bool> lockedOrShuttingDownProvider,
            Action cancelExternalActions)
        {
            this.settings = settings ?? new AssistantSettings();
            this.settingsStore = settingsStore;
            this.router = router;
            this.island = island;
            this.localBridge = localBridge;
            this.voice = voice;
            this.listenerProvider = listenerProvider ?? delegate { return null; };
            this.modeProvider = modeProvider ?? delegate { return "off"; };
            this.offlineProvider = offlineProvider ?? delegate { return false; };
            this.lockedOrShuttingDownProvider = lockedOrShuttingDownProvider ?? delegate { return false; };
            this.cancelExternalActions = cancelExternalActions;

            if (this.localBridge != null)
            {
                this.localBridge.ActionResolved += HandleCardAction;
            }
        }

        /// <summary>
        /// 「不用说了」/「停止播报」：仅立刻停止当前播报并丢弃未播旧句，不取消后续非播报任务。
        /// 绝不等待 turnLock。
        /// </summary>
        public InterruptOutcome StopSpeakingOnly(string source)
        {
            Stopwatch sw = Stopwatch.StartNew();
            TurnContext turn;
            int bargeGen = 0;
            bool hadWork = voice != null && voice.IsSpeaking;
            lock (stateLock)
            {
                turn = activeTurn;
                if (turn != null)
                {
                    hadWork = true;
                    turn.SpeechStopped = true;
                    bargeGen = turn.ActiveBargeInGeneration;
                    turn.ActiveBargeInGeneration = 0;
                    try { turn.TransitionCts.Cancel(); } catch { }
                    try { turn.SpeechCts.Cancel(); } catch { }
                }
            }

            if (voice != null) voice.StopSpeaking();
            IListenerController listener = listenerProvider();
            if (listener != null && listener.IsRunning && bargeGen > 0)
            {
                try { listener.EndPlaybackBargeIn(bargeGen); } catch { }
            }

            sw.Stop();
            return new InterruptOutcome
            {
                Action = "stop_speech",
                SilenceLatencyMs = sw.ElapsedMilliseconds,
                HadActiveWork = hadWork,
                Summary = "已停止播报。"
            };
        }

        /// <summary>
        /// 「取消任务」/ 停止按钮 / 锁屏：立即静音并停止后续步骤，汇报已经发生的效果。
        /// 绝不等待 turnLock。
        /// </summary>
        public InterruptOutcome CancelActiveTask(string source, bool silent)
        {
            Stopwatch sw = Stopwatch.StartNew();
            TurnContext turn;
            int bargeGen = 0;
            List<string> effects = new List<string>();
            bool hadWork = voice != null && voice.IsSpeaking;

            lock (stateLock)
            {
                turn = activeTurn;
                if (turn != null)
                {
                    hadWork = true;
                    turn.TaskCancelled = true;
                    turn.SpeechStopped = true;
                    bargeGen = turn.ActiveBargeInGeneration;
                    turn.ActiveBargeInGeneration = 0;
                    effects = turn.SnapshotEffects();
                    try { turn.TransitionCts.Cancel(); } catch { }
                    try { turn.SpeechCts.Cancel(); } catch { }
                    try { turn.TaskCts.Cancel(); } catch { }
                }
            }

            if (voice != null) voice.StopSpeaking();
            if (router != null) { try { router.Cancel(); } catch { } }
            if (cancelExternalActions != null) { try { cancelExternalActions(); } catch { } }

            IListenerController listener = listenerProvider();
            if (listener != null && listener.IsRunning && bargeGen > 0)
            {
                try { listener.EndPlaybackBargeIn(bargeGen); } catch { }
            }

            sw.Stop();
            string summary = FormatCancelSummary(effects);
            if (!silent && !IsLockedOrShuttingDown() && island != null && (localBridge == null || !localBridge.IsBusyCard))
            {
                try
                {
                    island.SetAssistantState(
                        "card",
                        "已取消任务",
                        summary,
                        effects.Count > 0 ? ("已完成 " + effects.Count + " 项") : "未执行后续操作",
                        0,
                        4500,
                        IsVoiceMode(),
                        "",
                        null,
                        false);
                }
                catch { }
            }

            return new InterruptOutcome
            {
                Action = "cancel_task",
                SilenceLatencyMs = sw.ElapsedMilliseconds,
                HadActiveWork = hadWork,
                Summary = summary,
                CompletedEffects = effects
            };
        }

        /// <summary>
        /// 切换新任务前无锁中止上一轮播报与流式请求，避免旧音频和迟到回调串入新任务。
        /// </summary>
        public void CancelPreviousTurnForSwitch()
        {
            TurnContext prev;
            int bargeGen = 0;
            lock (stateLock)
            {
                prev = activeTurn;
                if (prev != null)
                {
                    prev.TaskCancelled = true;
                    prev.SpeechStopped = true;
                    bargeGen = prev.ActiveBargeInGeneration;
                    prev.ActiveBargeInGeneration = 0;
                    try { prev.TransitionCts.Cancel(); } catch { }
                    try { prev.SpeechCts.Cancel(); } catch { }
                    try { prev.TaskCts.Cancel(); } catch { }
                }
            }
            if (voice != null) voice.StopSpeaking();
            if (bargeGen > 0)
            {
                IListenerController listener = listenerProvider();
                if (listener != null && listener.IsRunning)
                {
                    try { listener.EndPlaybackBargeIn(bargeGen); } catch { }
                }
            }
        }

        public bool HandleListenerEvent(ListenerEvent ev)
        {
            if (ev == null || ev.Type != "interrupt") return false;
            string action = ev.GetString("action");
            if (String.Equals(action, "stop_speech", StringComparison.OrdinalIgnoreCase))
            {
                StopSpeakingOnly("voice");
                return true;
            }
            if (String.Equals(action, "cancel_task", StringComparison.OrdinalIgnoreCase))
            {
                CancelActiveTask("voice", false);
                return true;
            }
            return false;
        }

        public void HandleCardAction(string confirmId, string status, string actionId)
        {
            if (String.IsNullOrWhiteSpace(confirmId)) return;
            TurnContext cur;
            lock (stateLock) cur = activeTurn;
            if (cur == null || !confirmId.StartsWith(cur.CardPrefix, StringComparison.Ordinal))
                return; // 严格丢弃旧任务的迟到按钮回调

            if (String.Equals(actionId, "stop_speech", StringComparison.OrdinalIgnoreCase))
            {
                StopSpeakingOnly("button");
                return;
            }
            if (String.Equals(actionId, "cancel_task", StringComparison.OrdinalIgnoreCase))
            {
                CancelActiveTask("button", false);
                return;
            }
            if (String.Equals(actionId, "dismiss", StringComparison.OrdinalIgnoreCase))
            {
                if (!cur.RouteCompleted) CancelActiveTask("button_dismiss", false);
                else StopSpeakingOnly("button_dismiss");
            }
        }

        public SpeakBatchResult SpeakStandalone(string text, VoiceEmotionProfile tone)
        {
            if (IsOffline() || IsLockedOrShuttingDown() || String.IsNullOrWhiteSpace(text) || settings.MuteTts || voice == null)
                return null;
            string apiKey = settingsStore != null ? settingsStore.ResolveMiniMaxApiKey() : "";
            if (String.IsNullOrWhiteSpace(settings.VoiceId) || String.IsNullOrWhiteSpace(apiKey))
                return null;

            return SpeakWithBargeIn(text, tone, null, false, Stopwatch.StartNew());
        }

        public void SpeakPrivateStandalone(string text)
        {
            if (IsOffline() || IsLockedOrShuttingDown() || settings.MuteTts || !settings.ReadPrivateAloud ||
                String.IsNullOrWhiteSpace(text) || voice == null)
                return;

            IListenerController listener = listenerProvider();
            int bargeGen = 0;
            bool held = false;
            try
            {
                // 隐私播报绝不把私密文本发往监听进程：仅在 voice 模式启用无文本提示的 barge-in，关麦不开麦
                if (CanUseVoiceBargeIn(listener))
                {
                    bargeGen = listener.BeginPlaybackBargeIn("");
                }
                else if (listener != null && listener.IsRunning && IsVoiceMode())
                {
                    listener.Hold();
                    held = true;
                }
                voice.SpeakPrivate(settings, text);
            }
            catch { }
            finally
            {
                if (listener != null && listener.IsRunning)
                {
                    if (bargeGen > 0) { try { listener.EndPlaybackBargeIn(bargeGen); } catch { } }
                    else if (held) { try { listener.Resume(); } catch { } }
                }
            }
        }

        public TurnExecutionResult ExecuteTurn(
            string utterance,
            bool speakReply,
            Action<string, string> onDialogProgress,
            Action<string> onStreamTextUpdate)
        {
            TurnExecutionResult result = new TurnExecutionResult();
            if (String.IsNullOrWhiteSpace(utterance) || IsLockedOrShuttingDown())
                return result;

            VoiceInterruptKind interruptKind = VoiceInterruptMatcher.Classify(utterance, settings.WakeWords);
            if (interruptKind == VoiceInterruptKind.StopSpeech)
            {
                InterruptOutcome stopOut = StopSpeakingOnly("utterance");
                result.HandledAsInterrupt = true;
                result.SpeechStopped = true;
                result.CancelSummary = stopOut.Summary;
                return result;
            }
            if (interruptKind == VoiceInterruptKind.CancelTask)
            {
                InterruptOutcome cancelOut = CancelActiveTask("utterance", false);
                result.HandledAsInterrupt = true;
                result.TaskCancelled = true;
                result.SpeechStopped = true;
                result.CancelSummary = cancelOut.Summary;
                result.CompletedEffects = cancelOut.CompletedEffects;
                return result;
            }

            CancelPreviousTurnForSwitch();
            TurnContext turn = new TurnContext(Interlocked.Increment(ref turnSequence));
            lock (stateLock) activeTurn = turn;

            bool micOwned = IsVoiceMode();
            string apiKey = settingsStore != null ? settingsStore.ResolveMiniMaxApiKey() : "";
            bool hasVoiceCreds = !String.IsNullOrWhiteSpace(apiKey) && !String.IsNullOrWhiteSpace(settings.VoiceId);

            Action stopTransition = delegate
            {
                try { turn.TransitionCts.Cancel(); } catch { }
                Task t = turn.TransitionTask;
                if (t != null && !t.IsCompleted)
                {
                    try { t.Wait(300); } catch { }
                }
            };

            try
            {
                PushTurnCard(turn, "thinking", "贾维斯", "正在处理…", "", 15000, micOwned, "_think",
                    new List<AssistantCardAction>
                    {
                        new AssistantCardAction { Id = "cancel_task", Label = "取消任务", IsPrimary = false }
                    });

                Action<string, string> onProgress = delegate (string stageTitle, string stageDetail)
                {
                    if (!IsCurrentTurn(turn) || turn.TaskCancelled || IsLockedOrShuttingDown()) return;
                    PushTurnCard(turn, "thinking", stageTitle, stageDetail, "实时检索进度", 18000, micOwned, "_think",
                        new List<AssistantCardAction>
                        {
                            new AssistantCardAction { Id = "cancel_task", Label = "取消任务", IsPrimary = false }
                        });
                    if (onDialogProgress != null)
                    {
                        try { onDialogProgress(stageTitle, stageDetail); } catch { }
                    }

                    string searchQuery;
                    if (speakReply && !turn.SpeechStopped && !IsOffline() && !settings.MuteTts && hasVoiceCreds &&
                        Interlocked.CompareExchange(ref turn.TransitionStarted, 1, 0) == 0 &&
                        WebSearchService.TryParseWebSearchQuery(utterance, out searchQuery))
                    {
                        string lead = DynamicToneResolver.PickSearchTransitionAck(settings.Persona, DateTime.Now, searchQuery);
                        VoiceEmotionProfile leadTone = DynamicToneResolver.Resolve(
                            settings, "calm", RouteChannel.LocalFastPath, "web.search_start", utterance, lead, DateTime.Now);
                        turn.TransitionTask = Task.Factory.StartNew(delegate
                        {
                            try
                            {
                                if (turn.TransitionCts.IsCancellationRequested || !IsCurrentTurn(turn)) return;
                                voice.SpeakSegmented(
                                    settings, apiKey, lead, null, true, null, null,
                                    leadTone, turn.TransitionCts.Token, null, null);
                            }
                            catch { }
                        });
                    }
                };

                Action<string, string> onSpokenSentence = delegate (string sentence, string emotion)
                {
                    if (!IsCurrentTurn(turn) || turn.TaskCancelled || IsLockedOrShuttingDown()) return;
                    if (String.IsNullOrWhiteSpace(sentence)) return;

                    stopTransition();

                    string streamedSoFar;
                    lock (turn.StreamLock)
                    {
                        if (turn.StreamedText.Length > 0) turn.StreamedText.Append(" ");
                        turn.StreamedText.Append(sentence);
                        streamedSoFar = turn.StreamedText.ToString();
                    }

                    if (onStreamTextUpdate != null)
                    {
                        try { onStreamTextUpdate(streamedSoFar); } catch { }
                    }

                    List<AssistantCardAction> liveButtons = new List<AssistantCardAction>();
                    if (speakReply && !turn.SpeechStopped && !IsOffline() && !settings.MuteTts && hasVoiceCreds)
                        liveButtons.Add(new AssistantCardAction { Id = "stop_speech", Label = "停止播报", IsPrimary = false });
                    liveButtons.Add(new AssistantCardAction { Id = "cancel_task", Label = "取消任务", IsPrimary = false });

                    PushTurnCard(turn, "card", "贾维斯", streamedSoFar, "流式回复中", 15000, micOwned, "_speak", liveButtons);

                    if (!speakReply || turn.SpeechStopped || IsOffline() || settings.MuteTts || !hasVoiceCreds || voice == null)
                        return;
                    if (PrivateAnalysis.Sensitive(sentence))
                        return;

                    VoiceStreamSession streamSession;
                    lock (turn.StreamLock)
                    {
                        if (turn.StreamSession == null)
                        {
                            VoiceEmotionProfile tone = DynamicToneResolver.Resolve(
                                settings, emotion, RouteChannel.LlmSmartPath, "llm.chat", utterance, sentence, DateTime.Now);
                            turn.StreamSession = CreateTurnStreamSession(turn, apiKey, tone, sentence);
                        }
                        streamSession = turn.StreamSession;
                    }
                    streamSession.EnqueueSentence(sentence);
                };

                RouteResult res = router.Route(
                    utterance,
                    !IsOffline(),
                    IsOffline(),
                    onProgress,
                    onSpokenSentence,
                    delegate (string eff) { turn.AddEffect(eff); },
                    turn.TaskCts.Token);

                turn.RouteCompleted = true;
                stopTransition();
                result.RouteResult = res;

                if (res != null && res.CompletedEffects != null)
                {
                    for (int i = 0; i < res.CompletedEffects.Count; i++)
                        turn.AddEffect(res.CompletedEffects[i]);
                }

                if (turn.TaskCancelled || (res != null && res.WasCancelled) || !IsCurrentTurn(turn) || IsLockedOrShuttingDown())
                {
                    VoiceStreamSession activeStream;
                    lock (turn.StreamLock) activeStream = turn.StreamSession;
                    if (activeStream != null)
                    {
                        activeStream.Cancel();
                        result.SpeechResult = activeStream.WaitForCompletion();
                    }
                    result.TaskCancelled = true;
                    result.SpeechStopped = true;
                    result.CompletedEffects = turn.SnapshotEffects();
                    result.CancelSummary = FormatCancelSummary(result.CompletedEffects);
                    return result;
                }

                if (res.Channel == RouteChannel.L2ScreenExplain ||
                    res.Channel == RouteChannel.L2ActionRequest ||
                    res.Channel == RouteChannel.AppCloseConfirm ||
                    res.Channel == RouteChannel.MusicSearchAction)
                {
                    return result;
                }

                string reply = String.IsNullOrWhiteSpace(res.ReplyText) ? "已完成。" : res.ReplyText;
                string spoken = res.EffectiveSpokenText;
                VoiceStreamSession existingStream;
                lock (turn.StreamLock) existingStream = turn.StreamSession;

                bool canSpeakFinal = speakReply && !res.PrivateReply && !turn.SpeechStopped &&
                                     !IsOffline() && !settings.MuteTts && hasVoiceCreds && voice != null &&
                                     !String.IsNullOrWhiteSpace(spoken);

                List<AssistantCardAction> cardActions = BuildFinalCardActions(res.Actions, (existingStream != null && !turn.SpeechStopped) || canSpeakFinal);
                int cardTtl = Math.Max(6000, Math.Min(15000, 4500 + reply.Length * 75));
                PushTurnCard(
                    turn,
                    "card",
                    String.IsNullOrWhiteSpace(res.CardTitle) ? "贾维斯" : res.CardTitle,
                    reply,
                    res.CardSubtext ?? "",
                    cardTtl,
                    micOwned,
                    "_speak",
                    cardActions);

                if (existingStream != null)
                {
                    SpeakBatchResult batch = existingStream.WaitForCompletion();
                    result.SpeechResult = batch;
                    result.SpeechStopped = turn.SpeechStopped || (batch != null && batch.Interrupted);
                    if (batch != null && !String.IsNullOrEmpty(batch.ErrorMessage))
                    {
                        result.VoiceError = batch.ErrorMessage;
                        UpdateCardVoiceFallback(turn, res, reply, "语音合成降级，已保留文字结果", cardTtl, micOwned);
                    }
                }
                else if (canSpeakFinal)
                {
                    VoiceEmotionProfile tone = DynamicToneResolver.Resolve(
                        settings, res.ReplyEmotion, res.Channel, res.IntentName, utterance, spoken, DateTime.Now);
                    // A02：搜索过渡语不计入最终结论首音，搜索结束后的结论独立计时；短指令从收句起计时
                    Stopwatch speakClock = res.IntentName == "web.search" ? Stopwatch.StartNew() : turn.TurnWatch;
                    try
                    {
                        SpeakBatchResult batch = SpeakWithBargeIn(spoken, tone, turn, false, speakClock);
                        result.SpeechResult = batch;
                        result.SpeechStopped = turn.SpeechStopped || (batch != null && batch.Interrupted);
                    }
                    catch (Exception ex)
                    {
                        result.VoiceError = ex.Message;
                        UpdateCardVoiceFallback(turn, res, reply, "语音合成失败，已保留本地结果", cardTtl, micOwned);
                    }
                }
                else if (speakReply && !res.PrivateReply && !turn.SpeechStopped && !String.IsNullOrWhiteSpace(spoken) && IsOffline() && !settings.MuteTts)
                {
                    result.VoiceError = "离线模式已静默保留本机文字结果";
                }
                else if (!speakReply && settings.EnableSoundEffects)
                {
                    VoiceService.PlayChime(false);
                }

                // 仅在自然播报完成、未被用户打断或取消时才开启语音免唤醒续听窗
                if (speakReply && !result.SpeechStopped && !result.TaskCancelled &&
                    !IsLockedOrShuttingDown() && IsCurrentTurn(turn) && IsVoiceMode())
                {
                    IListenerController listener = listenerProvider();
                    if (listener != null && listener.VoiceListenerReady && ShouldOpenFollowUp(res))
                    {
                        listener.StartFollowUpWindow(res.WantsFollowUpListen ? 10000 : 8000);
                    }
                }

                result.CompletedEffects = turn.SnapshotEffects();
                return result;
            }
            catch (OperationCanceledException)
            {
                stopTransition();
                result.TaskCancelled = true;
                result.SpeechStopped = true;
                result.CompletedEffects = turn.SnapshotEffects();
                result.CancelSummary = FormatCancelSummary(result.CompletedEffects);
                return result;
            }
            catch (Exception ex)
            {
                stopTransition();
                if (!IsLockedOrShuttingDown() && IsCurrentTurn(turn) && island != null)
                {
                    island.SetAssistantState("card", "贾维斯", "处理指令时遇到一点问题：" + ex.Message, "", 0, 5000, micOwned, "", null, false);
                }
                result.RouteResult = IntentRouter.Local("local.error", "未完成", "处理指令时遇到一点问题：" + ex.Message);
                return result;
            }
            finally
            {
                VoiceStreamSession leftover;
                lock (turn.StreamLock) leftover = turn.StreamSession;
                if (leftover != null && turn.TaskCancelled)
                {
                    leftover.Cancel();
                }
                lock (stateLock)
                {
                    if (activeTurn == turn) activeTurn = null;
                }
                turn.Dispose();
            }
        }

        private VoiceStreamSession CreateTurnStreamSession(TurnContext turn, string apiKey, VoiceEmotionProfile tone, string initialHint)
        {
            IListenerController listener = listenerProvider();
            int bargeGen = 0;
            bool held = false;

            return voice.StartStreamingSpeech(
                settings,
                apiKey,
                null,
                true,
                delegate
                {
                    if (CanUseVoiceBargeIn(listener))
                    {
                        bargeGen = listener.BeginPlaybackBargeIn(initialHint);
                        lock (stateLock)
                        {
                            if (activeTurn == turn) turn.ActiveBargeInGeneration = bargeGen;
                        }
                    }
                    else if (listener != null && listener.IsRunning && IsVoiceMode())
                    {
                        listener.Hold();
                        held = true;
                    }
                },
                delegate
                {
                    if (listener != null && listener.IsRunning)
                    {
                        if (bargeGen > 0)
                        {
                            try { listener.EndPlaybackBargeIn(bargeGen); } catch { }
                            lock (stateLock)
                            {
                                if (activeTurn == turn && turn.ActiveBargeInGeneration == bargeGen)
                                    turn.ActiveBargeInGeneration = 0;
                            }
                        }
                        else if (held)
                        {
                            try { listener.Resume(); } catch { }
                        }
                    }
                },
                delegate (string chunkText)
                {
                    if (bargeGen > 0 && listener != null && listener.IsRunning)
                    {
                        try { listener.UpdatePlaybackEchoHint(bargeGen, chunkText); } catch { }
                    }
                },
                tone,
                turn.SpeechCts.Token,
                turn.TurnWatch);
        }

        private SpeakBatchResult SpeakWithBargeIn(string text, VoiceEmotionProfile tone, TurnContext turn, bool isPrivate, Stopwatch referenceClock)
        {
            string apiKey = settingsStore != null ? settingsStore.ResolveMiniMaxApiKey() : "";
            if (String.IsNullOrWhiteSpace(apiKey) || String.IsNullOrWhiteSpace(settings.VoiceId))
                return null;

            IListenerController listener = listenerProvider();
            int bargeGen = 0;
            bool held = false;
            CancellationToken ct = turn != null ? turn.SpeechCts.Token : CancellationToken.None;

            return voice.SpeakSegmented(
                settings,
                apiKey,
                text,
                null,
                true,
                delegate
                {
                    if (CanUseVoiceBargeIn(listener))
                    {
                        bargeGen = listener.BeginPlaybackBargeIn(isPrivate ? "" : text);
                        if (turn != null)
                        {
                            lock (stateLock)
                            {
                                if (activeTurn == turn) turn.ActiveBargeInGeneration = bargeGen;
                            }
                        }
                    }
                    else if (listener != null && listener.IsRunning && IsVoiceMode())
                    {
                        listener.Hold();
                        held = true;
                    }
                },
                delegate
                {
                    if (listener != null && listener.IsRunning)
                    {
                        if (bargeGen > 0)
                        {
                            try { listener.EndPlaybackBargeIn(bargeGen); } catch { }
                            if (turn != null)
                            {
                                lock (stateLock)
                                {
                                    if (activeTurn == turn && turn.ActiveBargeInGeneration == bargeGen)
                                        turn.ActiveBargeInGeneration = 0;
                                }
                            }
                        }
                        else if (held)
                        {
                            try { listener.Resume(); } catch { }
                        }
                    }
                },
                tone,
                ct,
                delegate (string chunkText)
                {
                    if (!isPrivate && bargeGen > 0 && listener != null && listener.IsRunning)
                    {
                        try { listener.UpdatePlaybackEchoHint(bargeGen, chunkText); } catch { }
                    }
                },
                referenceClock);
        }

        private void PushTurnCard(
            TurnContext turn,
            string state,
            string title,
            string text,
            string subtext,
            int ttlMs,
            bool micOwned,
            string suffix,
            List<AssistantCardAction> actions)
        {
            if (island == null || IsLockedOrShuttingDown() || !IsCurrentTurn(turn)) return;
            string cardId = (actions != null && actions.Count > 0) ? (turn.CardPrefix + suffix) : "";
            IslandPipeResponse resp = island.SetAssistantState(state, title, text, subtext, 0, ttlMs, micOwned, cardId, actions, false);
            if (!resp.Ok && !String.IsNullOrEmpty(cardId) && resp.Error == "card_unavailable")
            {
                // 无浮卡演示器（如无头单测）时降级为无动作 ID 推送
                island.SetAssistantState(state, title, text, subtext, 0, ttlMs, micOwned, "", null, false);
            }
        }

        private void UpdateCardVoiceFallback(TurnContext turn, RouteResult res, string reply, string reasonSubtext, int cardTtl, bool micOwned)
        {
            if (island == null || IsLockedOrShuttingDown() || !IsCurrentTurn(turn)) return;
            string baseSub = res != null ? (res.CardSubtext ?? "") : "";
            string mergedSub = String.IsNullOrWhiteSpace(baseSub) ? reasonSubtext : (baseSub + " · " + reasonSubtext);
            island.SetAssistantState(
                "card",
                res != null && !String.IsNullOrWhiteSpace(res.CardTitle) ? res.CardTitle : "贾维斯",
                reply,
                mergedSub,
                0,
                cardTtl,
                micOwned,
                "",
                res != null ? res.Actions : null,
                false);
        }

        private static List<AssistantCardAction> BuildFinalCardActions(List<AssistantCardAction> existing, bool includeStopSpeech)
        {
            List<AssistantCardAction> list = new List<AssistantCardAction>();
            if (existing != null)
            {
                for (int i = 0; i < existing.Count && list.Count < (includeStopSpeech ? 2 : 3); i++)
                {
                    if (existing[i] != null && !String.IsNullOrWhiteSpace(existing[i].Label))
                        list.Add(existing[i]);
                }
            }
            if (includeStopSpeech && list.Count < 3)
            {
                list.Add(new AssistantCardAction { Id = "stop_speech", Label = "停止播报", IsPrimary = false });
            }
            return list;
        }

        private static bool ShouldOpenFollowUp(RouteResult res)
        {
            if (res == null) return false;
            return res.WantsFollowUpListen ||
                   res.Channel == RouteChannel.LlmSmartPath ||
                   (res.IntentName ?? "").StartsWith("app.", StringComparison.Ordinal) ||
                   res.IntentName == "local.windows" ||
                   (res.IntentName ?? "").StartsWith("scene.", StringComparison.Ordinal) ||
                   (res.IntentName ?? "").StartsWith("music.", StringComparison.Ordinal);
        }

        private static string FormatCancelSummary(List<string> effects)
        {
            if (effects != null && effects.Count > 0)
                return "已取消后续操作。此前已完成：" + String.Join("；", effects.ToArray()) + "。";
            return "已取消当前任务，未执行其他操作。";
        }

        private bool IsCurrentTurn(TurnContext turn)
        {
            lock (stateLock) return activeTurn == turn;
        }

        private bool IsVoiceMode()
        {
            return String.Equals(modeProvider(), "voice", StringComparison.OrdinalIgnoreCase);
        }

        private bool CanUseVoiceBargeIn(IListenerController listener)
        {
            return IsVoiceMode() && listener != null && listener.IsRunning && listener.VoiceListenerReady;
        }

        private bool IsOffline() { return offlineProvider(); }
        private bool IsLockedOrShuttingDown() { return lockedOrShuttingDownProvider(); }
    }
}
