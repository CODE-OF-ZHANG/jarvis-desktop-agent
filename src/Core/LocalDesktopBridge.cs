using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace DesktopAssistant
{
    public interface IAssistantPopupPresenter : IDisposable
    {
        void ShowState(
            string state,
            string title,
            string text,
            string subtext,
            int level,
            int ttlMs,
            string confirmId,
            List<AssistantCardAction> actions,
            Action<string, string, string> onActionResolved);
        void Clear();
    }

    public interface ILocalAudioBackend
    {
        bool GetState(out AudioStateInfo state);
        bool SetVolumePercent(int percent);
        bool AdjustVolumeDelta(int percentDelta);
        bool SetMute(bool? muted);
    }

    public interface ILocalMediaBackend
    {
        bool GetState(out MediaStateInfo state);
        bool Play();
        bool Pause();
        bool PlayPause();
        bool Next();
        bool Previous();
    }

    /// <summary>
    /// 独立版直接访问 CoreAudio / SMTC / 浮卡，只有常驻实例持有本地计时器。
    /// </summary>
    public sealed class LocalDesktopBridge : IIslandControlClient, IDisposable
    {
        private readonly ILocalAudioBackend localAudio;
        private readonly ILocalMediaBackend localMedia;
        private readonly LocalFocusTimer localFocus;
        private readonly IslandControlClient focusClient;
        private readonly FocusPipe focusPipe;
        private readonly IAssistantPopupPresenter popupPresenter;
        private readonly object confirmLock = new object();
        private readonly object displayLock = new object();
        private string activeActionId = "";
        private readonly Dictionary<string, ConfirmResultInfo> localConfirms =
            new Dictionary<string, ConfirmResultInfo>(StringComparer.Ordinal);

        private bool disposed;

        public event Action<int> LocalFocusFinished;
        public event Action<string, string, string> ActionResolved;

        public bool IsBusyCard
        {
            get
            {
                lock (confirmLock) if (activeActionId.Length != 0) return true;
                return ActionLease.InUse;
            }
        }

        public static LocalDesktopBridge ForDaemon(SettingsStore store, IAssistantPopupPresenter popup,
            Func<DateTime> utcNowProvider = null)
        {
            return new LocalDesktopBridge(popup, null, null, utcNowProvider, store, false);
        }

        public static LocalDesktopBridge ForCli(SettingsStore store, IAssistantPopupPresenter popup)
        {
            return new LocalDesktopBridge(popup, null, null, null, store, true);
        }

        public void StartFocusService()
        {
            if (focusPipe != null) focusPipe.Start();
        }

        public void AcknowledgeFocusNotification()
        {
            if (localFocus != null) localFocus.AcknowledgeNotification();
        }

        public string PipeName
        {
            get { return "local-standalone"; }
        }

        public LocalDesktopBridge(IAssistantPopupPresenter popupPresenter)
            : this(popupPresenter, null, null, null)
        {
        }

        public LocalDesktopBridge(
            IAssistantPopupPresenter popupPresenter,
            ILocalAudioBackend localAudio,
            ILocalMediaBackend localMedia,
            Func<DateTime> utcNowProvider)
            : this(popupPresenter, localAudio, localMedia, utcNowProvider, null, false)
        {
        }

        private LocalDesktopBridge(
            IAssistantPopupPresenter popupPresenter,
            ILocalAudioBackend localAudio, ILocalMediaBackend localMedia, Func<DateTime> utcNowProvider,
            SettingsStore store, bool cli)
        {
            this.popupPresenter = popupPresenter;
            this.localAudio = localAudio ?? new LocalCoreAudioBackend();
            this.localMedia = localMedia ?? new LocalSmtcMediaBackend();
            if (cli)
            {
                focusClient = new IslandControlClient(FocusPipe.Name(store.DataDirectory), 350, 1500);
                return;
            }
            if (store == null) localFocus = new LocalFocusTimer(utcNowProvider);
            else
            {
                localFocus = new LocalFocusTimer(utcNowProvider, Path.Combine(store.DataDirectory, "focus.json"), popupPresenter != null);
                focusPipe = new FocusPipe(store.DataDirectory, localFocus);
            }
            this.localFocus.Finished += delegate (int mins)
            {
                Action<int> handler = LocalFocusFinished;
                if (handler != null) handler(mins);
            };
        }

        public IslandPipeResponse Ping()
        {
            return OkData(new Dictionary<string, object> { { "mode", "local-standalone" } });
        }

        public IslandPipeResponse GetStatus()
        {
            return OkData(new Dictionary<string, object>
            {
                { "mode", "local-standalone" },
                { "themeId", "crimson-obsidian" }
            });
        }

        public IslandPipeResponse MediaGetState(out MediaStateInfo state)
        {
            state = new MediaStateInfo();
            bool ok = localMedia != null && localMedia.GetState(out state);
            if (!ok) return IslandPipeResponse.Fail("media_unavailable");
            return OkData(null);
        }

        public IslandPipeResponse MediaPlayPause()
        {
            return (localMedia != null && localMedia.PlayPause())
                ? OkData(null)
                : IslandPipeResponse.Fail("no_active_session");
        }

        public IslandPipeResponse MediaPlay()
        {
            return (localMedia != null && localMedia.Play())
                ? OkData(null)
                : IslandPipeResponse.Fail("no_active_session");
        }

        public IslandPipeResponse MediaPause()
        {
            return (localMedia != null && localMedia.Pause())
                ? OkData(null)
                : IslandPipeResponse.Fail("no_active_session");
        }

        public IslandPipeResponse MediaNext()
        {
            return (localMedia != null && localMedia.Next())
                ? OkData(null)
                : IslandPipeResponse.Fail("no_active_session");
        }

        public IslandPipeResponse MediaPrev()
        {
            return (localMedia != null && localMedia.Previous())
                ? OkData(null)
                : IslandPipeResponse.Fail("no_active_session");
        }

        public IslandPipeResponse AudioGetState(out AudioStateInfo state)
        {
            state = new AudioStateInfo();
            bool ok = localAudio != null && localAudio.GetState(out state);
            return ok ? OkData(null) : IslandPipeResponse.Fail("audio_unavailable");
        }

        public IslandPipeResponse AudioVolumeDelta(int percentDelta)
        {
            return (localAudio != null && localAudio.AdjustVolumeDelta(percentDelta))
                ? OkData(null)
                : IslandPipeResponse.Fail("audio_unavailable");
        }

        public IslandPipeResponse AudioSetVolume(int percent)
        {
            return (localAudio != null && localAudio.SetVolumePercent(percent))
                ? OkData(null)
                : IslandPipeResponse.Fail("audio_unavailable");
        }

        public IslandPipeResponse AudioSetMute(bool? muted)
        {
            return (localAudio != null && localAudio.SetMute(muted))
                ? OkData(null)
                : IslandPipeResponse.Fail("audio_unavailable");
        }

        public IslandPipeResponse FocusGetState(out FocusStateInfo state)
        {
            if (focusClient != null) return MapFocusError(focusClient.FocusGetState(out state));
            IslandPipeResponse result = localFocus.Request("focus.getState", 0);
            state = IslandControlClient.ParseFocusState(result.Data);
            return result;
        }

        private static IslandPipeResponse MapFocusError(IslandPipeResponse result)
        {
            if (result.Error == "island_offline") return IslandPipeResponse.Fail("assistant_offline");
            if (result.Error == "pipe_timeout") return IslandPipeResponse.Fail("focus_timeout");
            return result;
        }

        public IslandPipeResponse FocusStart(int minutes)
        {
            if (minutes < 1 || minutes > 180)
                return IslandPipeResponse.Fail("invalid_minutes");
            if (focusClient != null) return MapFocusError(focusClient.FocusStart(minutes));
            return localFocus.Request("focus.start", minutes);
        }

        public IslandPipeResponse FocusPause()
        {
            if (focusClient != null) return MapFocusError(focusClient.FocusPause());
            return localFocus.Request("focus.pause", 0);
        }

        public IslandPipeResponse FocusResume()
        {
            if (focusClient != null) return MapFocusError(focusClient.FocusResume());
            return localFocus.Request("focus.resume", 0);
        }

        public IslandPipeResponse FocusReset()
        {
            if (focusClient != null) return MapFocusError(focusClient.FocusReset());
            return localFocus.Request("focus.reset", 0);
        }

        public IslandPipeResponse SetAssistantState(
            string state,
            string title,
            string text,
            string subtext,
            int level,
            int ttlMs,
            bool? micOwned,
            string confirmId,
            List<AssistantCardAction> actions,
            bool passive)
        {
            string id = (confirmId ?? "").Trim();
            bool exclusive = state == "confirm" || state == "executing";
            if (exclusive && (id.Length == 0 || actions == null || actions.Count == 0))
                return IslandPipeResponse.Fail("invalid_card");
            if (popupPresenter == null && id.Length != 0) return IslandPipeResponse.Fail("card_unavailable");

            // Never hold confirmLock across a synchronous STA render: a pending click
            // on the UI thread must be able to complete its callback.
            lock (displayLock)
            {
                if (disposed) return IslandPipeResponse.Fail("card_unavailable");
                ConfirmResultInfo slot = null;
                lock (confirmLock)
                {
                    if (activeActionId.Length != 0) return IslandPipeResponse.Fail("card_busy");
                    if (id.Length != 0)
                    {
                        if (localConfirms.Count > 32) localConfirms.Clear();
                        slot = new ConfirmResultInfo { ConfirmId = id };
                        localConfirms[id] = slot;
                        if (exclusive) activeActionId = id;
                    }
                }
                try
                {
                    if (popupPresenter != null)
                        popupPresenter.ShowState(state, title, text, subtext, level, ttlMs, id, actions,
                            delegate(string clicked, string status, string actionId)
                            {
                                if (id != clicked || slot == null) return;
                                bool shouldNotify = false;
                                string resolvedStatus = String.IsNullOrWhiteSpace(status) ? "cancelled" : status.Trim().ToLowerInvariant();
                                string resolvedAction = actionId ?? "";
                                lock (confirmLock)
                                {
                                    ConfirmResultInfo current;
                                    if (localConfirms.TryGetValue(id, out current) && current == slot &&
                                        String.Equals(current.Status, "pending", StringComparison.OrdinalIgnoreCase))
                                    {
                                        localConfirms[id] = new ConfirmResultInfo
                                        {
                                            ConfirmId = id,
                                            Status = resolvedStatus,
                                            ActionId = resolvedAction
                                        };
                                        shouldNotify = true;
                                    }
                                }
                                if (shouldNotify)
                                {
                                    Action<string, string, string> handler = ActionResolved;
                                    if (handler != null)
                                    {
                                        try { handler(id, resolvedStatus, resolvedAction); } catch { }
                                    }
                                }
                            });
                }
                catch
                {
                    lock (confirmLock)
                    {
                        localConfirms.Remove(id);
                        activeActionId = "";
                    }
                    return IslandPipeResponse.Fail("card_unavailable");
                }
            }
            return OkData(new Dictionary<string, object> { { "presenter", "local-popup" } });
        }

        public void EndActionCard(string id)
        {
            if (String.IsNullOrEmpty(id)) return;
            lock (displayLock)
            {
                lock (confirmLock)
                {
                    if (id != activeActionId) return;
                    activeActionId = "";
                    localConfirms.Remove(id);
                }
                var card = popupPresenter as AssistantPopupCard;
                if (card != null) card.EndActionCard(id);
                else if (popupPresenter != null) popupPresenter.Clear();
            }
        }

        public void CancelActionCards()
        {
            lock (displayLock)
            {
                lock (confirmLock)
                {
                    if (activeActionId.Length != 0)
                        localConfirms[activeActionId] = new ConfirmResultInfo { ConfirmId = activeActionId, Status = "cancelled" };
                    activeActionId = "";
                    List<string> pendingIds = new List<string>();
                    foreach (KeyValuePair<string, ConfirmResultInfo> kv in localConfirms)
                    {
                        if (kv.Value != null && String.Equals(kv.Value.Status, "pending", StringComparison.OrdinalIgnoreCase))
                            pendingIds.Add(kv.Key);
                    }
                    for (int i = 0; i < pendingIds.Count; i++)
                    {
                        localConfirms[pendingIds[i]] = new ConfirmResultInfo { ConfirmId = pendingIds[i], Status = "cancelled" };
                    }
                }
                if (popupPresenter != null) popupPresenter.Clear();
            }
        }

        public IslandPipeResponse ClearAssistantState(bool? micOwned, bool passive)
        {
            lock (displayLock)
            {
                if (IsBusyCard) return IslandPipeResponse.Fail("card_busy");
                if (popupPresenter != null) popupPresenter.Clear();
            }
            return OkData(null);
        }

        public IslandPipeResponse GetConfirmResult(string confirmId, out ConfirmResultInfo result)
        {
            result = null;
            if (String.IsNullOrWhiteSpace(confirmId))
                return IslandPipeResponse.Fail("invalid_request");

            string key = confirmId.Trim();
            lock (confirmLock)
            {
                ConfirmResultInfo local;
                if (localConfirms.TryGetValue(key, out local))
                {
                    result = new ConfirmResultInfo
                    {
                        ConfirmId = local.ConfirmId,
                        Status = local.Status,
                        ActionId = local.ActionId
                    };
                    return OkData(null);
                }
            }

            return IslandPipeResponse.Fail("not_found");
        }

        public IslandPipeResponse SetTheme(string themeId)
        {
            return OkData(null);
        }

        public void RecordLocalConfirmResolution(string confirmId, string status, string actionId)
        {
            if (String.IsNullOrWhiteSpace(confirmId)) return;
            string key = confirmId.Trim();
            string resolvedStatus = String.IsNullOrWhiteSpace(status) ? "cancelled" : status.Trim().ToLowerInvariant();
            string resolvedAction = actionId ?? "";
            bool transitioned = false;
            lock (confirmLock)
            {
                ConfirmResultInfo existing;
                if (!localConfirms.TryGetValue(key, out existing) ||
                    !String.Equals(existing.Status, "pending", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                localConfirms[key] = new ConfirmResultInfo
                {
                    ConfirmId = key,
                    Status = resolvedStatus,
                    ActionId = resolvedAction
                };
                transitioned = true;
            }
            if (transitioned)
            {
                Action<string, string, string> handler = ActionResolved;
                if (handler != null)
                {
                    try { handler(key, resolvedStatus, resolvedAction); } catch { }
                }
            }
        }

        private static IslandPipeResponse OkData(Dictionary<string, object> data)
        {
            return new IslandPipeResponse
            {
                Ok = true,
                Error = "",
                Data = data ?? new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            };
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            lock (confirmLock)
            {
                activeActionId = "";
                localConfirms.Clear();
            }
            if (focusPipe != null) focusPipe.Dispose();
            if (localFocus != null) localFocus.Dispose();
            if (popupPresenter != null)
            {
                try { popupPresenter.Dispose(); } catch { }
            }
        }
    }

    /// <summary>
    /// 本地专注计时器（1–180 分钟）。
    /// </summary>
    public sealed class LocalFocusTimer : IDisposable
    {
        private sealed class Round
        {
            public string Instance { get; set; }
            public int Revision { get; set; }
            public string Status { get; set; }
            public int SelectedMinutes { get; set; }
            public long RemainingMs { get; set; }
            public long DeadlineUtcTicks { get; set; }
            public bool FinishedNotified { get; set; }

            public Round Copy() { return (Round)MemberwiseClone(); }

            public bool Valid()
            {
                Guid id;
                if (SelectedMinutes < 1 || SelectedMinutes > 180 || Revision < 0 ||
                    RemainingMs < 0 || RemainingMs > SelectedMinutes * 60000L) return false;
                if (Status == "idle") return RemainingMs == 0 && DeadlineUtcTicks == 0 && !FinishedNotified;
                if (!Guid.TryParseExact(Instance, "N", out id)) return false;
                if (Status == "finished") return RemainingMs == 0 && DeadlineUtcTicks == 0;
                if (FinishedNotified || RemainingMs <= 0) return false;
                if (Status == "paused") return DeadlineUtcTicks == 0;
                return Status == "running" && DeadlineUtcTicks > 0 && DeadlineUtcTicks <= DateTime.MaxValue.Ticks;
            }
        }

        private readonly object gate = new object();
        private readonly Func<DateTime> utcNow;
        private readonly string file;
        private readonly bool waitForDisplay;
        private readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 4096, RecursionLimit = 4 };
        private Timer timer;
        private bool ready;
        private bool corrupt;
        private bool deliveryStarted;
        private bool retryAcknowledgement;
        private Round current = new Round { Status = "idle", SelectedMinutes = 25 };
        public event Action<int> Finished;

        public LocalFocusTimer(Func<DateTime> utcNowProvider) : this(utcNowProvider, null)
        {
            Activate();
        }

        internal LocalFocusTimer(Func<DateTime> utcNowProvider, string file, bool waitForDisplay = false)
        {
            utcNow = utcNowProvider ?? delegate { return DateTime.UtcNow; };
            this.file = file;
            this.waitForDisplay = waitForDisplay;
        }

        internal void Activate()
        {
            lock (gate)
            {
                if (ready) return;
                try
                {
                    if (file != null && File.Exists(file))
                    {
                        if (new FileInfo(file).Length > 4096 ||
                            (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                            throw new InvalidDataException();
                        Round saved = json.Deserialize<Round>(File.ReadAllText(file));
                        if (saved == null || !saved.Valid()) throw new InvalidDataException();
                        current = saved;
                    }
                }
                catch { corrupt = true; }
                ready = true;
                timer = new Timer(OnTick, null, 1000, 1000);
            }
            Request("focus.getState", 0);
        }

        public bool Start(int minutes) { return Request("focus.start", minutes).Ok; }
        public bool Pause() { return Request("focus.pause", 0).Ok; }
        public bool Resume() { return Request("focus.resume", 0).Ok; }
        public void Reset() { Request("focus.reset", 0); }
        public FocusStateInfo GetState() { return IslandControlClient.ParseFocusState(Request("focus.getState", 0).Data); }

        private void OnTick(object ignored)
        {
            lock (gate)
            {
                if (retryAcknowledgement) AcknowledgeNotification();
                if (!ready || current.Status != "running") return;
            }
            Request("focus.getState", 0);
        }

        // A deferred card must survive shutdown. An acknowledged card should not replay.
        internal void AcknowledgeNotification()
        {
            lock (gate)
            {
                if (!ready || current.Status != "finished" || current.FinishedNotified || !deliveryStarted) return;
                var done = current.Copy();
                done.FinishedNotified = true;
                try { Commit(done); retryAcknowledgement = false; }
                catch { retryAcknowledgement = true; }
            }
        }

        // Persist each transition before publishing it or firing its one-shot event.
        private void Commit(Round next)
        {
            next.Revision = current.Revision + 1;
            if (file != null) SettingsStore.WriteAllTextAtomic(file, json.Serialize(next));
            current = next;
            if (current.Status != "finished") deliveryStarted = retryAcknowledgement = false;
        }

        private int EvaluateLocked(long now)
        {
            if (current.Status == "finished" && !current.FinishedNotified && !deliveryStarted)
            {
                deliveryStarted = true;
                if (!waitForDisplay) AcknowledgeNotification();
                return current.SelectedMinutes;
            }
            if (current.Status != "running") return 0;
            long ticks = current.DeadlineUtcTicks - now;
            if (ticks <= 0)
            {
                var finished = current.Copy();
                finished.Status = "finished";
                finished.DeadlineUtcTicks = finished.RemainingMs = 0;
                finished.FinishedNotified = !waitForDisplay;
                Commit(finished);
                deliveryStarted = true;
                return finished.SelectedMinutes;
            }
            long remaining = (ticks + TimeSpan.TicksPerMillisecond - 1) / TimeSpan.TicksPerMillisecond;
            if (remaining > current.RemainingMs)
            {
                // A backward clock jump must not add time to the last observed balance.
                var adjusted = current.Copy();
                adjusted.DeadlineUtcTicks = now + adjusted.RemainingMs * TimeSpan.TicksPerMillisecond;
                Commit(adjusted);
            }
            else current.RemainingMs = remaining;
            return 0;
        }

        internal IslandPipeResponse Request(string op, int minutes)
        {
            int notify = 0;
            try
            {
                lock (gate)
                {
                    if (!ready) return IslandPipeResponse.Fail("assistant_offline");
                    if (corrupt) return IslandPipeResponse.Fail("focus_storage");
                    long now = utcNow().Ticks;
                    notify = EvaluateLocked(now);
                    Round next = current.Copy();
                    switch (op)
                    {
                        case "focus.getState":
                            return new IslandPipeResponse
                            {
                                Ok = true,
                                Data = new Dictionary<string, object>
                                {
                                    { "instance", current.Instance ?? "" }, { "revision", current.Revision },
                                    { "status", current.Status }, { "selectedMinutes", current.SelectedMinutes },
                                    { "durationMs", current.SelectedMinutes * 60000L }, { "remainingMs", current.RemainingMs }
                                }
                            };
                        case "focus.start":
                            if (minutes < 1 || minutes > 180) return IslandPipeResponse.Fail("invalid_minutes");
                            if (current.Status == "running" || current.Status == "paused") return IslandPipeResponse.Fail("focus_active");
                            next = new Round { Instance = Guid.NewGuid().ToString("N"), SelectedMinutes = minutes, RemainingMs = minutes * 60000L };
                            next.Status = "running";
                            next.DeadlineUtcTicks = now + next.RemainingMs * TimeSpan.TicksPerMillisecond;
                            break;
                        case "focus.pause":
                            if (current.Status != "running") return IslandPipeResponse.Fail("invalid_state");
                            next.DeadlineUtcTicks = 0;
                            next.Status = "paused";
                            break;
                        case "focus.resume":
                            if (current.Status != "paused") return IslandPipeResponse.Fail("invalid_state");
                            next.DeadlineUtcTicks = now + next.RemainingMs * TimeSpan.TicksPerMillisecond;
                            next.Status = "running";
                            break;
                        case "focus.reset":
                            next = new Round { SelectedMinutes = current.SelectedMinutes, Status = "idle" };
                            break;
                        default:
                            return IslandPipeResponse.Fail("unsupported_operation");
                    }
                    Commit(next);
                    return new IslandPipeResponse { Ok = true };
                }
            }
            catch (Exception) { return IslandPipeResponse.Fail("focus_storage"); }
            finally
            {
                var callback = Finished;
                if (notify > 0 && callback != null) try { callback(notify); } catch { }
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                ready = false;
                if (timer != null) timer.Dispose();
                timer = null;
            }
        }
    }

    /// <summary>
    /// 本机 Core Audio 主音量控制（零外部依赖，操作直接同步系统音量与 Lume 灵动岛）。
    /// </summary>
    internal sealed class LocalCoreAudioBackend : ILocalAudioBackend
    {
        private static readonly Guid IID_IAudioEndpointVolume = new Guid("5CDF2C82-841E-4546-9722-0CF74078229A");
        private static readonly PROPERTYKEY PKEY_Device_FriendlyName = new PROPERTYKEY
        {
            fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"),
            pid = 14
        };
        private static Guid EventContextGuid = new Guid("6F28A0F3-3D8B-49A1-97B5-77CE948B11E2");

        public bool GetState(out AudioStateInfo state)
        {
            state = new AudioStateInfo();
            AudioStateInfo snap = state;
            return WithDefaultOutputVolume(delegate (IAudioEndpointVolume vol, string devName)
            {
                float scalar;
                bool muted;
                if (vol.GetMasterVolumeLevelScalar(out scalar) != 0) return false;
                if (vol.GetMute(out muted) != 0) muted = false;
                scalar = Math.Max(0f, Math.Min(1f, scalar));
                snap.Available = true;
                snap.Device = devName;
                snap.Volume = scalar;
                snap.Percent = (int)Math.Round(scalar * 100f);
                snap.Muted = muted;
                return true;
            });
        }

        public bool SetVolumePercent(int percent)
        {
            int clamped = Math.Max(0, Math.Min(100, percent));
            return WithDefaultOutputVolume(delegate (IAudioEndpointVolume vol, string devName)
            {
                Guid ctx = EventContextGuid;
                return vol.SetMasterVolumeLevelScalar(clamped / 100f, ref ctx) == 0;
            });
        }

        public bool AdjustVolumeDelta(int percentDelta)
        {
            return WithDefaultOutputVolume(delegate (IAudioEndpointVolume vol, string devName)
            {
                float scalar;
                if (vol.GetMasterVolumeLevelScalar(out scalar) != 0) return false;
                float next = Math.Max(0f, Math.Min(1f, scalar + percentDelta / 100f));
                Guid ctx = EventContextGuid;
                if (vol.SetMasterVolumeLevelScalar(next, ref ctx) != 0) return false;
                if (percentDelta > 0)
                {
                    bool muted;
                    if (vol.GetMute(out muted) == 0 && muted)
                        vol.SetMute(false, ref ctx);
                }
                return true;
            });
        }

        public bool SetMute(bool? muted)
        {
            return WithDefaultOutputVolume(delegate (IAudioEndpointVolume vol, string devName)
            {
                bool target;
                if (muted.HasValue)
                {
                    target = muted.Value;
                }
                else
                {
                    bool cur;
                    if (vol.GetMute(out cur) != 0) cur = false;
                    target = !cur;
                }
                Guid ctx = EventContextGuid;
                return vol.SetMute(target, ref ctx) == 0;
            });
        }

        private static bool WithDefaultOutputVolume(Func<IAudioEndpointVolume, string, bool> action)
        {
            IMMDeviceEnumerator enumerator = null;
            IMMDevice device = null;
            IAudioEndpointVolume vol = null;
            try
            {
                enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                if (enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eConsole, out device) != 0 || device == null)
                    return false;
                string name = ReadFriendlyName(device);
                Guid iid = IID_IAudioEndpointVolume;
                object obj;
                if (device.Activate(ref iid, 23, IntPtr.Zero, out obj) != 0 || obj == null)
                    return false;
                vol = (IAudioEndpointVolume)obj;
                return action(vol, name);
            }
            catch
            {
                return false;
            }
            finally
            {
                if (vol != null) try { Marshal.ReleaseComObject(vol); } catch { }
                if (device != null) try { Marshal.ReleaseComObject(device); } catch { }
                if (enumerator != null) try { Marshal.ReleaseComObject(enumerator); } catch { }
            }
        }

        private static string ReadFriendlyName(IMMDevice dev)
        {
            IPropertyStore store = null;
            try
            {
                if (dev.OpenPropertyStore(0, out store) != 0 || store == null) return "默认扬声器";
                PROPERTYKEY key = PKEY_Device_FriendlyName;
                PROPVARIANT pv;
                if (store.GetValue(ref key, out pv) == 0 && pv.vt == 31 && pv.p != IntPtr.Zero)
                    return Marshal.PtrToStringUni(pv.p) ?? "默认扬声器";
            }
            catch { }
            finally { if (store != null) try { Marshal.ReleaseComObject(store); } catch { } }
            return "默认扬声器";
        }

        private enum EDataFlow { eRender = 0, eCapture = 1, eAll = 2 }
        private enum ERole { eConsole = 0, eMultimedia = 1, eCommunications = 2 }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROPERTYKEY { public Guid fmtid; public uint pid; }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROPVARIANT
        {
            public ushort vt;
            public ushort wReserved1;
            public ushort wReserved2;
            public ushort wReserved3;
            public IntPtr p;
            public IntPtr p2;
        }

        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class MMDeviceEnumeratorCom { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            int EnumAudioEndpoints(EDataFlow dataFlow, uint dwStateMask, out IntPtr ppDevices);
            int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice ppEndpoint);
            int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice ppDevice);
            int RegisterEndpointNotificationCallback(IntPtr pClient);
            int UnregisterEndpointNotificationCallback(IntPtr pClient);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
            int OpenPropertyStore(uint stgmAccess, out IPropertyStore ppProperties);
            int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
            int GetState(out uint pdwState);
        }

        [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyStore
        {
            int GetCount(out uint cProps);
            int GetAt(uint iProp, out PROPERTYKEY pkey);
            int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
        }

        [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioEndpointVolume
        {
            int RegisterControlChangeNotify(IntPtr pNotify);
            int UnregisterControlChangeNotify(IntPtr pNotify);
            int GetChannelCount(out uint pnChannelCount);
            int SetMasterVolumeLevel(float fLevelDB, ref Guid pguidEventContext);
            int SetMasterVolumeLevelScalar(float fLevel, ref Guid pguidEventContext);
            int GetMasterVolumeLevel(out float pfLevelDB);
            int GetMasterVolumeLevelScalar(out float pfLevel);
            int SetChannelVolumeLevel(uint nChannel, float fLevelDB, ref Guid pguidEventContext);
            int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, ref Guid pguidEventContext);
            int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
            int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
            int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid pguidEventContext);
            int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
        }
    }

    /// <summary>
    /// 后期绑定 WinRT SMTC 系统媒体会话控制（零 WinMD 编译依赖，支持 QQ 音乐 / 网易云等，与 Lume 灵动岛自然同步）。
    /// </summary>
    internal sealed class LocalSmtcMediaBackend : ILocalMediaBackend
    {
        private readonly object gate = new object();
        private bool initAttempted;
        private bool available;
        private object manager;
        private MethodInfo asTaskMethod;

        public bool GetState(out MediaStateInfo state)
        {
            state = new MediaStateInfo();
            object session = PickPreferredSession();
            if (session == null)
            {
                state.Available = available;
                state.HasSession = false;
                return available;
            }
            try
            {
                state.Available = true;
                state.HasSession = true;
                string appId = GetPropString(session, "SourceAppUserModelId") ?? "";
                state.Source = FriendlyAppName(appId);

                object pb = InvokeNoArg(session, "GetPlaybackInfo");
                if (pb != null)
                {
                    string statusStr = GetPropString(pb, "PlaybackStatus") ?? "";
                    state.IsPlaying = String.Equals(statusStr, "Playing", StringComparison.OrdinalIgnoreCase);
                    object ctrls = GetProp(pb, "Controls");
                    if (ctrls != null)
                    {
                        state.CanPlayPause = GetPropBool(ctrls, "IsPlayPauseToggleEnabled") ||
                            GetPropBool(ctrls, "IsPauseEnabled") || GetPropBool(ctrls, "IsPlayEnabled");
                        state.CanNext = GetPropBool(ctrls, "IsNextEnabled");
                        state.CanPrevious = GetPropBool(ctrls, "IsPreviousEnabled");
                        state.CanSeek = GetPropBool(ctrls, "IsPlaybackPositionEnabled");
                    }
                }

                object propsOp = InvokeNoArg(session, "TryGetMediaPropertiesAsync");
                if (propsOp != null)
                {
                    Type propsType = Type.GetType("Windows.Media.Control.GlobalSystemMediaTransportControlsSessionMediaProperties, Windows.Media.Control, ContentType=WindowsRuntime");
                    object props = AwaitWinRt(propsOp, propsType);
                    if (props != null)
                    {
                        state.Title = GetPropString(props, "Title") ?? "";
                        state.Artist = GetPropString(props, "Artist") ?? "";
                    }
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        public bool Play() { return InvokeBoolAction("TryPlayAsync"); }
        public bool Pause() { return InvokeBoolAction("TryPauseAsync"); }
        public bool Next() { return InvokeBoolAction("TrySkipNextAsync"); }
        public bool Previous() { return InvokeBoolAction("TrySkipPreviousAsync"); }

        public bool PlayPause()
        {
            object session = PickPreferredSession();
            if (session == null) return false;
            try
            {
                object pb = InvokeNoArg(session, "GetPlaybackInfo");
                string st = pb != null ? (GetPropString(pb, "PlaybackStatus") ?? "") : "";
                bool isPlaying = String.Equals(st, "Playing", StringComparison.OrdinalIgnoreCase);
                object op = InvokeNoArg(session, isPlaying ? "TryPauseAsync" : "TryPlayAsync");
                object r = AwaitWinRt(op, typeof(bool));
                return r is bool && (bool)r;
            }
            catch { return false; }
        }

        private bool InvokeBoolAction(string methodName)
        {
            object session = PickPreferredSession();
            if (session == null) return false;
            try
            {
                object op = InvokeNoArg(session, methodName);
                object r = AwaitWinRt(op, typeof(bool));
                return r is bool && (bool)r;
            }
            catch { return false; }
        }

        private void EnsureInitialized()
        {
            lock (gate)
            {
                if (initAttempted) return;
                initAttempted = true;
                try
                {
                    Assembly.Load("System.Runtime.WindowsRuntime, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089");
                    MethodInfo[] methods = typeof(System.WindowsRuntimeSystemExtensions).GetMethods(BindingFlags.Public | BindingFlags.Static);
                    for (int i = 0; i < methods.Length; i++)
                    {
                        if (methods[i].Name == "AsTask" && methods[i].IsGenericMethodDefinition &&
                            methods[i].GetParameters().Length == 1 &&
                            methods[i].GetParameters()[0].ParameterType.Name == "IAsyncOperation`1")
                        {
                            asTaskMethod = methods[i];
                            break;
                        }
                    }

                    Type mgrType = Type.GetType("Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager, Windows.Media.Control, ContentType=WindowsRuntime");
                    if (mgrType == null || asTaskMethod == null) return;
                    MethodInfo req = mgrType.GetMethod("RequestAsync", BindingFlags.Public | BindingFlags.Static);
                    object op = req.Invoke(null, null);
                    manager = AwaitWinRt(op, mgrType);
                    available = manager != null;
                }
                catch
                {
                    available = false;
                }
            }
        }

        private object PickPreferredSession()
        {
            EnsureInitialized();
            if (!available || manager == null) return null;
            try
            {
                object current = InvokeNoArg(manager, "GetCurrentSession");
                System.Collections.IEnumerable raw = InvokeNoArg(manager, "GetSessions") as System.Collections.IEnumerable;
                return SelectSession(current, raw);
            }
            catch
            {
                return null;
            }
        }

        internal static object SelectSession(object current, System.Collections.IEnumerable sessions)
        {
            // GetCurrentSession and GetSessions can return distinct WinRT wrappers.
            object best = current;
            int bestScore = SessionScore(current, true);
            if (sessions == null || bestScore >= 6) return best;
            foreach (object session in sessions)
            {
                int score = SessionScore(session, false);
                if (score <= bestScore) continue;
                best = session;
                bestScore = score;
            }
            return best;
        }

        private static int SessionScore(object session, bool current)
        {
            if (session == null) return -1;
            object pb = InvokeNoArg(session, "GetPlaybackInfo");
            bool playing = pb != null && String.Equals(GetPropString(pb, "PlaybackStatus"), "Playing", StringComparison.OrdinalIgnoreCase);
            string appId = (GetPropString(session, "SourceAppUserModelId") ?? "").ToLowerInvariant();
            bool player = appId.Contains("qqmusic") || appId.Contains("cloudmusic") || appId.Contains("kugou") ||
                appId.Contains("spotify") || appId.Contains("applemusic");
            return (playing ? 4 : 0) + (current ? 2 : 0) + (player ? 1 : 0);
        }

        private object AwaitWinRt(object asyncOp, Type resultType)
        {
            if (asyncOp == null || asTaskMethod == null || resultType == null) return null;
            MethodInfo generic = asTaskMethod.MakeGenericMethod(resultType);
            Task task = (Task)generic.Invoke(null, new object[] { asyncOp });
            task.Wait(2000);
            if (!task.IsCompleted || task.IsFaulted || task.IsCanceled) return null;
            PropertyInfo resultProp = task.GetType().GetProperty("Result");
            return resultProp != null ? resultProp.GetValue(task, null) : null;
        }

        private static object InvokeNoArg(object obj, string method)
        {
            MethodInfo m = obj.GetType().GetMethod(method, Type.EmptyTypes);
            return m != null ? m.Invoke(obj, null) : null;
        }

        private static object GetProp(object obj, string prop)
        {
            PropertyInfo p = obj.GetType().GetProperty(prop);
            return p != null ? p.GetValue(obj, null) : null;
        }

        private static string GetPropString(object obj, string prop)
        {
            object v = GetProp(obj, prop);
            return v != null ? v.ToString() : null;
        }

        private static bool GetPropBool(object obj, string prop)
        {
            object v = GetProp(obj, prop);
            return v is bool && (bool)v;
        }

        private static string FriendlyAppName(string appId)
        {
            string lower = (appId ?? "").ToLowerInvariant();
            if (lower.Contains("qqmusic")) return "QQ 音乐";
            if (lower.Contains("cloudmusic")) return "网易云音乐";
            if (lower.Contains("chrome")) return "Chrome";
            if (lower.Contains("edge")) return "Edge";
            int bang = (appId ?? "").IndexOf('!');
            string n = bang > 0 ? appId.Substring(0, bang) : (appId ?? "");
            if (n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) n = n.Substring(0, n.Length - 4);
            return n;
        }
    }
}
