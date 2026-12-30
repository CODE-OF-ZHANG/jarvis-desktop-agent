using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace DesktopAssistant
{
    public sealed class WakeParseResult
    {
        public bool Triggered { get; set; }
        public string WakeWord { get; set; }
        public string Command { get; set; }

        public WakeParseResult()
        {
            WakeWord = "";
            Command = "";
        }
    }

    public static class WakeMatcher
    {
        private static readonly string[] DefaultWords = new[]
        {
            "嘿贾维斯", "嗨贾维斯", "你好贾维斯", "贾维斯",
            "黑贾维斯", "嘿加维斯", "嘿家维斯", "嘿嘉维斯",
            "嗨加维斯", "嗨家维斯", "嗨嘉维斯", "黑加维斯",
            "你好加维斯", "加维斯", "嘿夏维斯", "夏维斯", "嘿javvis", "javvis", "hey jarvis", "jarvis"
        };

        public static WakeParseResult Parse(string text, IEnumerable<string> customWords)
        {
            WakeParseResult res = new WakeParseResult();
            if (String.IsNullOrWhiteSpace(text)) return res;

            List<string> words = new List<string>();
            if (customWords != null)
            {
                foreach (string w in customWords)
                {
                    if (!String.IsNullOrWhiteSpace(w)) words.Add(w.Trim());
                }
            }
            foreach (string w in DefaultWords)
            {
                if (!words.Contains(w)) words.Add(w);
            }

            List<KeyValuePair<string, string>> normPairs = new List<KeyValuePair<string, string>>();
            foreach (string w in words)
            {
                string nw = Normalize(w);
                if (nw.Length > 0) normPairs.Add(new KeyValuePair<string, string>(nw, w));
            }
            normPairs.Sort(delegate (KeyValuePair<string, string> a, KeyValuePair<string, string> b)
            {
                return b.Key.Length.CompareTo(a.Key.Length);
            });

            string raw = text.Trim();
            StringBuilder normSb = new StringBuilder(raw.Length);
            List<int> indexMap = new List<int>(raw.Length);
            for (int i = 0; i < raw.Length; i++)
            {
                char ch = raw[i];
                if (IsIgnoredPunct(ch)) continue;
                normSb.Append(Char.ToLowerInvariant(ch));
                indexMap.Add(i);
            }
            string normStr = normSb.ToString();

            for (int i = 0; i < normPairs.Count; i++)
            {
                string nw = normPairs[i].Key;
                int pos = normStr.IndexOf(nw, StringComparison.Ordinal);
                if (pos >= 0 && pos <= 3)
                {
                    int endNorm = pos + nw.Length;
                    string cmd = "";
                    if (endNorm < indexMap.Count)
                    {
                        cmd = raw.Substring(indexMap[endNorm]).TrimStart(' ', ',', '，', '。', '!', '！', '?', '？', '、', ':', '：', ';', '；', '-', '—');
                    }
                    res.Triggered = true;
                    res.WakeWord = normPairs[i].Value;
                    res.Command = cmd;
                    return res;
                }
            }
            return res;
        }

        public static string Normalize(string s)
        {
            if (String.IsNullOrEmpty(s)) return "";
            StringBuilder sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char ch = s[i];
                if (!IsIgnoredPunct(ch)) sb.Append(Char.ToLowerInvariant(ch));
            }
            return sb.ToString();
        }

        private static bool IsIgnoredPunct(char ch)
        {
            if (Char.IsWhiteSpace(ch)) return true;
            switch (ch)
            {
                case ',': case '，': case '。': case '.': case '!': case '！':
                case '?': case '？': case '、': case ';': case '；': case ':':
                case '：': case '"': case '\'': case '“': case '”': case '‘':
                case '’': case '-': case '—': case '~': case '·':
                    return true;
                default:
                    return false;
            }
        }
    }

    public enum VoiceInterruptKind
    {
        None = 0,
        StopSpeech = 1,
        CancelTask = 2
    }

    /// <summary>
    /// 严格区分「不用说了」（仅停播）与「取消任务」（停止后续操作）口令，防止普通指令与播报回声误触发。
    /// </summary>
    public static class VoiceInterruptMatcher
    {
        private static readonly string[] LeadingFillers = new[]
        {
            "好了", "行了", "先", "请", "麻烦", "给我", "帮我"
        };

        private static readonly HashSet<string> StopSpeechExact = new HashSet<string>(StringComparer.Ordinal)
        {
            "不用说了", "别说了", "不要说了", "不用再说了", "别再说了",
            "不用念了", "别念了", "不要念了", "不用读了", "别读了",
            "停止播报", "停播", "停止朗读", "停止说话", "停嘴", "闭嘴",
            "够了", "好了够了", "安静", "安静点", "闭嘴吧", "别说了吧", "不用说了吧"
        };

        private static readonly HashSet<string> CancelTaskExact = new HashSet<string>(StringComparer.Ordinal)
        {
            "取消任务", "停止任务", "终止任务", "中断任务",
            "取消操作", "停止操作", "停止执行", "取消执行", "停止组合",
            "别做了", "不要做了", "不用做了",
            "取消吧", "算了取消", "算了取消吧",
            "停止", "取消", "停下", "停下来"
        };

        public static VoiceInterruptKind Classify(string text)
        {
            bool hadWake;
            return Classify(text, null, out hadWake);
        }

        public static VoiceInterruptKind Classify(string text, IEnumerable<string> customWakeWords)
        {
            bool hadWake;
            return Classify(text, customWakeWords, out hadWake);
        }

        public static VoiceInterruptKind Classify(string text, IEnumerable<string> customWakeWords, out bool hadWakePrefix)
        {
            hadWakePrefix = false;
            if (String.IsNullOrWhiteSpace(text)) return VoiceInterruptKind.None;

            string candidate = text.Trim();
            WakeParseResult wake = WakeMatcher.Parse(candidate, customWakeWords);
            if (wake.Triggered)
            {
                hadWakePrefix = true;
                candidate = wake.Command;
            }

            string norm = WakeMatcher.Normalize(candidate);
            if (String.IsNullOrEmpty(norm)) return VoiceInterruptKind.None;

            if (StopSpeechExact.Contains(norm)) return VoiceInterruptKind.StopSpeech;
            if (CancelTaskExact.Contains(norm)) return VoiceInterruptKind.CancelTask;

            // 允许单层口语前缀（如「好了不用说了」「请取消任务」），但不做宽松子串匹配以防回声误触
            for (int i = 0; i < LeadingFillers.Length; i++)
            {
                string f = LeadingFillers[i];
                if (norm.Length > f.Length && norm.StartsWith(f, StringComparison.Ordinal))
                {
                    string rest = norm.Substring(f.Length);
                    if (StopSpeechExact.Contains(rest)) return VoiceInterruptKind.StopSpeech;
                    if (CancelTaskExact.Contains(rest)) return VoiceInterruptKind.CancelTask;
                }
            }

            return VoiceInterruptKind.None;
        }
    }

    internal interface IListenerController
    {
        bool IsRunning { get; }
        bool VoiceListenerReady { get; }
        event Action<ListenerEvent> EventReceived;
        void Hold();
        void Resume();
        int BeginPlaybackBargeIn(string echoHint);
        void UpdatePlaybackEchoHint(int generation, string echoHint);
        void EndPlaybackBargeIn(int generation);
        void StartFollowUpWindow(int durationMs);
        void ListenForDecision(int remainingMs);
    }

    public sealed class ListenerEvent
    {
        public string Type { get; set; }
        public string RawJson { get; set; }
        public Dictionary<string, object> Fields { get; set; }

        public ListenerEvent()
        {
            Type = "";
            RawJson = "";
            Fields = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        }

        public string GetString(string key)
        {
            object v;
            if (Fields != null && Fields.TryGetValue(key, out v) && v != null)
                return Convert.ToString(v);
            return "";
        }

        public int GetInt(string key)
        {
            object v;
            if (Fields != null && Fields.TryGetValue(key, out v) && v != null)
            {
                int n;
                if (Int32.TryParse(Convert.ToString(v), out n)) return n;
            }
            return 0;
        }

        public double GetDouble(string key)
        {
            object v;
            if (Fields != null && Fields.TryGetValue(key, out v) && v != null)
            {
                double d;
                if (Double.TryParse(Convert.ToString(v), out d)) return d;
            }
            return 0.0;
        }
    }

    /// <summary>
    /// 独立离线语音子进程托管器（通过匿名管道 JSONL 与 listener\listen.py 通信）。
    /// </summary>
    public sealed class ListenerHost : IListenerController, IDisposable
    {
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
        private readonly string pythonPath;
        private readonly string scriptPath;
        private readonly JavaScriptSerializer serializer;
        private readonly object writeLock = new object();

        private Process process;
        private Thread stdoutThread;
        private Thread stderrThread;
        private volatile bool voiceListenerReady;
        private int wakeCount;
        private int decisionGeneration;
        private long decisionUntil;
        private int bargeInGeneration;
        private volatile bool bargeInActive;

        public event Action<ListenerEvent> EventReceived;
        public event Action<string> ErrorLineReceived;

        public bool VoiceListenerReady { get { return voiceListenerReady && IsRunning; } }
        public int WakeCount { get { return Volatile.Read(ref wakeCount); } }

        public int ProcessId
        {
            get
            {
                try { return (process != null && !process.HasExited) ? process.Id : 0; }
                catch { return 0; }
            }
        }

        public bool IsRunning
        {
            get
            {
                try { return process != null && !process.HasExited; }
                catch { return false; }
            }
        }

        public ListenerHost(string pythonPath, string scriptPath)
        {
            this.pythonPath = pythonPath;
            this.scriptPath = scriptPath;
            this.serializer = new JavaScriptSerializer();
        }

        public static string DefaultScriptPath()
        {
            string exeDir = AppDomain.CurrentDomain.BaseDirectory;
            string candidate1 = Path.GetFullPath(Path.Combine(exeDir, @"..\listener\listen.py"));
            if (File.Exists(candidate1)) return candidate1;
            string candidate2 = Path.GetFullPath(Path.Combine(exeDir, @"listener\listen.py"));
            if (File.Exists(candidate2)) return candidate2;
            string candidate3 = Path.GetFullPath(Path.Combine(exeDir, @"..\..\listener\listen.py"));
            if (File.Exists(candidate3)) return candidate3;
            string candidate4 = Path.GetFullPath(Path.Combine(Environment.CurrentDirectory, @"listener\listen.py"));
            if (File.Exists(candidate4)) return candidate4;
            return candidate1;
        }

        public void Start(string mode, int resumeDelayMs, IEnumerable<string> wakeWords, bool verbose)
        {
            if (IsRunning) return;
            voiceListenerReady = false;
            wakeCount = 0;
            if (!File.Exists(pythonPath))
                throw new FileNotFoundException("未找到 Python 可执行文件：" + pythonPath, pythonPath);
            if (!File.Exists(scriptPath))
                throw new FileNotFoundException("未找到监听脚本：" + scriptPath, scriptPath);

            StringBuilder args = new StringBuilder();
            args.Append("-u \"").Append(scriptPath).Append("\"");
            args.Append(" --mode ").Append(String.IsNullOrWhiteSpace(mode) ? "voice" : mode);
            args.Append(" --resume-delay-ms ").Append(resumeDelayMs);
            if (wakeWords != null)
            {
                string joined = String.Join(",", wakeWords);
                if (!String.IsNullOrWhiteSpace(joined))
                    args.Append(" --wake-words \"").Append(joined.Replace("\"", "")).Append("\"");
            }
            if (verbose) args.Append(" --verbose");

            ProcessStartInfo psi = new ProcessStartInfo(pythonPath, args.ToString())
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetDirectoryName(scriptPath)
            };

            AssistantPaths.PrepareListener(psi, scriptPath);
            // .NET Framework 的 Process.Start 会在构造 StandardInput (AutoFlush=true) 时
            // 按 Console.InputEncoding 立即刷出 BOM，若控制台为 UTF-8 会污染子进程首行指令。
            try
            {
                if (Console.InputEncoding.GetPreamble().Length > 0)
                    Console.InputEncoding = Utf8NoBom;
            }
            catch
            {
            }
            process = Process.Start(psi);
            if (process == null) throw new InvalidOperationException("无法启动离线语音监听子进程。");

            stdoutThread = new Thread(ReadStdoutLoop) { IsBackground = true, Name = "ListenerStdout" };
            stderrThread = new Thread(ReadStderrLoop) { IsBackground = true, Name = "ListenerStderr" };
            stdoutThread.Start();
            stderrThread.Start();
        }

        public void SendCommand(string cmd, string arg)
        {
            if (!IsRunning) return;
            string line = String.IsNullOrEmpty(arg) ? cmd : (cmd + " " + arg);
            lock (writeLock)
            {
                try
                {
                    byte[] data = Utf8NoBom.GetBytes(line + "\n");
                    Stream stdin = process.StandardInput.BaseStream;
                    stdin.Write(data, 0, data.Length);
                    stdin.Flush();
                }
                catch
                {
                }
            }
        }

        public void Hold()
        {
            lock (writeLock)
            {
                bargeInActive = false;
                Interlocked.Increment(ref bargeInGeneration);
                SendCommand("hold", null);
            }
        }

        public void Resume() { SendCommand("resume", null); }

        public int BeginPlaybackBargeIn(string echoHint)
        {
            lock (writeLock)
            {
                int generation = Interlocked.Increment(ref bargeInGeneration);
                bargeInActive = true;
                string safeHint = SanitizeEchoHint(echoHint);
                SendCommand(serializer.Serialize(new
                {
                    cmd = "barge_in",
                    active = true,
                    generation = generation,
                    echo_text = safeHint
                }), null);
                return generation;
            }
        }

        public void UpdatePlaybackEchoHint(int generation, string echoHint)
        {
            if (generation <= 0) return;
            lock (writeLock)
            {
                if (!bargeInActive || generation != Volatile.Read(ref bargeInGeneration)) return;
                string safeHint = SanitizeEchoHint(echoHint);
                if (String.IsNullOrEmpty(safeHint)) return;
                SendCommand(serializer.Serialize(new
                {
                    cmd = "barge_in_hint",
                    generation = generation,
                    echo_text = safeHint
                }), null);
            }
        }

        public void EndPlaybackBargeIn(int generation)
        {
            lock (writeLock)
            {
                int current = Volatile.Read(ref bargeInGeneration);
                if (generation > 0 && generation != current) return;
                bargeInActive = false;
                Interlocked.Increment(ref bargeInGeneration);
                SendCommand(serializer.Serialize(new
                {
                    cmd = "barge_in",
                    active = false,
                    generation = generation > 0 ? generation : current
                }), null);
            }
        }

        private static string SanitizeEchoHint(string text)
        {
            if (String.IsNullOrWhiteSpace(text) || PrivateAnalysis.Sensitive(text)) return "";
            string trimmed = text.Trim();
            return trimmed.Length > 120 ? trimmed.Substring(0, 120) : trimmed;
        }

        public void StartFollowUpWindow(int durationMs)
        {
            int clamped = Math.Max(0, Math.Min(12000, durationMs));
            SendCommand("followup", clamped.ToString());
        }
        public void SetMode(string mode)
        {
            lock (writeLock)
            {
                Interlocked.Exchange(ref decisionUntil, 0);
                bargeInActive = false;
                Interlocked.Increment(ref bargeInGeneration);
                SendCommand("mode", mode);
            }
        }
        public void StartPushToTalk() { SendCommand("ptt_start", null); }
        public void StopPushToTalk() { SendCommand("ptt_stop", null); }
        public void ListenForDecision(int remainingMs)
        {
            int ms = Math.Max(0, Math.Min(15000, remainingMs));
            lock (writeLock)
            {
                bargeInActive = false;
                Interlocked.Increment(ref bargeInGeneration);
                int generation = Interlocked.Increment(ref decisionGeneration);
                Interlocked.Exchange(ref decisionUntil, ms == 0 ? 0 : Stopwatch.GetTimestamp() + ms * Stopwatch.Frequency / 1000);
                SendCommand(serializer.Serialize(new { cmd = "listen_decision", remaining_ms = ms, generation = generation }), null);
            }
        }
        public void RequestStats() { SendCommand("stats", null); }

        public void Stop()
        {
            Interlocked.Exchange(ref decisionUntil, 0);
            bargeInActive = false;
            Interlocked.Increment(ref bargeInGeneration);
            if (process == null) return;
            try
            {
                if (!process.HasExited)
                {
                    SendCommand("quit", null);
                    if (!process.WaitForExit(1500))
                    {
                        process.Kill();
                        process.WaitForExit(1000);
                    }
                }
            }
            catch
            {
            }
            finally
            {
                try { process.Dispose(); } catch { }
                process = null;
            }
        }

        public void Dispose()
        {
            Stop();
        }

        private void ReadStdoutLoop()
        {
            try
            {
                bool ready = false;
                string line;
                while (process != null && (line = process.StandardOutput.ReadLine()) != null)
                {
                    if (String.IsNullOrWhiteSpace(line)) continue;
                    ListenerEvent ev = ParseEventLine(line);
                    // 管道中可能留有上一轮的识别结果，须同时核对序号和本机单调时钟。
                    if (ev.Type == "transcript" && ev.GetString("source") == "decision" &&
                        (Stopwatch.GetTimestamp() >= Interlocked.Read(ref decisionUntil) ||
                         ev.GetInt("generation") != Volatile.Read(ref decisionGeneration))) continue;
                    // 播报打断事件严格绑定当前 generation，丢弃旧音频和迟到回调，且单轮仅放行一次。
                    if (ev.Type == "interrupt")
                    {
                        bool accepted = false;
                        lock (writeLock)
                        {
                            if (bargeInActive && ev.GetInt("generation") == Volatile.Read(ref bargeInGeneration))
                            {
                                bargeInActive = false;
                                accepted = true;
                            }
                        }
                        if (!accepted) continue;
                    }
                    // listen.py 在输入流成功打开后才报告 voice 就绪。仅记状态与次数，不留语音或文本。
                    if (ev.Type == "ready")
                    {
                        ready = true;
                        voiceListenerReady = ev.GetString("mode") == "voice";
                    }
                    else if (ev.Type == "state")
                    {
                        string state = ev.GetString("state");
                        voiceListenerReady = ready && (state == "listening" || state == "followup" || state == "barge_in");
                    }
                    else if (ev.Type == "error")
                    {
                        voiceListenerReady = false;
                        // 麦克风临时拒权/设备异常时进程保持在线，保留 ready 标志以便恢复权限后重试开麦
                        if (!String.Equals(ev.GetString("code"), "mic_open_failed", StringComparison.OrdinalIgnoreCase))
                            ready = false;
                    }
                    else if (ev.Type == "wake") Interlocked.Increment(ref wakeCount);
                    Action<ListenerEvent> handler = EventReceived;
                    if (handler != null) handler(ev);
                }
            }
            catch
            {
            }
            finally { voiceListenerReady = false; }
        }

        private void ReadStderrLoop()
        {
            try
            {
                string line;
                while (process != null && (line = process.StandardError.ReadLine()) != null)
                {
                    if (String.IsNullOrWhiteSpace(line)) continue;
                    Action<string> handler = ErrorLineReceived;
                    if (handler != null) handler(line);
                }
            }
            catch
            {
            }
        }

        private ListenerEvent ParseEventLine(string line)
        {
            ListenerEvent ev = new ListenerEvent { RawJson = line };
            try
            {
                Dictionary<string, object> dict = serializer.Deserialize<Dictionary<string, object>>(line);
                if (dict != null)
                {
                    ev.Fields = new Dictionary<string, object>(dict, StringComparer.OrdinalIgnoreCase);
                    ev.Type = ev.GetString("type");
                }
            }
            catch
            {
                ev.Type = "raw";
            }
            return ev;
        }
    }

    /// <summary>
    /// 全局快捷键监听器（默认 Ctrl+Alt+J），在独立隐藏 Win32 消息循环线程注册热键。
    /// </summary>
    public sealed class GlobalHotkeyMonitor : IDisposable
    {
        private const int WM_HOTKEY = 0x0312;
        private const int WM_CLOSE = 0x0010;
        private const uint MOD_ALT = 0x0001;
        private const uint MOD_CONTROL = 0x0002;
        private const uint MOD_SHIFT = 0x0004;
        private const uint MOD_WIN = 0x0008;
        private const uint MOD_NOREPEAT = 0x4000;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        private sealed class HotkeyWindow : NativeWindow
        {
            private readonly Action onTrigger;
            public HotkeyWindow(uint vk, Action onTrigger)
            {
                this.onTrigger = onTrigger;
                CreateHandle(new CreateParams { Caption = "DesktopAssistant.Hotkey." + vk });
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == WM_HOTKEY && onTrigger != null)
                {
                    onTrigger();
                }
                else if (m.Msg == WM_CLOSE)
                {
                    Application.ExitThread();
                    return;
                }
                base.WndProc(ref m);
            }
        }

        private readonly uint modifiers;
        private readonly uint virtualKey;
        private Thread pumpThread;
        private HotkeyWindow window;
        private readonly ManualResetEventSlim readyEvent = new ManualResetEventSlim(false);
        private bool registered;
        private string registerError = "";

        public event Action HotkeyPressed;
        public bool IsRegistered { get { return registered; } }
        public string RegisterError { get { return registerError; } }

        public GlobalHotkeyMonitor(string hotkeySpec)
        {
            ParseHotkey(hotkeySpec, out modifiers, out virtualKey);
        }

        public static bool ParseHotkey(string spec, out uint modifiers, out uint vk)
        {
            modifiers = MOD_CONTROL | MOD_ALT | MOD_NOREPEAT;
            vk = (uint)Keys.J;
            if (String.IsNullOrWhiteSpace(spec)) return true;

            uint mods = MOD_NOREPEAT;
            uint parsedVk = 0;
            string[] parts = spec.Split(new[] { '+' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string rawPart in parts)
            {
                string p = rawPart.Trim();
                if (p.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) ||
                    p.Equals("Control", StringComparison.OrdinalIgnoreCase))
                {
                    mods |= MOD_CONTROL;
                }
                else if (p.Equals("Alt", StringComparison.OrdinalIgnoreCase))
                {
                    mods |= MOD_ALT;
                }
                else if (p.Equals("Shift", StringComparison.OrdinalIgnoreCase))
                {
                    mods |= MOD_SHIFT;
                }
                else if (p.Equals("Win", StringComparison.OrdinalIgnoreCase))
                {
                    mods |= MOD_WIN;
                }
                else
                {
                    Keys k;
                    if (Enum.TryParse<Keys>(p, true, out k))
                        parsedVk = (uint)k;
                }
            }

            if (parsedVk == 0) return false;
            modifiers = mods;
            vk = parsedVk;
            return true;
        }

        public bool Start()
        {
            if (pumpThread != null) return registered;
            pumpThread = new Thread(RunMessageLoop) { IsBackground = true, Name = "GlobalHotkeyPump" };
            pumpThread.SetApartmentState(ApartmentState.STA);
            pumpThread.Start();
            readyEvent.Wait(2000);
            return registered;
        }

        private void RunMessageLoop()
        {
            try
            {
                window = new HotkeyWindow(virtualKey, delegate
                {
                    Action handler = HotkeyPressed;
                    if (handler != null) handler();
                });
                registered = RegisterHotKey(window.Handle, 1, modifiers, virtualKey);
                if (!registered)
                {
                    registerError = "RegisterHotKey 失败，Win32 错误码：" + Marshal.GetLastWin32Error();
                }
                readyEvent.Set();
                if (registered)
                {
                    Application.Run();
                }
            }
            catch (Exception ex)
            {
                registerError = ex.Message;
                readyEvent.Set();
            }
            finally
            {
                if (window != null)
                {
                    if (registered)
                    {
                        try { UnregisterHotKey(window.Handle, 1); } catch { }
                    }
                    try { window.DestroyHandle(); } catch { }
                    window = null;
                }
            }
        }

        public void Dispose()
        {
            HotkeyWindow w = window;
            if (w != null && w.Handle != IntPtr.Zero)
            {
                try { PostMessage(w.Handle, WM_CLOSE, IntPtr.Zero, IntPtr.Zero); } catch { }
            }
            if (pumpThread != null && pumpThread.IsAlive)
            {
                try { pumpThread.Join(500); } catch { }
            }
            readyEvent.Dispose();
        }
    }
}
