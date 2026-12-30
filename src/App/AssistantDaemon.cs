using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace DesktopAssistant
{
    /// <summary>
    /// 贾维斯托盘单实例常驻宿主。
    /// - 三模语音切换（语音唤醒 voice / 快捷键 Ctrl+Alt+J / 彻底关闭释麦 off）
    /// - 使用本地浮卡、音频和专注计时。
    /// </summary>
    public sealed partial class AssistantDaemon : ApplicationContext
    {
        private bool offline;
        private GlobalHotkeyMonitor textHotkey;
        private int pendingFocus;
        private int reminderBusy;
        private volatile bool sessionLocked;
        private const string AutoStartRegPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string AutoStartValueName = "DesktopAssistant";

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        private readonly SettingsStore settingsStore;
        private readonly AssistantSettings settings;
        private readonly bool isAutoStart;
        private readonly EventWaitHandle wakeHandle;

        private readonly IIslandControlClient island;
        private readonly LocalDesktopBridge localBridge;
        private readonly LumeDataReader lumeReader;
        private readonly AppLauncher launcher;
        private readonly WeatherMcpClient weatherClient;
        private readonly Win32DisturbanceProbe dndProbe;
        private readonly ReminderStore reminderStore;
        private readonly ReminderScheduler reminderScheduler;
        private readonly BrainService brain;
        private readonly VoiceService voice;
        private readonly IntentRouter router;
        private readonly ScreenAnnotator annotator;
        private readonly L2ActionCoordinator actionCoordinator;
        private readonly AppCloseCoordinator appCloseCoordinator;
        private readonly FreefallDesktopRunner freefallRunner;
        private readonly MusicSearchCoordinator musicSearchCoordinator;
        private readonly VoiceTurnCoordinator turnCoordinator;

        private readonly object turnLock = new object();
        private readonly Control uiInvoker;

        private volatile ListenerHost listenerHost;
        private GlobalHotkeyMonitor hotkeyMonitor;
        private GlobalHotkeyMonitor screenExplainHotkey;
        private GlobalHotkeyMonitor stopHotkey;
        private NotifyIcon trayIcon;
        private ContextMenuStrip trayMenu;
        private Icon currentTrayIcon;
        private RegisteredWaitHandle wakeWaitReg;

        private ToolStripMenuItem menuStatusHeader;
        private ToolStripMenuItem menuModeVoice;
        private ToolStripMenuItem menuModeHotkey;
        private ToolStripMenuItem menuModeOff;
        private ToolStripMenuItem menuPersonaTomie;
        private ToolStripMenuItem menuPersonaButler;
        private ToolStripMenuItem menuMuteTts;
        private ToolStripMenuItem menuReminders;
        private ToolStripMenuItem menuL2ScreenExplain;
        private ToolStripMenuItem menuL2ActionAgent;
        private ToolStripMenuItem menuAutoStart;

        private System.Windows.Forms.Timer reminderTimer;
        private System.Windows.Forms.Timer weatherTimer;
        private System.Windows.Forms.Timer actionIdleTimer;
        private System.Windows.Forms.Timer pttSafetyTimer;

        private string currentMode = "voice";
        private volatile bool pttRecording;
        private volatile bool visualListeningActive;
        private volatile bool busyProcessing;
        private volatile bool shuttingDown;
        private DateTime lastLevelPushUtc = DateTime.MinValue;

        private Form activeCommandDialog;

        public static int Run(SettingsStore store, AssistantSettings settings, bool isAutoStart, bool offline = false)
        {
            bool first;
            using (EventWaitHandle wake = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\" + FocusPipe.Name(store.DataDirectory) + ".Wake", out first))
            {
                if (!first)
                {
                    try { wake.Set(); } catch { }
                    return 0;
                }

                try { Application.EnableVisualStyles(); } catch { }
                try { Application.SetCompatibleTextRenderingDefault(false); } catch { }

                using (AssistantDaemon daemon = new AssistantDaemon(store, settings, isAutoStart, wake))
                {
                    daemon.offline = offline;
                    daemon.Start();
                    Application.Run(daemon);
                }
                return 0;
            }
        }

        private AssistantDaemon(SettingsStore store, AssistantSettings settings, bool isAutoStart, EventWaitHandle wakeHandle)
        {
            this.settingsStore = store;
            this.settings = settings ?? new AssistantSettings();
            this.isAutoStart = isAutoStart;
            this.wakeHandle = wakeHandle;

            this.localBridge = LocalDesktopBridge.ForDaemon(store, new AssistantPopupCard());
            this.localBridge.LocalFocusFinished += OnLocalFocusFinished;
            this.island = this.localBridge;
            this.lumeReader = new LumeDataReader();
            this.launcher = AppLauncher.CreateDefault(store, this.settings, this.lumeReader);
            this.weatherClient = new WeatherMcpClient(store.WeatherCachePath, null);
            this.dndProbe = new Win32DisturbanceProbe(this.island);
            this.reminderStore = new ReminderStore(store.RemindersPath);
            this.reminderScheduler = new ReminderScheduler(reminderStore, store, dndProbe, null);
            this.brain = new BrainService();
            this.voice = new VoiceService(store);
            this.router = new IntentRouter(store, this.settings, launcher, this.island, weatherClient, reminderScheduler, brain, null, null, this.lumeReader);
            this.annotator = new ScreenAnnotator();
            this.actionCoordinator = new L2ActionCoordinator(
                this.settings,
                new FreefallMcpBackend(this.settings, null),
                new BuiltinSafeUiActionBackend(launcher, null),
                null);
            this.appCloseCoordinator = new AppCloseCoordinator(NativeAppCloseBackend.Instance, null);
            this.freefallRunner = new FreefallDesktopRunner(this.settings, store);
            this.musicSearchCoordinator = new MusicSearchCoordinator(store, this.settings, this.launcher);
            this.turnCoordinator = new VoiceTurnCoordinator(
                this.settings,
                this.settingsStore,
                this.router,
                this.island,
                this.localBridge,
                this.voice,
                delegate { return listenerHost; },
                delegate { return currentMode; },
                delegate { return offline; },
                delegate { return shuttingDown || sessionLocked || dndProbe.Probe().IsLocked; },
                CancelExternalCoordinators);
            Action<int> listenDecisionCallback = delegate(int remaining)
            {
                var h = listenerHost;
                if (h != null && h.IsRunning && currentMode == "voice") h.ListenForDecision(remaining);
            };
            this.actionCoordinator.ListenForDecision = listenDecisionCallback;
            this.appCloseCoordinator.ListenForDecision = listenDecisionCallback;
            this.router.Analysis.Locked = delegate { return shuttingDown || sessionLocked || dndProbe.Probe().IsLocked; };

            this.uiInvoker = new Control();
            this.uiInvoker.CreateControl();
            IntPtr ensureHandle = this.uiInvoker.Handle;
            if (ensureHandle == IntPtr.Zero) { }
        }

        public void OpenQuickCommand()
        {
            if (shuttingDown) return;
            InvokeUi(delegate { ShowQuickCommandDialog(); });
        }

        private void Start()
        {
            BuildTrayIcon();
            RegisterWakeSignal();
            StartHotkeyMonitor();
            textHotkey = new GlobalHotkeyMonitor(settings.TextHotkey);
            textHotkey.HotkeyPressed += OpenQuickCommand;
            bool textReady = textHotkey.Start();
            try { SystemEvents.SessionSwitch += OnSessionSwitch; } catch { }
            localBridge.StartFocusService();

            string initialMode = (settings.WakeMode ?? "voice").Trim().ToLowerInvariant();
            if (initialMode != "voice" && initialMode != "hotkey" && initialMode != "off")
                initialMode = "voice";

            SwitchMode(initialMode, false);
            StartTimers();

            try { SystemEvents.SessionEnding += OnSessionEnding; } catch { }

            if (!textReady)
                trayIcon.ShowBalloonTip(4000, "文字快捷键冲突", settings.TextHotkey + " 注册失败，可再次启动程序或点击托盘输入。", ToolTipIcon.Warning);
            else if (!isAutoStart && trayIcon != null && !offline)
            {
                string modeDesc = GetModeLabel(currentMode);
                trayIcon.ShowBalloonTip(2500, "贾维斯 AI 管家已就绪", "当前模式：" + modeDesc + "（单击托盘输入文字指令，右键切换模式）", ToolTipIcon.Info);
            }

            // 后台预刷新共享天气缓存（不阻塞启动）
            Task.Factory.StartNew(delegate
            {
                try { if (!offline) weatherClient.RefreshDefaultCityIfDue(settings, settingsStore.ResolveAmapApiKey()); }
                catch { }
            });
        }

        private void RegisterWakeSignal()
        {
            wakeWaitReg = ThreadPool.RegisterWaitForSingleObject(wakeHandle, delegate (object s, bool timedOut)
            {
                if (shuttingDown) return;
                InvokeUi(delegate { ShowQuickCommandDialog(); });
            }, null, -1, false);
        }

        private void StartHotkeyMonitor()
        {
            hotkeyMonitor = new GlobalHotkeyMonitor(settings.Hotkey);
            if (hotkeyMonitor.Start())
            {
                hotkeyMonitor.HotkeyPressed += OnHotkeyPressed;
            }

            if (!String.IsNullOrWhiteSpace(settings.ScreenExplainHotkey) &&
                !String.Equals(settings.ScreenExplainHotkey, settings.Hotkey, StringComparison.OrdinalIgnoreCase))
            {
                screenExplainHotkey = new GlobalHotkeyMonitor(settings.ScreenExplainHotkey);
                if (screenExplainHotkey.Start())
                {
                    screenExplainHotkey.HotkeyPressed += OnScreenExplainHotkeyPressed;
                }
            }

            if (!String.IsNullOrWhiteSpace(settings.StopHotkey) &&
                !String.Equals(settings.StopHotkey, settings.Hotkey, StringComparison.OrdinalIgnoreCase) &&
                !String.Equals(settings.StopHotkey, settings.ScreenExplainHotkey, StringComparison.OrdinalIgnoreCase) &&
                !String.Equals(settings.StopHotkey, settings.TextHotkey, StringComparison.OrdinalIgnoreCase))
            {
                stopHotkey = new GlobalHotkeyMonitor(settings.StopHotkey);
                if (stopHotkey.Start())
                {
                    stopHotkey.HotkeyPressed += OnStopHotkeyPressed;
                }
            }
        }

        private void OnStopHotkeyPressed()
        {
            if (shuttingDown) return;
            if (localBridge.IsBusyCard || busyProcessing || turnCoordinator.HasActiveTurn)
            {
                turnCoordinator.CancelActiveTask("hotkey", false);
                return;
            }
            if (voice.IsSpeaking)
            {
                turnCoordinator.StopSpeakingOnly("hotkey");
            }
        }

        private void StartTimers()
        {
            reminderTimer = new System.Windows.Forms.Timer { Interval = 15000 };
            reminderTimer.Tick += delegate { OnReminderTimerTick(); };
            reminderTimer.Start();

            weatherTimer = new System.Windows.Forms.Timer { Interval = 300000 };
            weatherTimer.Tick += delegate
            {
                Task.Factory.StartNew(delegate
                {
                    try { if (!offline) weatherClient.RefreshDefaultCityIfDue(settings, settingsStore.ResolveAmapApiKey()); }
                    catch { }
                });
            };
            weatherTimer.Start();

            actionIdleTimer = new System.Windows.Forms.Timer { Interval = 30000 };
            actionIdleTimer.Tick += delegate
            {
                Task.Factory.StartNew(delegate
                {
                    try { actionCoordinator.TickIdleHibernate(); } catch { }
                });
            };
            actionIdleTimer.Start();

            pttSafetyTimer = new System.Windows.Forms.Timer { Interval = 20000 };
            pttSafetyTimer.Tick += delegate
            {
                pttSafetyTimer.Stop();
                if (pttRecording)
                {
                    StopPttRecording();
                }
            };
        }


        private void SwitchMode(string targetMode, bool persist)
        {
            string mode = (targetMode ?? "voice").Trim().ToLowerInvariant();
            if (mode != "voice" && mode != "hotkey" && mode != "off") mode = "voice";

            currentMode = mode;
            pttRecording = false;
            visualListeningActive = false;
            if (pttSafetyTimer != null) pttSafetyTimer.Stop();

            if (persist)
            {
                settings.WakeMode = mode;
                SaveSettingsQuiet();
            }

            if (mode == "off")
            {
                StopListenerProcess();
                PushIslandClearAsync(false);
            }
            else
            {
                EnsureListenerRunning(mode);
                PushIslandClearAsync(mode == "voice");
            }

            RefreshTrayStatus();
            UpdateTrayIconAppearance();
        }

        private void EnsureListenerRunning(string mode)
        {
            if (listenerHost != null && listenerHost.IsRunning)
            {
                listenerHost.SetMode(mode);
                return;
            }

            StopListenerProcess();
            string scriptPath = ListenerHost.DefaultScriptPath();
            if (!File.Exists(settings.PythonPath) || !File.Exists(scriptPath))
            {
                if (trayIcon != null)
                {
                    trayIcon.ShowBalloonTip(3000, "离线语音未就绪", "未找到 Python 或 listen.py，当前仍可使用文本指令与定时提醒。", ToolTipIcon.Warning);
                }
                return;
            }

            try
            {
                ListenerHost host = new ListenerHost(settings.PythonPath, scriptPath);
                host.EventReceived += OnListenerEvent;
                host.Start(mode, settings.ResumeDelayMs, settings.WakeWords, false);
                listenerHost = host;
            }
            catch (Exception ex)
            {
                if (trayIcon != null)
                {
                    trayIcon.ShowBalloonTip(3000, "语音监听启动失败", ex.Message, ToolTipIcon.Warning);
                }
            }
        }

        private void StopListenerProcess()
        {
            ListenerHost host = listenerHost;
            listenerHost = null;
            if (host != null)
            {
                try { host.EventReceived -= OnListenerEvent; } catch { }
                try { host.Stop(); } catch { }
                try { host.Dispose(); } catch { }
            }
        }

        private void OnHotkeyPressed()
        {
            if (shuttingDown) return;

            // 正在播报时按主快捷键直接毫秒级打断停播（即使处于关麦或语音唤醒模式）
            if (voice.IsSpeaking && !pttRecording)
            {
                turnCoordinator.StopSpeakingOnly("hotkey");
                return;
            }

            if (currentMode == "off") return;

            if (listenerHost == null || !listenerHost.IsRunning)
            {
                InvokeUi(delegate { ShowQuickCommandDialog(); });
                return;
            }

            if (!pttRecording)
            {
                pttRecording = true;
                visualListeningActive = true;
                listenerHost.StartPushToTalk();
                if (settings.EnableSoundEffects)
                    Task.Factory.StartNew(delegate { VoiceService.PlayChime(true); });
                Task.Factory.StartNew(delegate
                {
                    island.SetAssistantState("listening", "贾维斯", "请说话（再按 " + settings.Hotkey + " 结束）", "快捷键模式", 20, 22000, true, "", null, false);
                });
                InvokeUi(delegate
                {
                    if (pttSafetyTimer != null)
                    {
                        pttSafetyTimer.Stop();
                        pttSafetyTimer.Start();
                    }
                });
            }
            else
            {
                StopPttRecording();
            }
        }

        private void StopPttRecording()
        {
            if (!pttRecording) return;
            pttRecording = false;
            visualListeningActive = false;
            InvokeUi(delegate { if (pttSafetyTimer != null) pttSafetyTimer.Stop(); });

            ListenerHost host = listenerHost;
            if (host != null && host.IsRunning)
            {
                host.StopPushToTalk();
            }
            bool voiceMic = currentMode == "voice";
            Task.Factory.StartNew(delegate
            {
                island.SetAssistantState("thinking", "贾维斯", "正在识别语音…", "", 0, 10000, voiceMic, "", null, false);
            });
        }

        private void OnListenerEvent(ListenerEvent ev)
        {
            if (shuttingDown || ev == null) return;

            if (ev.Type == "interrupt")
            {
                turnCoordinator.HandleListenerEvent(ev);
                return;
            }

            if (ev.Type == "ready")
            {
                bool micOwned = currentMode == "voice";
                PushIslandClearAsync(micOwned);
                RefreshTrayStatus();
                return;
            }

            if (ev.Type == "error")
            {
                pttRecording = false;
                visualListeningActive = false;
                InvokeUi(delegate { if (pttSafetyTimer != null) pttSafetyTimer.Stop(); });
                RefreshTrayStatus();
                string errMsg = ev.GetString("message");
                if (trayIcon != null && !String.IsNullOrWhiteSpace(errMsg))
                {
                    InvokeUi(delegate
                    {
                        if (trayIcon != null)
                            trayIcon.ShowBalloonTip(4000, "离线语音监听异常", errMsg, ToolTipIcon.Warning);
                    });
                }
                return;
            }

            if (ev.Type == "level")
            {
                if (!visualListeningActive && !pttRecording) return;
                if (busyProcessing) return;
                if ((DateTime.UtcNow - lastLevelPushUtc).TotalMilliseconds < 100.0) return;
                lastLevelPushUtc = DateTime.UtcNow;

                int val = ev.GetInt("value");
                bool micOwned = currentMode == "voice" || pttRecording;
                string txt = pttRecording ? "聆听中（再按热键结束）" : "聆听中…";
                Task.Factory.StartNew(delegate
                {
                    island.SetAssistantState("listening", "贾维斯", txt, "", val, 5000, micOwned, "", null, true);
                });
                return;
            }

            if (ev.Type == "wake")
            {
                string cmd = ev.GetString("command");
                if (StopRequested(cmd)) return;
                if (actionCoordinator.HasPendingConfirmation && !String.IsNullOrWhiteSpace(cmd))
                {
                    ConfirmationDecision dec;
                    if (currentMode != "voice" || HighRiskActionGuard.ParseConfirmationUtterance(cmd) == ConfirmationDecision.Cancel)
                        actionCoordinator.SubmitVoiceDecision(cmd, out dec);
                    return;
                }
                if (appCloseCoordinator.HasPendingConfirmation && !String.IsNullOrWhiteSpace(cmd))
                {
                    ConfirmationDecision dec;
                    if (currentMode != "voice" || AppCloser.ParseQuitConfirmation(cmd, "") == ConfirmationDecision.Cancel)
                        appCloseCoordinator.SubmitVoiceDecision(cmd, out dec);
                    return;
                }
                if (String.IsNullOrWhiteSpace(cmd))
                {
                    Task.Factory.StartNew(delegate { HandlePureWake(); });
                }
                else
                {
                    Task.Factory.StartNew(delegate { ProcessUtterance(cmd, true); });
                }
                return;
            }

            if (ev.Type == "transcript")
            {
                string source = ev.GetString("source");
                string text = ev.GetString("text");
                if (source != "decision" && StopRequested(text)) return;
                if (actionCoordinator.HasPendingConfirmation && !String.IsNullOrWhiteSpace(text))
                {
                    ConfirmationDecision dec;
                    if (source == "decision" || source == "hotkey" ||
                        HighRiskActionGuard.ParseConfirmationUtterance(text) == ConfirmationDecision.Cancel)
                        actionCoordinator.SubmitVoiceDecision(text, out dec);
                    return;
                }
                if (appCloseCoordinator.HasPendingConfirmation && !String.IsNullOrWhiteSpace(text))
                {
                    ConfirmationDecision dec;
                    if (source == "decision" || source == "hotkey" ||
                        AppCloser.ParseQuitConfirmation(text, "") == ConfirmationDecision.Cancel)
                        appCloseCoordinator.SubmitVoiceDecision(text, out dec);
                    return;
                }
                if (source == "decision") return;
                if (source == "dismiss")
                {
                    visualListeningActive = false;
                    PushIslandClearAsync(currentMode == "voice");
                    return;
                }
                if (String.IsNullOrWhiteSpace(text))
                {
                    visualListeningActive = false;
                    PushIslandClearAsync(currentMode == "voice");
                    return;
                }
                Task.Factory.StartNew(delegate { ProcessUtterance(text, true); });
                return;
            }

            if (ev.Type == "state")
            {
                string st = ev.GetString("state");
                if ((st == "listening" || st == "idle") && visualListeningActive && !busyProcessing && !pttRecording)
                {
                    visualListeningActive = false;
                    PushIslandClearAsync(currentMode == "voice");
                }
                if (st == "listening" || st == "idle" || st == "stopped")
                    RefreshTrayStatus();
            }
        }

        private void HandlePureWake()
        {
            if (shuttingDown) return;
            turnCoordinator.CancelPreviousTurnForSwitch();
            lock (turnLock)
            {
                if (shuttingDown) return;
                busyProcessing = true;
                try
                {
                    bool micOwned = currentMode == "voice";
                    DateTime nowLocal = DateTime.Now;
                    string wakeEmo;
                    string ack = DynamicToneResolver.PickWakeAck(settings.Persona, nowLocal, out wakeEmo);
                    VoiceEmotionProfile wakeTone = DynamicToneResolver.Resolve(
                        settings, wakeEmo, RouteChannel.LocalFastPath, "wake.pure", "", ack, nowLocal);

                    island.SetAssistantState("waking", "贾维斯", ack, "已唤醒", 0, 3500, micOwned, "", null, false);
                    if (settings.EnableSoundEffects)
                        VoiceService.PlayChime(true);

                    SpeakSafe(ack, wakeTone);

                    visualListeningActive = true;
                    island.SetAssistantState("listening", "贾维斯", "聆听中…", "可直接说出指令", 15, 11000, micOwned, "", null, false);
                }
                finally
                {
                    busyProcessing = false;
                }
            }
        }

        private void OnScreenExplainHotkeyPressed()
        {
            if (shuttingDown) return;
            if (!settings.EnableL2ScreenExplain)
            {
                Task.Factory.StartNew(delegate
                {
                    island.SetAssistantState("card", "L2-A 按需看屏已关闭", "请在托盘菜单勾选启用 L2-A 按需看屏讲解。", "", 0, 4000, currentMode == "voice", "", null, false);
                });
                return;
            }
            Task.Factory.StartNew(delegate
            {
                ExecuteScreenExplainPipeline("请指出并解释鼠标附近最值得关注的按钮或文字。", true);
            });
        }


        private void OnLocalFocusFinished(int minutes)
        {
            Interlocked.Exchange(ref pendingFocus, minutes);
            Task.Factory.StartNew(delegate { PresentFocus(); });
        }

        private bool PresentFocus()
        {
            if (shuttingDown || sessionLocked || busyProcessing || localBridge.IsBusyCard || pendingFocus == 0) return false;
            var state = dndProbe.Probe();
            if (state.IsLocked || state.IsFullscreenBusy) return false;
            int minutes = Interlocked.Exchange(ref pendingFocus, 0);
            if (minutes == 0) return false;
            string msg = minutes + " 分钟专注已完成，可以休息一下。";
            if (!island.SetAssistantState("card", "专注完成", msg, minutes + " 分钟", 0, 9000, currentMode == "voice", "", null, false).Ok)
            {
                Interlocked.CompareExchange(ref pendingFocus, minutes, 0);
                return false;
            }
            if (settings.EnableSoundEffects) VoiceService.PlayChime(false);
            localBridge.AcknowledgeFocusNotification();
            SpeakSafe(msg);
            return true;
        }

        private void CancelExternalCoordinators()
        {
            freefallRunner.CancelActive();
            actionCoordinator.CancelActive();
            appCloseCoordinator.CancelActive();
            musicSearchCoordinator.CancelActive();
        }

        private InterruptOutcome StopActions(bool silent = false)
        {
            return turnCoordinator.CancelActiveTask("stop", silent);
        }

        private bool StopRequested(string text)
        {
            VoiceInterruptKind kind = VoiceInterruptMatcher.Classify(text, settings.WakeWords);
            if (kind == VoiceInterruptKind.StopSpeech)
            {
                turnCoordinator.StopSpeakingOnly("voice");
                return true;
            }
            if (kind == VoiceInterruptKind.CancelTask)
            {
                turnCoordinator.CancelActiveTask("voice", false);
                return true;
            }
            return false;
        }

        private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            if (e.Reason == SessionSwitchReason.SessionUnlock) sessionLocked = false;
            if (e.Reason != SessionSwitchReason.SessionLock) return;
            sessionLocked = true;
            StopActions(true);
            localBridge.CancelActionCards();
            InvokeUi(delegate { if (activeCommandDialog != null) activeCommandDialog.Close(); });
        }


        private void PushIslandClearAsync(bool micOwned)
        {
            Task.Factory.StartNew(delegate
            {
                try { island.ClearAssistantState(micOwned, false); } catch { }
            });
        }

        private void SetPersona(string persona)
        {
            settings.Persona = persona;
            SaveSettingsQuiet();
            RefreshTrayStatus();
        }

        private void ToggleAutoStart()
        {
            try
            {
                bool enabled = IsAutoStartEnabled();
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(AutoStartRegPath, true))
                {
                    if (key == null) return;
                    if (!enabled)
                    {
                        string exe = Process.GetCurrentProcess().MainModule.FileName;
                        key.SetValue(AutoStartValueName, "\"" + exe + "\" --autostart", RegistryValueKind.String);
                    }
                    else
                    {
                        if (key.GetValue(AutoStartValueName) != null)
                            key.DeleteValue(AutoStartValueName, false);
                    }
                }
            }
            catch
            {
            }
            RefreshTrayStatus();
        }

        private static bool IsAutoStartEnabled()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(AutoStartRegPath, false))
                {
                    if (key == null) return false;
                    object val = key.GetValue(AutoStartValueName);
                    return val != null && !String.IsNullOrWhiteSpace(val.ToString());
                }
            }
            catch
            {
                return false;
            }
        }


        private void OnSessionEnding(object sender, SessionEndingEventArgs e)
        {
            RequestExit();
        }

        private void RequestExit()
        {
            if (shuttingDown) return;
            shuttingDown = true;
            StopActions(true);
            try { SystemEvents.SessionSwitch -= OnSessionSwitch; } catch { }
            if (textHotkey != null) textHotkey.Dispose();
            if (stopHotkey != null) { try { stopHotkey.Dispose(); } catch { } stopHotkey = null; }

            try { SystemEvents.SessionEnding -= OnSessionEnding; } catch { }
            if (wakeWaitReg != null) { try { wakeWaitReg.Unregister(null); } catch { } wakeWaitReg = null; }
            if (reminderTimer != null) { try { reminderTimer.Stop(); reminderTimer.Dispose(); } catch { } }
            if (weatherTimer != null) { try { weatherTimer.Stop(); weatherTimer.Dispose(); } catch { } }
            if (actionIdleTimer != null) { try { actionIdleTimer.Stop(); actionIdleTimer.Dispose(); } catch { } }
            if (pttSafetyTimer != null) { try { pttSafetyTimer.Stop(); pttSafetyTimer.Dispose(); } catch { } }
            if (hotkeyMonitor != null) { try { hotkeyMonitor.Dispose(); } catch { } hotkeyMonitor = null; }
            if (screenExplainHotkey != null) { try { screenExplainHotkey.Dispose(); } catch { } screenExplainHotkey = null; }
            if (annotator != null) { try { annotator.Dispose(); } catch { } }
            if (actionCoordinator != null) { try { actionCoordinator.Dispose(); } catch { } }
            if (appCloseCoordinator != null) { try { appCloseCoordinator.Dispose(); } catch { } }
            if (freefallRunner != null) { try { freefallRunner.Dispose(); } catch { } }
            if (musicSearchCoordinator != null) { try { musicSearchCoordinator.Dispose(); } catch { } }

            StopListenerProcess();

            // 同步清除状态并销毁本地右下角浮卡与专注计时器
            try { island.ClearAssistantState(false, false); } catch { }
            if (localBridge != null) { try { localBridge.Dispose(); } catch { } }

            if (dndProbe != null) { try { dndProbe.Dispose(); } catch { } }
            if (trayIcon != null)
            {
                try { trayIcon.Visible = false; trayIcon.Dispose(); } catch { }
                trayIcon = null;
            }
            if (trayMenu != null) { try { trayMenu.Dispose(); } catch { } trayMenu = null; }
            if (currentTrayIcon != null) { try { currentTrayIcon.Dispose(); } catch { } currentTrayIcon = null; }
            if (uiInvoker != null) { try { uiInvoker.Dispose(); } catch { } }

            ExitThread();
        }

        private void SaveSettingsQuiet()
        {
            try { settingsStore.Save(settings); } catch { }
        }

        private void InvokeUi(Action action)
        {
            if (action == null || shuttingDown) return;
            try
            {
                if (uiInvoker != null && !uiInvoker.IsDisposed && uiInvoker.IsHandleCreated)
                {
                    if (uiInvoker.InvokeRequired) uiInvoker.BeginInvoke(action);
                    else action();
                }
            }
            catch
            {
            }
        }

        private string GetModeLabel(string mode)
        {
            if (mode == "voice")
            {
                ListenerHost h = listenerHost;
                if (h == null || !h.IsRunning) return "语音唤醒未就绪";
                return h.VoiceListenerReady ? "语音唤醒中" : "语音唤醒初始化中";
            }
            if (mode == "hotkey") return "快捷键模式";
            return "已关闭释麦";
        }

        private static string TruncateText(string s, int max)
        {
            if (String.IsNullOrEmpty(s) || s.Length <= max) return s ?? "";
            return s.Substring(0, max) + "…";
        }
    }
}
