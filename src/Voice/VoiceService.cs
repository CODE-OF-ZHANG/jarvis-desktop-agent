using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Media;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace DesktopAssistant
{
    public sealed class TtsSynthesisResult
    {
        public string WavPath { get; set; }
        public bool FromCache { get; set; }
        public long ElapsedMs { get; set; }
        public int ByteCount { get; set; }
        public string VoiceId { get; set; }
        public string Text { get; set; }
    }

    public sealed class SpeakBatchResult
    {
        public int ChunkCount { get; set; }
        public int CacheHits { get; set; }
        public long FirstChunkLatencyMs { get; set; }
        public long FirstAudioStartMs { get; set; }
        public long TotalElapsedMs { get; set; }
        public bool Interrupted { get; set; }
        public int PlayedChunkCount { get; set; }
        public int DiscardedChunkCount { get; set; }
        public string ErrorMessage { get; set; }
        public List<TtsSynthesisResult> Chunks { get; set; }

        public SpeakBatchResult()
        {
            FirstAudioStartMs = -1;
            ErrorMessage = "";
            Chunks = new List<TtsSynthesisResult>();
        }
    }

    internal sealed class SpeechSessionHandle : IDisposable
    {
        public readonly int Generation;
        public readonly CancellationTokenSource Cts;
        public CancellationToken Token { get { return Cts.Token; } }

        public SpeechSessionHandle(int generation, CancellationTokenSource cts)
        {
            Generation = generation;
            Cts = cts;
        }

        public void Dispose()
        {
            try { Cts.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// 流式首句播报会话：边接收模型完整分句边并行预合成并顺序播报，支持任意时刻毫秒级打断并丢弃未播旧句。
    /// </summary>
    public sealed class VoiceStreamSession : IDisposable
    {
        private sealed class QueuedChunk
        {
            public string Text;
            public Task<TtsSynthesisResult> SynthesisTask;
        }

        private readonly VoiceService owner;
        private readonly AssistantSettings settings;
        private readonly string apiKey;
        private readonly string overrideVoiceId;
        private readonly bool playAudio;
        private readonly Action onBeforePlay;
        private readonly Action onAfterPlay;
        private readonly Action<string> onChunkStarting;
        private readonly VoiceEmotionProfile tone;
        private readonly Stopwatch clock;
        private readonly SpeechSessionHandle session;

        private readonly object queueLock = new object();
        private readonly Queue<QueuedChunk> queue = new Queue<QueuedChunk>();
        private readonly SemaphoreSlim itemSignal = new SemaphoreSlim(0);
        private readonly Task consumerTask;

        private bool inputCompleted;
        private bool disposed;
        private int totalChunks;
        private int cacheHits;
        private int playedChunks;
        private int discardedChunks;
        private long firstChunkLatencyMs = -1;
        private long firstAudioStartMs = -1;
        private string errorMessage = "";

        public int SpeechGeneration { get { return session.Generation; } }
        public bool IsCancellationRequested { get { return session.Token.IsCancellationRequested; } }

        internal VoiceStreamSession(
            VoiceService owner,
            AssistantSettings settings,
            string apiKey,
            string overrideVoiceId,
            bool playAudio,
            Action onBeforePlay,
            Action onAfterPlay,
            Action<string> onChunkStarting,
            VoiceEmotionProfile tone,
            CancellationToken externalToken,
            Stopwatch referenceClock)
        {
            this.owner = owner;
            this.settings = settings;
            this.apiKey = apiKey;
            this.overrideVoiceId = overrideVoiceId;
            this.playAudio = playAudio;
            this.onBeforePlay = onBeforePlay;
            this.onAfterPlay = onAfterPlay;
            this.onChunkStarting = onChunkStarting;
            this.tone = tone;
            this.clock = referenceClock ?? Stopwatch.StartNew();
            this.session = owner.BeginSpeechSession(externalToken);
            this.consumerTask = Task.Factory.StartNew(RunConsumer, TaskCreationOptions.LongRunning);
        }

        public bool EnqueueSentence(string sentence)
        {
            if (String.IsNullOrWhiteSpace(sentence)) return false;
            if (session.Token.IsCancellationRequested)
            {
                Interlocked.Increment(ref discardedChunks);
                return false;
            }
            if (PrivateAnalysis.Sensitive(sentence))
            {
                Interlocked.Increment(ref discardedChunks);
                return false;
            }

            List<string> chunks = VoiceService.SplitSentences(sentence, 25);
            if (chunks.Count == 0) return false;

            bool enqueuedAny = false;
            lock (queueLock)
            {
                if (inputCompleted || disposed || session.Token.IsCancellationRequested)
                {
                    discardedChunks += chunks.Count;
                    return false;
                }

                for (int i = 0; i < chunks.Count; i++)
                {
                    string chunkText = chunks[i];
                    if (String.IsNullOrWhiteSpace(chunkText) || PrivateAnalysis.Sensitive(chunkText))
                    {
                        discardedChunks++;
                        continue;
                    }
                    totalChunks++;
                    CancellationToken ct = session.Token;
                    Task<TtsSynthesisResult> synthTask = Task.Run(delegate
                    {
                        return owner.SynthesizeToCache(settings, apiKey, chunkText, overrideVoiceId, tone, ct);
                    });
                    queue.Enqueue(new QueuedChunk { Text = chunkText, SynthesisTask = synthTask });
                    itemSignal.Release();
                    enqueuedAny = true;
                }
            }
            return enqueuedAny;
        }

        public void CompleteInput()
        {
            lock (queueLock)
            {
                if (inputCompleted) return;
                inputCompleted = true;
                itemSignal.Release();
            }
        }

        public void Cancel()
        {
            owner.StopSpeechGeneration(session.Generation);
            try { itemSignal.Release(); } catch { }
        }

        public SpeakBatchResult WaitForCompletion()
        {
            CompleteInput();
            try { consumerTask.Wait(); } catch { }

            SpeakBatchResult result = new SpeakBatchResult
            {
                ChunkCount = totalChunks,
                CacheHits = cacheHits,
                FirstChunkLatencyMs = firstChunkLatencyMs < 0 ? 0 : firstChunkLatencyMs,
                FirstAudioStartMs = firstAudioStartMs,
                TotalElapsedMs = clock.ElapsedMilliseconds,
                Interrupted = session.Token.IsCancellationRequested,
                PlayedChunkCount = playedChunks,
                DiscardedChunkCount = discardedChunks,
                ErrorMessage = errorMessage
            };
            Dispose();
            return result;
        }

        private void RunConsumer()
        {
            bool playbackNotified = false;
            try
            {
                while (true)
                {
                    if (session.Token.IsCancellationRequested) break;

                    try
                    {
                        itemSignal.Wait(session.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    QueuedChunk next = null;
                    lock (queueLock)
                    {
                        if (queue.Count > 0)
                        {
                            next = queue.Dequeue();
                        }
                        else if (inputCompleted)
                        {
                            break;
                        }
                    }

                    if (next == null) continue;
                    if (session.Token.IsCancellationRequested)
                    {
                        Interlocked.Increment(ref discardedChunks);
                        break;
                    }

                    TtsSynthesisResult synth = null;
                    try
                    {
                        next.SynthesisTask.Wait(session.Token);
                        synth = next.SynthesisTask.Result;
                    }
                    catch (OperationCanceledException)
                    {
                        Interlocked.Increment(ref discardedChunks);
                        break;
                    }
                    catch (AggregateException aex)
                    {
                        Exception inner = aex.Flatten().InnerException;
                        if (inner is OperationCanceledException || session.Token.IsCancellationRequested)
                        {
                            Interlocked.Increment(ref discardedChunks);
                            break;
                        }
                        if (String.IsNullOrEmpty(errorMessage))
                            errorMessage = inner != null ? inner.Message : aex.Message;
                        Interlocked.Increment(ref discardedChunks);
                        continue;
                    }
                    catch (Exception ex)
                    {
                        if (String.IsNullOrEmpty(errorMessage)) errorMessage = ex.Message;
                        Interlocked.Increment(ref discardedChunks);
                        continue;
                    }

                    if (synth == null || session.Token.IsCancellationRequested)
                    {
                        Interlocked.Increment(ref discardedChunks);
                        break;
                    }

                    if (firstChunkLatencyMs < 0) firstChunkLatencyMs = clock.ElapsedMilliseconds;
                    if (synth.FromCache) Interlocked.Increment(ref cacheHits);

                    if (playAudio)
                    {
                        if (session.Token.IsCancellationRequested)
                        {
                            Interlocked.Increment(ref discardedChunks);
                            break;
                        }
                        if (!playbackNotified)
                        {
                            playbackNotified = true;
                            owner.MarkSpeaking(session.Generation, true);
                            if (onBeforePlay != null)
                            {
                                try { onBeforePlay(); } catch { }
                            }
                        }
                        if (onChunkStarting != null)
                        {
                            try { onChunkStarting(next.Text); } catch { }
                        }
                        if (firstAudioStartMs < 0) firstAudioStartMs = clock.ElapsedMilliseconds;
                        owner.PlayAudioFileInternal(synth.WavPath, session.Token);
                        Interlocked.Increment(ref playedChunks);
                        if (session.Token.IsCancellationRequested) break;
                    }
                    else
                    {
                        Interlocked.Increment(ref playedChunks);
                    }
                }
            }
            finally
            {
                lock (queueLock)
                {
                    discardedChunks += queue.Count;
                    queue.Clear();
                }
                owner.MarkSpeaking(session.Generation, false);
                if (playbackNotified && onAfterPlay != null)
                {
                    try { onAfterPlay(); } catch { }
                }
                owner.EndSpeechSession(session);
            }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            try { itemSignal.Dispose(); } catch { }
            session.Dispose();
        }
    }

    public sealed class VoiceDesignResult
    {
        public string VoiceId { get; set; }
        public string TrialAudioPath { get; set; }
        public int AudioBytes { get; set; }
        public long ElapsedMs { get; set; }
    }

    /// <summary>
    /// MiniMax 语音服务：speech-2.8-hd (T2A v2 32kHz PCM -> WAV)、本地 WAV 缓存、分句首字加速与 voice_design。
    /// </summary>
    public sealed class VoiceService
    {
        private const int DefaultSampleRate = 32000;
        private const short DefaultChannels = 1;
        private const short DefaultBitsPerSample = 16;
        private const uint SND_PURGE = 0x0040;

        [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
        private static extern int mciSendStringW(string command, StringBuilder buffer, int bufferSize, IntPtr hwndCallback);

        [DllImport("winmm.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool PlaySoundW(string pszSound, IntPtr hmod, uint fdwSound);

        private readonly SettingsStore store;
        private readonly JavaScriptSerializer serializer;
        private readonly Func<string, string, string, int, string> postJsonFunc;
        private readonly bool usesCustomPostJson;
        private readonly Action<string, CancellationToken> customAudioPlayer;
        private readonly Action<string, CancellationToken> customPrivateSpeaker;

        private readonly object playbackLock = new object();
        private int activeSpeechGeneration;
        private CancellationTokenSource activeSpeechCts;
        private volatile bool isSpeaking;

        public bool IsSpeaking { get { return isSpeaking; } }
        public int CurrentSpeechGeneration { get { return Volatile.Read(ref activeSpeechGeneration); } }

        static VoiceService()
        {
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            }
            catch
            {
            }
        }

        public VoiceService(SettingsStore store)
            : this(store, null, null, null)
        {
        }

        internal VoiceService(SettingsStore store, Func<string, string, string, int, string> customPostJson)
            : this(store, customPostJson, null, null)
        {
        }

        internal VoiceService(
            SettingsStore store,
            Func<string, string, string, int, string> customPostJson,
            Action<string, CancellationToken> customAudioPlayer,
            Action<string, CancellationToken> customPrivateSpeaker = null)
        {
            this.store = store;
            this.serializer = new JavaScriptSerializer();
            this.serializer.MaxJsonLength = 64 * 1024 * 1024;
            this.usesCustomPostJson = customPostJson != null;
            this.postJsonFunc = customPostJson ?? PostJson;
            this.customAudioPlayer = customAudioPlayer;
            this.customPrivateSpeaker = customPrivateSpeaker;
        }

        public int StopSpeaking()
        {
            CancellationTokenSource prev;
            int nextGen;
            lock (playbackLock)
            {
                activeSpeechGeneration++;
                nextGen = activeSpeechGeneration;
                prev = activeSpeechCts;
                activeSpeechCts = null;
                isSpeaking = false;
            }
            if (prev != null)
            {
                try { prev.Cancel(); } catch { }
            }
            StopNativeAudioIfNeeded();
            return nextGen;
        }

        public void StopSpeechGeneration(int generation)
        {
            if (generation <= 0) return;
            CancellationTokenSource target = null;
            lock (playbackLock)
            {
                if (activeSpeechGeneration != generation) return;
                activeSpeechGeneration++;
                target = activeSpeechCts;
                activeSpeechCts = null;
                isSpeaking = false;
            }
            if (target != null)
            {
                try { target.Cancel(); } catch { }
            }
            StopNativeAudioIfNeeded();
        }

        internal SpeechSessionHandle BeginSpeechSession(CancellationToken externalToken)
        {
            CancellationTokenSource prev;
            CancellationTokenSource linked = externalToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(externalToken)
                : new CancellationTokenSource();
            int gen;
            lock (playbackLock)
            {
                prev = activeSpeechCts;
                activeSpeechGeneration++;
                gen = activeSpeechGeneration;
                activeSpeechCts = linked;
            }
            if (prev != null)
            {
                try { prev.Cancel(); } catch { }
                StopNativeAudioIfNeeded();
            }
            return new SpeechSessionHandle(gen, linked);
        }

        internal void MarkSpeaking(int generation, bool speaking)
        {
            lock (playbackLock)
            {
                if (activeSpeechGeneration == generation)
                    isSpeaking = speaking;
            }
        }

        internal void EndSpeechSession(SpeechSessionHandle handle)
        {
            if (handle == null) return;
            lock (playbackLock)
            {
                if (activeSpeechGeneration == handle.Generation && activeSpeechCts == handle.Cts)
                {
                    activeSpeechCts = null;
                    isSpeaking = false;
                }
            }
        }

        private void StopNativeAudioIfNeeded()
        {
            if (customAudioPlayer != null) return;
            try { PlaySoundW(null, IntPtr.Zero, SND_PURGE); } catch { }
        }

        public VoiceStreamSession StartStreamingSpeech(
            AssistantSettings settings,
            string apiKey,
            string overrideVoiceId,
            bool playAudio,
            Action onBeforePlay,
            Action onAfterPlay,
            Action<string> onChunkStarting,
            VoiceEmotionProfile tone,
            CancellationToken cancellationToken,
            Stopwatch referenceClock = null)
        {
            return new VoiceStreamSession(
                this, settings, apiKey, overrideVoiceId, playAudio,
                onBeforePlay, onAfterPlay, onChunkStarting, tone, cancellationToken, referenceClock);
        }

        private static void ComputeEffectiveVoiceParams(
            AssistantSettings settings,
            VoiceEmotionProfile tone,
            out string emotion,
            out double speed,
            out double vol,
            out int pitch)
        {
            emotion = settings.VoiceEmotion ?? "calm";
            speed = settings.VoiceSpeed;
            vol = settings.VoiceVol;
            pitch = settings.VoicePitch;

            if (tone != null)
            {
                if (!String.IsNullOrWhiteSpace(tone.Emotion))
                    emotion = tone.Emotion.Trim().ToLowerInvariant();
                speed = Math.Round(Math.Max(0.70, Math.Min(1.35, speed + tone.SpeedDelta)), 2);
                vol = Math.Round(Math.Max(0.30, Math.Min(1.50, vol * tone.VolMultiplier)), 2);
                pitch = Math.Max(-6, Math.Min(6, pitch + tone.PitchDelta));
            }
        }

        public string GetCacheWavPath(AssistantSettings settings, string voiceId, string text)
        {
            return GetCacheWavPath(settings, voiceId, text, null);
        }

        public string GetCacheWavPath(AssistantSettings settings, string voiceId, string text, VoiceEmotionProfile tone)
        {
            string effEmotion;
            double effSpeed, effVol;
            int effPitch;
            ComputeEffectiveVoiceParams(settings, tone, out effEmotion, out effSpeed, out effVol, out effPitch);

            string safeVoice = SanitizePathSegment(String.IsNullOrWhiteSpace(voiceId) ? "default" : voiceId);
            string keySource = String.Format(
                CultureInfo.InvariantCulture,
                "{0}|{1}|{2:0.##}|{3:0.##}|{4}|{5}|{6}",
                settings.TtsModel ?? "speech-2.8-hd",
                safeVoice,
                effSpeed,
                effVol,
                effPitch,
                effEmotion ?? "",
                text ?? "");

            string hash = ComputeSha256Hex(keySource).Substring(0, 16);
            return Path.Combine(store.VoiceCacheDirectory, safeVoice, hash + ".wav");
        }

        internal void SpeakPrivate(AssistantSettings settings, string text)
        {
            SpeakPrivate(settings, text, CancellationToken.None);
        }

        internal void SpeakPrivate(AssistantSettings settings, string text, CancellationToken cancellationToken)
        {
            if (settings.MuteTts || !settings.ReadPrivateAloud || String.IsNullOrWhiteSpace(text)) return;
            if (cancellationToken.IsCancellationRequested) return;

            using (SpeechSessionHandle session = BeginSpeechSession(cancellationToken))
            {
                if (session.Token.IsCancellationRequested) return;
                MarkSpeaking(session.Generation, true);
                try
                {
                    if (customPrivateSpeaker != null)
                    {
                        customPrivateSpeaker(text, session.Token);
                        return;
                    }

                    object speech = null;
                    try
                    {
                        speech = Activator.CreateInstance(Type.GetTypeFromProgID("SAPI.SpVoice", true));
                        // SVSFlagsAsync (1) | SVSFIsNotXML (16) 支持毫秒级打断
                        ((dynamic)speech).Speak(text, 17);
                        while (!((dynamic)speech).WaitUntilDone(25))
                        {
                            if (session.Token.IsCancellationRequested)
                            {
                                try { ((dynamic)speech).Speak("", 3); } catch { } // SVSFlagsAsync | SVSFPurgeBeforeSpeak
                                break;
                            }
                        }
                        return;
                    }
                    catch { if (!settings.AllowPrivateCloudSpeech) return; }
                    finally { if (speech != null) Marshal.FinalReleaseComObject(speech); }

                    if (session.Token.IsCancellationRequested || PrivateAnalysis.Sensitive(text)) return;
                    Synthesize(settings, store.ResolveMiniMaxApiKey(), text, null, true, null, session.Token);
                }
                finally
                {
                    MarkSpeaking(session.Generation, false);
                    EndSpeechSession(session);
                }
            }
        }

        public TtsSynthesisResult SynthesizeToCache(AssistantSettings settings, string apiKey, string text, string overrideVoiceId)
        {
            return Synthesize(settings, apiKey, text, overrideVoiceId, false, null, CancellationToken.None);
        }

        public TtsSynthesisResult SynthesizeToCache(AssistantSettings settings, string apiKey, string text, string overrideVoiceId, VoiceEmotionProfile tone)
        {
            return Synthesize(settings, apiKey, text, overrideVoiceId, false, tone, CancellationToken.None);
        }

        internal TtsSynthesisResult SynthesizeToCache(AssistantSettings settings, string apiKey, string text, string overrideVoiceId, VoiceEmotionProfile tone, CancellationToken cancellationToken)
        {
            return Synthesize(settings, apiKey, text, overrideVoiceId, false, tone, cancellationToken);
        }

        private TtsSynthesisResult Synthesize(AssistantSettings settings, string apiKey, string text, string overrideVoiceId, bool privatePlayback, VoiceEmotionProfile tone, CancellationToken cancellationToken)
        {
            if (settings == null) throw new ArgumentNullException("settings");
            if (String.IsNullOrWhiteSpace(text)) throw new ArgumentException("合成文本不能为空。", "text");
            cancellationToken.ThrowIfCancellationRequested();

            string voiceId = !String.IsNullOrWhiteSpace(overrideVoiceId) ? overrideVoiceId.Trim() : (settings.VoiceId ?? "").Trim();
            if (String.IsNullOrWhiteSpace(voiceId))
            {
                throw new InvalidOperationException(
                    "尚未配置 voice_id。请先执行 `probe voice-design --confirm-cost` 创建川上富江风音色，或执行 `probe set-voice <voice_id>` 配置已有音色。");
            }

            Stopwatch sw = Stopwatch.StartNew();
            string wavPath = GetCacheWavPath(settings, voiceId, text.Trim(), tone);
            if (!privatePlayback && File.Exists(wavPath))
            {
                FileInfo fi = new FileInfo(wavPath);
                if (fi.Length > 44)
                {
                    sw.Stop();
                    return new TtsSynthesisResult
                    {
                        WavPath = wavPath,
                        FromCache = true,
                        ElapsedMs = sw.ElapsedMilliseconds,
                        ByteCount = (int)fi.Length,
                        VoiceId = voiceId,
                        Text = text.Trim()
                    };
                }
            }

            if (String.IsNullOrWhiteSpace(apiKey))
            {
                throw new InvalidOperationException("未配置 MiniMax API Key。请先运行 `probe set-key` 或设置环境变量 MINIMAX_API_KEY。");
            }

            string effEmotion;
            double effSpeed, effVol;
            int effPitch;
            ComputeEffectiveVoiceParams(settings, tone, out effEmotion, out effSpeed, out effVol, out effPitch);

            string url = settings.MiniMaxApiBase.TrimEnd('/') + "/t2a_v2";
            Dictionary<string, object> payload = new Dictionary<string, object>();
            payload["model"] = settings.TtsModel;
            payload["text"] = text.Trim();
            payload["stream"] = false;
            payload["output_format"] = "hex";
            payload["language_boost"] = "Chinese";
            payload["voice_setting"] = new Dictionary<string, object>
            {
                { "voice_id", voiceId },
                { "speed", effSpeed },
                { "vol", effVol },
                { "pitch", effPitch },
                { "emotion", effEmotion }
            };
            payload["audio_setting"] = new Dictionary<string, object>
            {
                { "sample_rate", DefaultSampleRate },
                { "bitrate", 128000 },
                { "format", "pcm" },
                { "channel", DefaultChannels }
            };

            string jsonBody = serializer.Serialize(payload);
            cancellationToken.ThrowIfCancellationRequested();
            string respBody = (!usesCustomPostJson && cancellationToken.CanBeCanceled)
                ? PostJsonCancellable(url, apiKey, jsonBody, 60000, cancellationToken)
                : postJsonFunc(url, apiKey, jsonBody, 60000);
            cancellationToken.ThrowIfCancellationRequested();

            Dictionary<string, object> root = serializer.Deserialize<Dictionary<string, object>>(respBody);
            CheckBaseResp(root, "T2A v2");

            string hexAudio = ExtractNestedString(root, "data", "audio");
            if (String.IsNullOrWhiteSpace(hexAudio))
                throw new InvalidOperationException("MiniMax T2A v2 响应中缺少 data.audio 字段。");

            byte[] audioRaw = DecodeHex(hexAudio);
            byte[] wavBytes = WrapPcmAsWav(audioRaw, DefaultSampleRate, DefaultChannels, DefaultBitsPerSample);
            if (privatePlayback)
            {
                try
                {
                    if (!cancellationToken.IsCancellationRequested)
                    {
                        if (customAudioPlayer != null)
                        {
                            customAudioPlayer("<private-memory-wav>", cancellationToken);
                        }
                        else
                        {
                            using (var stream = new MemoryStream(wavBytes))
                            using (var player = new SoundPlayer(stream))
                            using (CancellationTokenRegistration reg = cancellationToken.Register(delegate
                            {
                                try { player.Stop(); } catch { }
                                try { PlaySoundW(null, IntPtr.Zero, SND_PURGE); } catch { }
                            }))
                            {
                                if (!cancellationToken.IsCancellationRequested)
                                    player.PlaySync();
                            }
                        }
                    }
                }
                finally { Array.Clear(wavBytes, 0, wavBytes.Length); Array.Clear(audioRaw, 0, audioRaw.Length); }
                return null;
            }
            cancellationToken.ThrowIfCancellationRequested();
            SettingsStore.WriteAllBytesAtomic(wavPath, wavBytes);
            sw.Stop();

            return new TtsSynthesisResult
            {
                WavPath = wavPath,
                FromCache = false,
                ElapsedMs = sw.ElapsedMilliseconds,
                ByteCount = wavBytes.Length,
                VoiceId = voiceId,
                Text = text.Trim()
            };
        }

        public SpeakBatchResult SpeakSegmented(
            AssistantSettings settings,
            string apiKey,
            string text,
            string overrideVoiceId,
            bool playAudio,
            Action onBeforePlay,
            Action onAfterPlay)
        {
            return SpeakSegmented(settings, apiKey, text, overrideVoiceId, playAudio, onBeforePlay, onAfterPlay, null, CancellationToken.None, null, null);
        }

        public SpeakBatchResult SpeakSegmented(
            AssistantSettings settings,
            string apiKey,
            string text,
            string overrideVoiceId,
            bool playAudio,
            Action onBeforePlay,
            Action onAfterPlay,
            VoiceEmotionProfile tone)
        {
            return SpeakSegmented(settings, apiKey, text, overrideVoiceId, playAudio, onBeforePlay, onAfterPlay, tone, CancellationToken.None, null, null);
        }

        public SpeakBatchResult SpeakSegmented(
            AssistantSettings settings,
            string apiKey,
            string text,
            string overrideVoiceId,
            bool playAudio,
            Action onBeforePlay,
            Action onAfterPlay,
            VoiceEmotionProfile tone,
            CancellationToken cancellationToken,
            Action<string> onChunkStarting = null,
            Stopwatch referenceClock = null)
        {
            List<string> chunks = SplitSentences(text, 25);
            SpeakBatchResult batch = new SpeakBatchResult { ChunkCount = chunks.Count };
            if (chunks.Count == 0) return batch;
            if (cancellationToken.IsCancellationRequested)
            {
                batch.Interrupted = true;
                batch.DiscardedChunkCount = chunks.Count;
                return batch;
            }

            Stopwatch totalSw = referenceClock ?? Stopwatch.StartNew();
            using (SpeechSessionHandle session = BeginSpeechSession(cancellationToken))
            {
                CancellationToken ct = session.Token;
                Task<TtsSynthesisResult> nextTask = Task.Run(delegate
                {
                    return SynthesizeToCache(settings, apiKey, chunks[0], overrideVoiceId, tone, ct);
                });

                bool playbackNotified = false;
                try
                {
                    for (int i = 0; i < chunks.Count; i++)
                    {
                        if (ct.IsCancellationRequested)
                        {
                            batch.Interrupted = true;
                            batch.DiscardedChunkCount = chunks.Count - i;
                            break;
                        }

                        TtsSynthesisResult current;
                        try
                        {
                            nextTask.Wait(ct);
                            current = nextTask.Result;
                        }
                        catch (OperationCanceledException)
                        {
                            batch.Interrupted = true;
                            batch.DiscardedChunkCount = chunks.Count - i;
                            break;
                        }
                        catch (AggregateException aex)
                        {
                            Exception inner = aex.Flatten().InnerException;
                            if (inner is OperationCanceledException || ct.IsCancellationRequested)
                            {
                                batch.Interrupted = true;
                                batch.DiscardedChunkCount = chunks.Count - i;
                                break;
                            }
                            throw inner ?? aex;
                        }

                        if (ct.IsCancellationRequested)
                        {
                            batch.Interrupted = true;
                            batch.DiscardedChunkCount = chunks.Count - i;
                            break;
                        }

                        if (i == 0) batch.FirstChunkLatencyMs = totalSw.ElapsedMilliseconds;
                        if (current.FromCache) batch.CacheHits++;
                        batch.Chunks.Add(current);

                        // 后台预合成下一句，压缩段间停顿
                        if (i + 1 < chunks.Count && !ct.IsCancellationRequested)
                        {
                            string nextText = chunks[i + 1];
                            nextTask = Task.Run(delegate
                            {
                                return SynthesizeToCache(settings, apiKey, nextText, overrideVoiceId, tone, ct);
                            });
                        }

                        if (playAudio)
                        {
                            if (!playbackNotified)
                            {
                                playbackNotified = true;
                                MarkSpeaking(session.Generation, true);
                                if (onBeforePlay != null) onBeforePlay();
                            }
                            if (onChunkStarting != null)
                            {
                                try { onChunkStarting(chunks[i]); } catch { }
                            }
                            if (batch.FirstAudioStartMs < 0) batch.FirstAudioStartMs = totalSw.ElapsedMilliseconds;
                            PlayAudioFileInternal(current.WavPath, ct);
                            batch.PlayedChunkCount++;
                            if (ct.IsCancellationRequested)
                            {
                                batch.Interrupted = true;
                                batch.DiscardedChunkCount = chunks.Count - (i + 1);
                                break;
                            }
                        }
                        else
                        {
                            batch.PlayedChunkCount++;
                        }
                    }
                }
                finally
                {
                    MarkSpeaking(session.Generation, false);
                    if (playbackNotified && onAfterPlay != null)
                        onAfterPlay();
                    EndSpeechSession(session);
                }
            }

            batch.TotalElapsedMs = totalSw.ElapsedMilliseconds;
            return batch;
        }

        /// <summary>
        /// 调用 MiniMax /v1/voice_design 设计自定义音色（川上富江风默认模板可覆盖）。
        /// 遵循总纲 K07：必须显式确认计费（userConfirmedCost == true）后才允许发请求。
        /// </summary>
        public VoiceDesignResult DesignVoice(
            AssistantSettings settings,
            string apiKey,
            string prompt,
            string previewText,
            string customVoiceId,
            bool userConfirmedCost)
        {
            if (!userConfirmedCost)
            {
                throw new InvalidOperationException(
                    "已拦截 voice_design 调用（K07 计费保护）：MiniMax 新建自定义 voice_id 及试听可能产生计费/初始化额度消耗。请在确认后加 --confirm-cost，或改用 `probe set-voice <已有voice_id>`。");
            }
            if (settings == null) throw new ArgumentNullException("settings");
            if (String.IsNullOrWhiteSpace(apiKey))
                throw new InvalidOperationException("未配置 MiniMax API Key。请先运行 `probe set-key` 或设置环境变量 MINIMAX_API_KEY。");

            string effectivePrompt = String.IsNullOrWhiteSpace(prompt) ? settings.VoiceDesignPrompt : prompt.Trim();
            string effectivePreview = String.IsNullOrWhiteSpace(previewText) ? settings.VoiceDesignPreviewText : previewText.Trim();

            Stopwatch sw = Stopwatch.StartNew();
            string url = settings.MiniMaxApiBase.TrimEnd('/') + "/voice_design";
            Dictionary<string, object> payload = new Dictionary<string, object>
            {
                { "prompt", effectivePrompt },
                { "preview_text", effectivePreview },
                { "aigc_watermark", false }
            };
            if (!String.IsNullOrWhiteSpace(customVoiceId))
                payload["voice_id"] = customVoiceId.Trim();

            string respBody = PostJson(url, apiKey, serializer.Serialize(payload), 60000);
            Dictionary<string, object> root = serializer.Deserialize<Dictionary<string, object>>(respBody);
            CheckBaseResp(root, "voice_design");

            string returnedVoiceId = ExtractTopString(root, "voice_id");
            string trialHex = ExtractTopString(root, "trial_audio");
            if (String.IsNullOrWhiteSpace(returnedVoiceId))
                throw new InvalidOperationException("voice_design 响应缺少 voice_id 字段：" + respBody);

            string trialPath = "";
            int audioBytesLen = 0;
            if (!String.IsNullOrWhiteSpace(trialHex))
            {
                byte[] audioBytes = DecodeHex(trialHex);
                audioBytesLen = audioBytes.Length;
                string ext = DetectAudioExtension(audioBytes);
                trialPath = Path.Combine(
                    store.VoiceCacheDirectory,
                    "_design",
                    SanitizePathSegment(returnedVoiceId) + "_preview" + ext);
                SettingsStore.WriteAllBytesAtomic(trialPath, audioBytes);
            }

            sw.Stop();
            return new VoiceDesignResult
            {
                VoiceId = returnedVoiceId,
                TrialAudioPath = trialPath,
                AudioBytes = audioBytesLen,
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }

        internal void PlayAudioFileInternal(string path, CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested) return;
            if (customAudioPlayer != null)
            {
                customAudioPlayer(path, cancellationToken);
                return;
            }
            PlayAudioFile(path, cancellationToken);
        }

        public static void PlayAudioFile(string path)
        {
            PlayAudioFile(path, CancellationToken.None);
        }

        public static void PlayAudioFile(string path, CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested) return;
            if (String.IsNullOrWhiteSpace(path) || !File.Exists(path))
                throw new FileNotFoundException("待播放音频文件不存在：" + path, path);

            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext == ".wav")
            {
                using (SoundPlayer player = new SoundPlayer(path))
                using (CancellationTokenRegistration reg = cancellationToken.Register(delegate
                {
                    try { player.Stop(); } catch { }
                    try { PlaySoundW(null, IntPtr.Zero, SND_PURGE); } catch { }
                }))
                {
                    if (cancellationToken.IsCancellationRequested) return;
                    player.PlaySync();
                }
                return;
            }

            // MP3 等格式走系统内置 winmm MCI（零第三方依赖，轮询支持取消打断）
            string alias = "jarvis_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            StringBuilder errBuf = new StringBuilder(128);
            int openRes = mciSendStringW("open \"" + path + "\" type mpegvideo alias " + alias, errBuf, errBuf.Capacity, IntPtr.Zero);
            if (openRes != 0)
                throw new InvalidOperationException("系统 MCI 打开试听音频失败（错误码 " + openRes + "），文件已保存至：" + path);
            try
            {
                if (!cancellationToken.CanBeCanceled)
                {
                    mciSendStringW("play " + alias + " wait", errBuf, errBuf.Capacity, IntPtr.Zero);
                }
                else
                {
                    mciSendStringW("play " + alias, errBuf, errBuf.Capacity, IntPtr.Zero);
                    StringBuilder statusBuf = new StringBuilder(64);
                    while (!cancellationToken.IsCancellationRequested)
                    {
                        statusBuf.Clear();
                        mciSendStringW("status " + alias + " mode", statusBuf, statusBuf.Capacity, IntPtr.Zero);
                        if (!String.Equals(statusBuf.ToString().Trim(), "playing", StringComparison.OrdinalIgnoreCase))
                            break;
                        cancellationToken.WaitHandle.WaitOne(20);
                    }
                    if (cancellationToken.IsCancellationRequested)
                    {
                        mciSendStringW("stop " + alias, errBuf, errBuf.Capacity, IntPtr.Zero);
                    }
                }
            }
            finally
            {
                mciSendStringW("close " + alias, errBuf, errBuf.Capacity, IntPtr.Zero);
            }
        }

        /// <summary>
        /// 播放极短、柔和的内存合成科幻提示音（零外部音频文件依赖）。
        /// </summary>
        public static void PlayChime(bool isWake)
        {
            try
            {
                int sampleRate = 24000;
                int totalMs = isWake ? 140 : 100;
                int samples = sampleRate * totalMs / 1000;
                byte[] pcm = new byte[samples * 2];
                double f1 = isWake ? 587.33 : 523.25;
                double f2 = isWake ? 880.00 : 659.25;

                for (int i = 0; i < samples; i++)
                {
                    double t = (double)i / sampleRate;
                    double progress = (double)i / samples;
                    double freq = progress < 0.45 ? f1 : f2;
                    double env = Math.Sin(Math.PI * progress);
                    env = env * env;
                    double val = Math.Sin(2.0 * Math.PI * freq * t) * env * 0.16;
                    short s = (short)Math.Max(-32767, Math.Min(32767, (int)(val * 32767.0)));
                    pcm[i * 2] = (byte)(s & 0xFF);
                    pcm[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
                }

                byte[] wav = WrapPcmAsWav(pcm, sampleRate, 1, 16);
                using (MemoryStream ms = new MemoryStream(wav))
                using (SoundPlayer player = new SoundPlayer(ms))
                {
                    player.PlaySync();
                }
            }
            catch
            {
            }
        }

        public static List<string> SplitSentences(string text, int maxChunkLen)
        {
            List<string> result = new List<string>();
            if (String.IsNullOrWhiteSpace(text)) return result;

            string trimmed = text.Trim();
            if (trimmed.Length <= maxChunkLen)
            {
                result.Add(trimmed);
                return result;
            }

            char[] majorStops = new[] { '。', '！', '？', '!', '?', '；', ';', '\n' };
            char[] minorStops = new[] { '，', ',', '、' };

            List<string> rawParts = SplitKeepingDelimiters(trimmed, majorStops);
            List<string> refined = new List<string>();
            foreach (string part in rawParts)
            {
                if (part.Length <= maxChunkLen + 12)
                {
                    refined.Add(part);
                }
                else
                {
                    List<string> subs = SplitKeepingDelimiters(part, minorStops);
                    StringBuilder buf = new StringBuilder();
                    foreach (string s in subs)
                    {
                        if (buf.Length > 0 && buf.Length + s.Length > maxChunkLen + 8)
                        {
                            refined.Add(buf.ToString().Trim());
                            buf.Clear();
                        }
                        buf.Append(s);
                    }
                    if (buf.Length > 0) refined.Add(buf.ToString().Trim());
                }
            }

            // 合并过短碎片（如 <= 4 字），减少请求次数同时保证首句短快
            foreach (string seg in refined)
            {
                string s = seg.Trim();
                if (String.IsNullOrEmpty(s)) continue;
                if (result.Count > 0 && s.Length <= 4 && result[result.Count - 1].Length + s.Length <= maxChunkLen + 8)
                {
                    result[result.Count - 1] = result[result.Count - 1] + s;
                }
                else
                {
                    result.Add(s);
                }
            }
            return result;
        }

        public static byte[] WrapPcmAsWav(byte[] pcmBytes, int sampleRate, short channels, short bitsPerSample)
        {
            if (pcmBytes == null) throw new ArgumentNullException("pcmBytes");
            if (pcmBytes.Length >= 12 &&
                pcmBytes[0] == (byte)'R' && pcmBytes[1] == (byte)'I' &&
                pcmBytes[2] == (byte)'F' && pcmBytes[3] == (byte)'F')
            {
                return pcmBytes;
            }

            int byteRate = sampleRate * channels * (bitsPerSample / 8);
            short blockAlign = (short)(channels * (bitsPerSample / 8));
            int dataSize = pcmBytes.Length;

            using (MemoryStream ms = new MemoryStream(44 + dataSize))
            using (BinaryWriter bw = new BinaryWriter(ms))
            {
                bw.Write(Encoding.ASCII.GetBytes("RIFF"));
                bw.Write(36 + dataSize);
                bw.Write(Encoding.ASCII.GetBytes("WAVE"));
                bw.Write(Encoding.ASCII.GetBytes("fmt "));
                bw.Write(16);
                bw.Write((short)1); // PCM
                bw.Write(channels);
                bw.Write(sampleRate);
                bw.Write(byteRate);
                bw.Write(blockAlign);
                bw.Write(bitsPerSample);
                bw.Write(Encoding.ASCII.GetBytes("data"));
                bw.Write(dataSize);
                bw.Write(pcmBytes);
                bw.Flush();
                return ms.ToArray();
            }
        }

        public static byte[] DecodeHex(string hex)
        {
            if (String.IsNullOrWhiteSpace(hex)) return new byte[0];
            string cleaned = hex.Trim();
            if ((cleaned.Length & 1) != 0)
                throw new FormatException("十六进制音频长度必须为偶数。");

            byte[] bytes = new byte[cleaned.Length / 2];
            for (int i = 0; i < bytes.Length; i++)
            {
                int hi = HexVal(cleaned[i * 2]);
                int lo = HexVal(cleaned[i * 2 + 1]);
                if (hi < 0 || lo < 0) throw new FormatException("非法十六进制字符。");
                bytes[i] = (byte)((hi << 4) | lo);
            }
            return bytes;
        }

        public static string DetectAudioExtension(byte[] data)
        {
            if (data != null && data.Length >= 4)
            {
                if (data[0] == (byte)'R' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'F')
                    return ".wav";
                if (data[0] == (byte)'f' && data[1] == (byte)'L' && data[2] == (byte)'a' && data[3] == (byte)'C')
                    return ".flac";
            }
            return ".mp3";
        }

        private static List<string> SplitKeepingDelimiters(string text, char[] delimiters)
        {
            List<string> list = new List<string>();
            int start = 0;
            for (int i = 0; i < text.Length; i++)
            {
                if (Array.IndexOf(delimiters, text[i]) >= 0)
                {
                    string chunk = text.Substring(start, i - start + 1).Trim();
                    if (!String.IsNullOrEmpty(chunk)) list.Add(chunk);
                    start = i + 1;
                }
            }
            if (start < text.Length)
            {
                string tail = text.Substring(start).Trim();
                if (!String.IsNullOrEmpty(tail)) list.Add(tail);
            }
            return list;
        }

        private static string PostJson(string url, string apiKey, string jsonBody, int timeoutMs)
        {
            return PostJsonCancellable(url, apiKey, jsonBody, timeoutMs, CancellationToken.None);
        }

        private static string PostJsonCancellable(string url, string apiKey, string jsonBody, int timeoutMs, CancellationToken cancellationToken)
        {
            using (HttpClient client = new HttpClient())
            {
                client.Timeout = TimeSpan.FromMilliseconds(timeoutMs);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                using (StringContent content = new StringContent(jsonBody, Encoding.UTF8, "application/json"))
                {
                    HttpResponseMessage resp = client.PostAsync(url, content, cancellationToken).GetAwaiter().GetResult();
                    cancellationToken.ThrowIfCancellationRequested();
                    string body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    if (!resp.IsSuccessStatusCode)
                    {
                        throw new InvalidOperationException(
                            String.Format("MiniMax 请求失败 HTTP {0}：{1}", (int)resp.StatusCode, Truncate(body, 400)));
                    }
                    return body;
                }
            }
        }

        private static void CheckBaseResp(Dictionary<string, object> root, string apiName)
        {
            if (root == null) throw new InvalidOperationException(apiName + " 返回了空 JSON。");
            object brObj;
            if (root.TryGetValue("base_resp", out brObj))
            {
                Dictionary<string, object> br = brObj as Dictionary<string, object>;
                if (br != null)
                {
                    object codeObj;
                    if (br.TryGetValue("status_code", out codeObj) && codeObj != null)
                    {
                        int code = Convert.ToInt32(codeObj);
                        if (code != 0)
                        {
                            string msg = br.ContainsKey("status_msg") ? Convert.ToString(br["status_msg"]) : "";
                            string hint = code == 1008 ? "（提示：MiniMax 账户余额不足或新建音色初始化额度不足）" : "";
                            throw new InvalidOperationException(
                                String.Format("MiniMax {0} 业务错误 [{1}] {2}{3}", apiName, code, msg, hint));
                        }
                    }
                }
            }
        }

        private static string ExtractTopString(Dictionary<string, object> dict, string key)
        {
            object v;
            if (dict != null && dict.TryGetValue(key, out v) && v != null)
                return Convert.ToString(v);
            return "";
        }

        private static string ExtractNestedString(Dictionary<string, object> dict, string parent, string child)
        {
            object pObj;
            if (dict != null && dict.TryGetValue(parent, out pObj))
            {
                Dictionary<string, object> sub = pObj as Dictionary<string, object>;
                if (sub != null) return ExtractTopString(sub, child);
            }
            return "";
        }

        private static int HexVal(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            if (c >= 'A' && c <= 'F') return c - 'A' + 10;
            return -1;
        }

        private static string SanitizePathSegment(string s)
        {
            StringBuilder sb = new StringBuilder(s.Length);
            char[] invalid = Path.GetInvalidFileNameChars();
            for (int i = 0; i < s.Length; i++)
            {
                char ch = s[i];
                if (Array.IndexOf(invalid, ch) >= 0 || ch == '.' || ch == ' ')
                    sb.Append('_');
                else
                    sb.Append(ch);
            }
            string res = sb.ToString().Trim('_');
            return String.IsNullOrEmpty(res) ? "default" : res;
        }

        private static string ComputeSha256Hex(string input)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(input));
                StringBuilder sb = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++)
                    sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }

        private static string Truncate(string s, int max)
        {
            if (String.IsNullOrEmpty(s) || s.Length <= max) return s ?? "";
            return s.Substring(0, max) + "...";
        }
    }
}
