using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace DesktopAssistant
{
    public sealed class AssistantCardAction
    {
        public string Id { get; set; }
        public string Label { get; set; }
        public bool IsPrimary { get; set; }

        public AssistantCardAction()
        {
            Id = "";
            Label = "";
        }
    }

    public sealed class IslandPipeResponse
    {
        public bool Ok { get; set; }
        public string Error { get; set; }
        public Dictionary<string, object> Data { get; set; }

        public IslandPipeResponse()
        {
            Error = "";
            Data = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        }

        public static IslandPipeResponse Fail(string error)
        {
            return new IslandPipeResponse { Ok = false, Error = error ?? "unknown_error" };
        }
    }

    public sealed class MediaStateInfo
    {
        public bool Available { get; set; }
        public bool Locked { get; set; }
        public bool LockedDisconnected { get; set; }
        public string LockedSourceName { get; set; }
        public bool HasSession { get; set; }
        public string Source { get; set; }
        public string Title { get; set; }
        public string Artist { get; set; }
        public bool IsPlaying { get; set; }
        public bool CanPlayPause { get; set; }
        public bool CanNext { get; set; }
        public bool CanPrevious { get; set; }
        public bool CanSeek { get; set; }

        public MediaStateInfo()
        {
            LockedSourceName = "";
            Source = "";
            Title = "";
            Artist = "";
        }
    }

    public sealed class AudioStateInfo
    {
        public bool Available { get; set; }
        public string Device { get; set; }
        public double Volume { get; set; }
        public int Percent { get; set; }
        public bool Muted { get; set; }

        public AudioStateInfo()
        {
            Device = "";
        }
    }

    public sealed class FocusStateInfo
    {
        public string Instance { get; set; }
        public int Revision { get; set; }
        public string Status { get; set; }
        public int SelectedMinutes { get; set; }
        public long DurationMs { get; set; }
        public long RemainingMs { get; set; }

        public FocusStateInfo()
        {
            Instance = "";
            Status = "idle";
        }
    }

    public sealed class ConfirmResultInfo
    {
        public string ConfirmId { get; set; }
        public string Status { get; set; }
        public string ActionId { get; set; }

        public ConfirmResultInfo()
        {
            ConfirmId = "";
            Status = "pending";
            ActionId = "";
        }
    }

    public interface IIslandControlClient
    {
        string PipeName { get; }
        IslandPipeResponse Ping();
        IslandPipeResponse GetStatus();
        IslandPipeResponse MediaGetState(out MediaStateInfo state);
        IslandPipeResponse MediaPlayPause();
        IslandPipeResponse MediaPlay();
        IslandPipeResponse MediaPause();
        IslandPipeResponse MediaNext();
        IslandPipeResponse MediaPrev();
        IslandPipeResponse AudioGetState(out AudioStateInfo state);
        IslandPipeResponse AudioVolumeDelta(int percentDelta);
        IslandPipeResponse AudioSetVolume(int percent);
        IslandPipeResponse AudioSetMute(bool? muted);
        IslandPipeResponse FocusGetState(out FocusStateInfo state);
        IslandPipeResponse FocusStart(int minutes);
        IslandPipeResponse FocusPause();
        IslandPipeResponse FocusResume();
        IslandPipeResponse FocusReset();
        IslandPipeResponse SetAssistantState(
            string state,
            string title,
            string text,
            string subtext,
            int level,
            int ttlMs,
            bool? micOwned,
            string confirmId,
            List<AssistantCardAction> actions,
            bool passive);
        IslandPipeResponse ClearAssistantState(bool? micOwned, bool passive);
        IslandPipeResponse GetConfirmResult(string confirmId, out ConfirmResultInfo result);
        IslandPipeResponse SetTheme(string themeId);
    }

    /// <summary>
    /// 显式指定管道名。独立助手用此客户端访问同一用户会话的专注计时器。
    /// </summary>
    public sealed class IslandControlClient : IIslandControlClient
    {
        private readonly string pipeName;
        private readonly int connectTimeoutMs;
        private readonly int ioTimeoutMs;
        private readonly object ioLock = new object();
        private readonly JavaScriptSerializer serializer;
        private readonly Func<string, string> customTransport;

        private int seq;
        private DateTime lastOfflineUtc = DateTime.MinValue;

        public string PipeName { get { return pipeName; } }

        public IslandControlClient(string customPipeName, int connectTimeoutMs)
            : this(customPipeName, connectTimeoutMs, 1500, null)
        {
        }

        public IslandControlClient(string customPipeName, int connectTimeoutMs, int ioTimeoutMs)
            : this(customPipeName, connectTimeoutMs, ioTimeoutMs, null)
        {
        }

        public IslandControlClient(Func<string, string> customLineTransport)
            : this("in-memory-transport", 350, 1500, customLineTransport)
        {
        }

        private IslandControlClient(string customPipeName, int connectTimeoutMs, int ioTimeoutMs, Func<string, string> customLineTransport)
        {
            if (String.IsNullOrWhiteSpace(customPipeName))
                throw new ArgumentException("请指定助手管道名称。", "customPipeName");
            this.pipeName = customPipeName.Trim();
            this.connectTimeoutMs = Math.Max(50, connectTimeoutMs);
            this.ioTimeoutMs = Math.Max(200, ioTimeoutMs);
            this.customTransport = customLineTransport;
            this.serializer = new JavaScriptSerializer();
            this.serializer.MaxJsonLength = 4 * 1024 * 1024;
        }

        public IslandPipeResponse Ping()
        {
            return SendRequest("ping", null, false);
        }

        public IslandPipeResponse GetStatus()
        {
            return SendRequest("getStatus", null, false);
        }

        public IslandPipeResponse MediaGetState(out MediaStateInfo state)
        {
            IslandPipeResponse resp = SendRequest("media.getState", null, false);
            state = ParseMediaState(resp.Data);
            return resp;
        }

        public IslandPipeResponse MediaPlayPause() { return SendRequest("media.playPause", null, false); }
        public IslandPipeResponse MediaPlay() { return SendRequest("media.play", null, false); }
        public IslandPipeResponse MediaPause() { return SendRequest("media.pause", null, false); }
        public IslandPipeResponse MediaNext() { return SendRequest("media.next", null, false); }
        public IslandPipeResponse MediaPrev() { return SendRequest("media.prev", null, false); }

        public IslandPipeResponse AudioGetState(out AudioStateInfo state)
        {
            IslandPipeResponse resp = SendRequest("audio.getState", null, false);
            state = ParseAudioState(resp.Data);
            return resp;
        }

        public IslandPipeResponse AudioVolumeDelta(int percentDelta)
        {
            Dictionary<string, object> p = new Dictionary<string, object> { { "delta", percentDelta } };
            return SendRequest("audio.volumeDelta", p, false);
        }

        public IslandPipeResponse AudioSetVolume(int percent)
        {
            int clamped = Math.Max(0, Math.Min(100, percent));
            Dictionary<string, object> p = new Dictionary<string, object> { { "percent", clamped } };
            return SendRequest("audio.setVolume", p, false);
        }

        public IslandPipeResponse AudioSetMute(bool? muted)
        {
            Dictionary<string, object> p = new Dictionary<string, object>();
            if (muted.HasValue) p["muted"] = muted.Value;
            return SendRequest("audio.setMute", p, false);
        }

        public IslandPipeResponse FocusGetState(out FocusStateInfo state)
        {
            IslandPipeResponse resp = SendRequest("focus.getState", null, false);
            state = ParseFocusState(resp.Data);
            return resp;
        }

        public IslandPipeResponse FocusStart(int minutes)
        {
            if (minutes < 1 || minutes > 180)
                return IslandPipeResponse.Fail("invalid_minutes");
            Dictionary<string, object> p = new Dictionary<string, object> { { "minutes", minutes } };
            return SendRequest("focus.start", p, false);
        }

        public IslandPipeResponse FocusPause() { return SendRequest("focus.pause", null, false); }
        public IslandPipeResponse FocusResume() { return SendRequest("focus.resume", null, false); }
        public IslandPipeResponse FocusReset() { return SendRequest("focus.reset", null, false); }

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
            Dictionary<string, object> p = new Dictionary<string, object>
            {
                { "state", String.IsNullOrWhiteSpace(state) ? "idle" : state.Trim().ToLowerInvariant() },
                { "title", title ?? "" },
                { "text", text ?? "" },
                { "subtext", subtext ?? "" },
                { "level", Math.Max(0, Math.Min(100, level)) },
                { "ttlMs", Math.Max(0, ttlMs) }
            };
            if (micOwned.HasValue) p["micOwned"] = micOwned.Value;
            if (!String.IsNullOrWhiteSpace(confirmId)) p["confirmId"] = confirmId.Trim();
            if (actions != null && actions.Count > 0)
            {
                List<Dictionary<string, object>> list = new List<Dictionary<string, object>>();
                for (int i = 0; i < actions.Count && i < 3; i++)
                {
                    AssistantCardAction a = actions[i];
                    if (a == null || String.IsNullOrWhiteSpace(a.Label)) continue;
                    list.Add(new Dictionary<string, object>
                    {
                        { "id", String.IsNullOrWhiteSpace(a.Id) ? a.Label : a.Id },
                        { "label", a.Label },
                        { "primary", a.IsPrimary }
                    });
                }
                if (list.Count > 0) p["actions"] = list;
            }
            return SendRequest("assistant.setState", p, passive);
        }

        public IslandPipeResponse ClearAssistantState(bool? micOwned, bool passive)
        {
            Dictionary<string, object> p = new Dictionary<string, object>();
            if (micOwned.HasValue) p["micOwned"] = micOwned.Value;
            return SendRequest("assistant.clear", p, passive);
        }

        public IslandPipeResponse GetConfirmResult(string confirmId, out ConfirmResultInfo result)
        {
            result = null;
            if (String.IsNullOrWhiteSpace(confirmId))
                return IslandPipeResponse.Fail("invalid_request");

            Dictionary<string, object> p = new Dictionary<string, object> { { "confirmId", confirmId.Trim() } };
            IslandPipeResponse resp = SendRequest("assistant.getConfirmResult", p, true);
            if (resp.Ok && resp.Data != null)
            {
                result = new ConfirmResultInfo
                {
                    ConfirmId = GetStr(resp.Data, "confirmId"),
                    Status = GetStr(resp.Data, "status"),
                    ActionId = GetStr(resp.Data, "actionId")
                };
            }
            return resp;
        }

        public IslandPipeResponse SetTheme(string themeId)
        {
            Dictionary<string, object> p = new Dictionary<string, object> { { "themeId", themeId ?? "" } };
            return SendRequest("theme.set", p, false);
        }

        private IslandPipeResponse SendRequest(string op, Dictionary<string, object> extra, bool passive)
        {
            lock (ioLock)
            {
                if (passive && lastOfflineUtc != DateTime.MinValue &&
                    (DateTime.UtcNow - lastOfflineUtc).TotalMilliseconds < 2000.0)
                {
                    return IslandPipeResponse.Fail("island_offline");
                }

                string reqId = "j" + Interlocked.Increment(ref seq);
                Dictionary<string, object> payload = new Dictionary<string, object>
                {
                    { "v", 1 },
                    { "id", reqId },
                    { "op", op }
                };
                if (extra != null)
                {
                    foreach (KeyValuePair<string, object> kv in extra)
                    {
                        payload[kv.Key] = kv.Value;
                    }
                }

                string reqJson = serializer.Serialize(payload);
                if (customTransport != null)
                {
                    try
                    {
                        string mockResp = customTransport(reqJson);
                        if (String.IsNullOrWhiteSpace(mockResp)) return IslandPipeResponse.Fail("empty_response");
                        return ParseResponse(mockResp);
                    }
                    catch (Exception ex)
                    {
                        return IslandPipeResponse.Fail("pipe_error:" + ex.Message);
                    }
                }

                try
                {
                    using (NamedPipeClientStream pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
                    {
                        pipe.Connect(connectTimeoutMs);
                        using (StreamWriter writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, true))
                        using (StreamReader reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, true))
                        {
                            writer.AutoFlush = true;
                            writer.WriteLine(reqJson);

                            Task<string> readTask = reader.ReadLineAsync();
                            if (!readTask.Wait(ioTimeoutMs))
                            {
                                return IslandPipeResponse.Fail("pipe_timeout");
                            }

                            string respLine = readTask.Result;
                            if (String.IsNullOrWhiteSpace(respLine))
                                return IslandPipeResponse.Fail("empty_response");

                            lastOfflineUtc = DateTime.MinValue;
                            return ParseResponse(respLine);
                        }
                    }
                }
                catch (TimeoutException)
                {
                    lastOfflineUtc = DateTime.UtcNow;
                    return IslandPipeResponse.Fail("island_offline");
                }
                catch (IOException)
                {
                    lastOfflineUtc = DateTime.UtcNow;
                    return IslandPipeResponse.Fail("island_offline");
                }
                catch (Exception ex)
                {
                    return IslandPipeResponse.Fail("pipe_error:" + ex.Message);
                }
            }
        }

        private IslandPipeResponse ParseResponse(string line)
        {
            Dictionary<string, object> root = serializer.Deserialize<Dictionary<string, object>>(line);
            if (root == null) return IslandPipeResponse.Fail("invalid_response");

            IslandPipeResponse resp = new IslandPipeResponse
            {
                Ok = GetBool(root, "ok"),
                Error = GetStr(root, "error")
            };

            object dataObj;
            if (root.TryGetValue("data", out dataObj))
            {
                Dictionary<string, object> dict = dataObj as Dictionary<string, object>;
                if (dict != null)
                {
                    resp.Data = new Dictionary<string, object>(dict, StringComparer.OrdinalIgnoreCase);
                }
            }
            return resp;
        }

        public static MediaStateInfo ParseMediaState(Dictionary<string, object> d)
        {
            MediaStateInfo info = new MediaStateInfo();
            if (d == null) return info;
            info.Available = GetBool(d, "available");
            info.Locked = GetBool(d, "locked");
            info.LockedDisconnected = GetBool(d, "lockedDisconnected");
            info.LockedSourceName = GetStr(d, "lockedSourceName");
            info.HasSession = GetBool(d, "hasSession");
            info.Source = GetStr(d, "source");
            info.Title = GetStr(d, "title");
            info.Artist = GetStr(d, "artist");
            info.IsPlaying = GetBool(d, "isPlaying");
            info.CanPlayPause = GetBool(d, "canPlayPause");
            info.CanNext = GetBool(d, "canNext");
            info.CanPrevious = GetBool(d, "canPrevious");
            info.CanSeek = GetBool(d, "canSeek");
            return info;
        }

        public static AudioStateInfo ParseAudioState(Dictionary<string, object> d)
        {
            AudioStateInfo info = new AudioStateInfo();
            if (d == null) return info;
            info.Available = GetBool(d, "available");
            info.Device = GetStr(d, "device");
            info.Volume = GetDouble(d, "volume");
            info.Percent = GetInt(d, "percent");
            info.Muted = GetBool(d, "muted");
            return info;
        }

        public static FocusStateInfo ParseFocusState(Dictionary<string, object> d)
        {
            FocusStateInfo info = new FocusStateInfo();
            if (d == null) return info;
            info.Instance = GetStr(d, "instance");
            info.Revision = GetInt(d, "revision");
            string status = GetStr(d, "status");
            info.Status = String.IsNullOrEmpty(status) ? "idle" : status;
            info.SelectedMinutes = GetInt(d, "selectedMinutes");
            info.DurationMs = GetLong(d, "durationMs");
            info.RemainingMs = GetLong(d, "remainingMs");
            return info;
        }

        private static string GetStr(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null)
                return Convert.ToString(v, CultureInfo.InvariantCulture);
            return "";
        }

        private static bool GetBool(Dictionary<string, object> d, string key)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return false;
            if (v is bool) return (bool)v;
            bool parsed;
            return Boolean.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), out parsed) && parsed;
        }

        private static int GetInt(Dictionary<string, object> d, string key)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return 0;
            if (v is int) return (int)v;
            if (v is long) return (int)(long)v;
            int n;
            return Int32.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), out n) ? n : 0;
        }

        private static long GetLong(Dictionary<string, object> d, string key)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return 0;
            if (v is long) return (long)v;
            if (v is int) return (int)v;
            long n;
            return Int64.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), out n) ? n : 0;
        }

        private static double GetDouble(Dictionary<string, object> d, string key)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return 0.0;
            if (v is double) return (double)v;
            if (v is decimal) return (double)(decimal)v;
            if (v is int) return (int)v;
            double n;
            return Double.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out n) ? n : 0.0;
        }
    }

}
