using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace DesktopAssistant
{
    public sealed class ReminderItem
    {
        public string Id { get; set; }
        public string Title { get; set; }
        public string Kind { get; set; } // todo | meeting | custom
        public string DueAtLocal { get; set; } // yyyy-MM-ddTHH:mm:ss
        public bool Completed { get; set; }
        public bool Dismissed { get; set; }
        public string LaunchAppHint { get; set; }
        public string SnoozeUntilLocal { get; set; }
        public bool Notified30m { get; set; }
        public bool Notified15m { get; set; }
        public bool Notified10m { get; set; }
        public bool NotifiedDue { get; set; }
        public string CreatedAtLocal { get; set; }

        public ReminderItem()
        {
            Id = "";
            Title = "";
            Kind = "todo";
            DueAtLocal = "";
            LaunchAppHint = "";
            SnoozeUntilLocal = "";
            CreatedAtLocal = "";
        }
    }

    public enum ReminderUrgency
    {
        Normal = 0,
        Urgent = 1
    }

    public sealed class ReminderNotification
    {
        public string Key { get; set; }
        public string ReminderId { get; set; }
        public string Kind { get; set; } // sedentary | eyecare | todo | meeting | holiday
        public ReminderUrgency Urgency { get; set; }
        public string Title { get; set; }
        public string SpokenText { get; set; }
        public string Subtext { get; set; }
        public string LaunchAppHint { get; set; }
        public string ConfirmId { get; set; }
        public List<AssistantCardAction> Actions { get; set; }

        public ReminderNotification()
        {
            Key = "";
            ReminderId = "";
            Kind = "";
            Title = "";
            SpokenText = "";
            Subtext = "";
            LaunchAppHint = "";
            ConfirmId = "";
            Actions = new List<AssistantCardAction>();
        }
    }

    public sealed class DisturbanceState
    {
        public bool IsLocked { get; set; }
        public bool IsFullscreenBusy { get; set; }
        public bool IsFocusRunning { get; set; }
    }

    public interface IDisturbanceProbe
    {
        DisturbanceState Probe();
        int GetIdleSeconds();
    }

    /// <summary>
    /// Win32 防打扰与活跃度探针：
    /// - GetLastInputInfo 计算连续键鼠空闲时长（处理 49.7 天 TickCount 回绕）
    /// - SessionSwitch + OpenInputDesktop + SHQueryUserNotificationState 检测锁屏
    /// - SHQueryUserNotificationState + 前台窗口面积检测全屏游戏/视频
    /// - 查询并缓存助手的专注状态
    /// </summary>
    public sealed class Win32DisturbanceProbe : IDisturbanceProbe, IDisposable
    {
        private const uint MONITOR_DEFAULTTONEAREST = 2;
        private const uint DESKTOP_READOBJECTS = 0x0001;
        private const uint DESKTOP_SWITCHDESKTOP = 0x0100;

        [StructLayout(LayoutKind.Sequential)]
        private struct LASTINPUTINFO
        {
            public uint cbSize;
            public uint dwTime;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [DllImport("user32.dll")]
        private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseDesktop(IntPtr hDesktop);

        [DllImport("shell32.dll")]
        private static extern int SHQueryUserNotificationState(out int pquns);

        private readonly IIslandControlClient island;
        private volatile bool sessionLocked;
        private DateTime lastFocusPollUtc = DateTime.MinValue;
        private bool cachedFocusRunning;
        private bool disposed;

        public Win32DisturbanceProbe(IIslandControlClient island)
        {
            this.island = island;
            try
            {
                SystemEvents.SessionSwitch += OnSessionSwitch;
            }
            catch
            {
            }
        }

        private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            if (e.Reason == SessionSwitchReason.SessionLock || e.Reason == SessionSwitchReason.ConsoleDisconnect)
                sessionLocked = true;
            else if (e.Reason == SessionSwitchReason.SessionUnlock || e.Reason == SessionSwitchReason.ConsoleConnect)
                sessionLocked = false;
        }

        public int GetIdleSeconds()
        {
            try
            {
                LASTINPUTINFO lii = new LASTINPUTINFO();
                lii.cbSize = (uint)Marshal.SizeOf(typeof(LASTINPUTINFO));
                if (GetLastInputInfo(ref lii))
                {
                    uint nowTick = unchecked((uint)Environment.TickCount);
                    uint idleMs = unchecked(nowTick - lii.dwTime);
                    return (int)(idleMs / 1000u);
                }
            }
            catch
            {
            }
            return 0;
        }

        public DisturbanceState Probe()
        {
            DisturbanceState state = new DisturbanceState();
            int quns = QueryNotificationState();

            bool desktopLocked = IsInputDesktopLocked();
            state.IsLocked = sessionLocked || desktopLocked || quns == 1;

            if (!state.IsLocked)
            {
                state.IsFullscreenBusy = (quns == 2 || quns == 3 || quns == 4) || IsForegroundFullscreen();
                state.IsFocusRunning = PollFocusRunning();
            }

            return state;
        }

        private bool PollFocusRunning()
        {
            if (island == null) return false;
            if ((DateTime.UtcNow - lastFocusPollUtc).TotalSeconds < 10.0)
                return cachedFocusRunning;

            lastFocusPollUtc = DateTime.UtcNow;
            try
            {
                FocusStateInfo info;
                IslandPipeResponse resp = island.FocusGetState(out info);
                cachedFocusRunning = resp != null && resp.Ok && info != null &&
                    String.Equals(info.Status, "running", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                cachedFocusRunning = false;
            }
            return cachedFocusRunning;
        }

        private static int QueryNotificationState()
        {
            try
            {
                int quns;
                if (SHQueryUserNotificationState(out quns) == 0)
                    return quns;
            }
            catch
            {
            }
            return 5; // QUNS_ACCEPTS_NOTIFICATIONS
        }

        private static bool IsInputDesktopLocked()
        {
            IntPtr hDesk = IntPtr.Zero;
            try
            {
                hDesk = OpenInputDesktop(0, false, DESKTOP_SWITCHDESKTOP | DESKTOP_READOBJECTS);
                if (hDesk == IntPtr.Zero)
                {
                    int err = Marshal.GetLastWin32Error();
                    // Access denied (5) 或找不到桌面往往意味着处于锁屏/安全桌面
                    return err == 5;
                }
                return false;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (hDesk != IntPtr.Zero)
                {
                    try { CloseDesktop(hDesk); } catch { }
                }
            }
        }

        private static bool IsForegroundFullscreen()
        {
            try
            {
                IntPtr fg = GetForegroundWindow();
                if (fg == IntPtr.Zero) return false;

                StringBuilder cls = new StringBuilder(64);
                GetClassName(fg, cls, cls.Capacity);
                string clsName = cls.ToString();
                if (clsName.Equals("Progman", StringComparison.OrdinalIgnoreCase) ||
                    clsName.Equals("WorkerW", StringComparison.OrdinalIgnoreCase) ||
                    clsName.Equals("Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) ||
                    clsName.Equals("Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                RECT winRect;
                if (!GetWindowRect(fg, out winRect)) return false;
                int w = winRect.Right - winRect.Left;
                int h = winRect.Bottom - winRect.Top;
                if (w <= 0 || h <= 0) return false;

                IntPtr mon = MonitorFromWindow(fg, MONITOR_DEFAULTTONEAREST);
                if (mon == IntPtr.Zero) return false;
                MONITORINFO mi = new MONITORINFO();
                mi.cbSize = Marshal.SizeOf(typeof(MONITORINFO));
                if (!GetMonitorInfo(mon, ref mi)) return false;

                int mw = Math.Max(1, mi.rcMonitor.Right - mi.rcMonitor.Left);
                int mh = Math.Max(1, mi.rcMonitor.Bottom - mi.rcMonitor.Top);
                return w >= (int)(mw * 0.99) && h >= (int)(mh * 0.99);
            }
            catch
            {
                return false;
            }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            try
            {
                SystemEvents.SessionSwitch -= OnSessionSwitch;
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// 本地待办与提醒持久化存储（%LOCALAPPDATA%\DesktopAssistant\reminders.json）。
    /// </summary>
    public sealed class ReminderStore
    {
        private readonly string filePath;
        private readonly JavaScriptSerializer serializer;
        private readonly object gate = new object();

        public string FilePath { get { return filePath; } }

        public ReminderStore(string filePath)
        {
            this.filePath = String.IsNullOrWhiteSpace(filePath)
                ? Path.Combine(SettingsStore.DefaultDataDirectory(), "reminders.json")
                : filePath;
            this.serializer = new JavaScriptSerializer();
            this.serializer.MaxJsonLength = 8 * 1024 * 1024;
        }

        public List<ReminderItem> ListItems(bool includeCompleted)
        {
            lock (gate)
            {
                List<ReminderItem> all = LoadUnlocked();
                List<ReminderItem> res = new List<ReminderItem>();
                for (int i = 0; i < all.Count; i++)
                {
                    ReminderItem it = all[i];
                    if (includeCompleted || !it.Completed)
                        res.Add(CloneItem(it));
                }
                return res;
            }
        }

        public ReminderItem AddItem(string title, string kind, DateTime? dueAtLocal, string launchAppHint, DateTime nowLocal)
        {
            if (String.IsNullOrWhiteSpace(title))
                throw new ArgumentException("提醒标题不能为空。", "title");

            string normKind = String.IsNullOrWhiteSpace(kind) ? "todo" : kind.Trim().ToLowerInvariant();
            if (normKind != "todo" && normKind != "meeting" && normKind != "custom")
                normKind = "todo";

            ReminderItem item = new ReminderItem
            {
                Id = Guid.NewGuid().ToString("N").Substring(0, 8),
                Title = title.Trim(),
                Kind = normKind,
                DueAtLocal = dueAtLocal.HasValue ? dueAtLocal.Value.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture) : "",
                Completed = false,
                Dismissed = false,
                LaunchAppHint = !String.IsNullOrWhiteSpace(launchAppHint)
                    ? launchAppHint.Trim()
                    : (normKind == "meeting" ? "腾讯会议" : ""),
                CreatedAtLocal = nowLocal.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)
            };

            lock (gate)
            {
                List<ReminderItem> all = LoadUnlocked();
                all.Add(item);
                SaveUnlocked(all);
            }
            return CloneItem(item);
        }

        public bool MarkCompleted(string idOrTitle)
        {
            if (String.IsNullOrWhiteSpace(idOrTitle)) return false;
            string needle = idOrTitle.Trim();
            lock (gate)
            {
                List<ReminderItem> all = LoadUnlocked();
                bool changed = false;
                for (int i = 0; i < all.Count; i++)
                {
                    if (String.Equals(all[i].Id, needle, StringComparison.OrdinalIgnoreCase) ||
                        (!all[i].Completed && all[i].Title.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        all[i].Completed = true;
                        changed = true;
                        break;
                    }
                }
                if (changed) SaveUnlocked(all);
                return changed;
            }
        }

        public bool DeleteItem(string id)
        {
            if (String.IsNullOrWhiteSpace(id)) return false;
            lock (gate)
            {
                List<ReminderItem> all = LoadUnlocked();
                int removed = all.RemoveAll(delegate (ReminderItem it)
                {
                    return String.Equals(it.Id, id.Trim(), StringComparison.OrdinalIgnoreCase);
                });
                if (removed > 0) SaveUnlocked(all);
                return removed > 0;
            }
        }

        public bool SnoozeItem(string id, int minutes, DateTime nowLocal)
        {
            if (String.IsNullOrWhiteSpace(id)) return false;
            lock (gate)
            {
                List<ReminderItem> all = LoadUnlocked();
                for (int i = 0; i < all.Count; i++)
                {
                    if (String.Equals(all[i].Id, id.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        DateTime target = nowLocal.AddMinutes(Math.Max(1, minutes));
                        all[i].SnoozeUntilLocal = target.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
                        all[i].Notified15m = false;
                        all[i].Notified10m = false;
                        all[i].NotifiedDue = false;
                        SaveUnlocked(all);
                        return true;
                    }
                }
                return false;
            }
        }

        public bool DismissItem(string id)
        {
            if (String.IsNullOrWhiteSpace(id)) return false;
            lock (gate)
            {
                List<ReminderItem> all = LoadUnlocked();
                for (int i = 0; i < all.Count; i++)
                {
                    if (String.Equals(all[i].Id, id.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        all[i].Dismissed = true;
                        SaveUnlocked(all);
                        return true;
                    }
                }
                return false;
            }
        }

        internal List<ReminderItem> SnapshotAllLocal()
        {
            lock (gate)
            {
                List<ReminderItem> all = LoadUnlocked();
                List<ReminderItem> copy = new List<ReminderItem>(all.Count);
                for (int i = 0; i < all.Count; i++) copy.Add(CloneItem(all[i]));
                return copy;
            }
        }

        internal void UpdateFlags(string id, Action<ReminderItem> mutator)
        {
            if (String.IsNullOrWhiteSpace(id) || mutator == null) return;
            lock (gate)
            {
                List<ReminderItem> all = LoadUnlocked();
                for (int i = 0; i < all.Count; i++)
                {
                    if (String.Equals(all[i].Id, id, StringComparison.OrdinalIgnoreCase))
                    {
                        mutator(all[i]);
                        SaveUnlocked(all);
                        return;
                    }
                }
            }
        }

        private List<ReminderItem> LoadUnlocked()
        {
            if (String.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return new List<ReminderItem>();
            try
            {
                string raw = File.ReadAllText(filePath, Encoding.UTF8);
                if (String.IsNullOrWhiteSpace(raw)) return new List<ReminderItem>();
                List<ReminderItem> list = serializer.Deserialize<List<ReminderItem>>(raw);
                return list ?? new List<ReminderItem>();
            }
            catch
            {
                return new List<ReminderItem>();
            }
        }

        private void SaveUnlocked(List<ReminderItem> items)
        {
            string json = SettingsStore.FormatJson(serializer.Serialize(items));
            SettingsStore.WriteAllTextAtomic(filePath, json);
        }

        private static ReminderItem CloneItem(ReminderItem it)
        {
            return new ReminderItem
            {
                Id = it.Id ?? "",
                Title = it.Title ?? "",
                Kind = String.IsNullOrEmpty(it.Kind) ? "todo" : it.Kind,
                DueAtLocal = it.DueAtLocal ?? "",
                Completed = it.Completed,
                Dismissed = it.Dismissed,
                LaunchAppHint = it.LaunchAppHint ?? "",
                SnoozeUntilLocal = it.SnoozeUntilLocal ?? "",
                Notified30m = it.Notified30m,
                Notified15m = it.Notified15m,
                Notified10m = it.Notified10m,
                NotifiedDue = it.NotifiedDue,
                CreatedAtLocal = it.CreatedAtLocal ?? ""
            };
        }
    }

    /// <summary>
    /// 贾维斯主动关怀与提醒调度器（纯本地定时，0 模型消耗）：
    /// - 久坐提醒（默认 90m，离开 ≥5m 或锁屏自动清零）
    /// - 护眼提醒（可选，默认 45m）
    /// - 待办提前 30m / 10m / 到期提醒（已完成自动撤销）
    /// - 会议提前 15m 提醒（附带「打开腾讯会议 / 稍后 5 分钟 / 忽略」按钮）
    /// - 节日提前 1 天提醒
    /// - 防打扰：锁屏绝不播报/展示隐私正文；全屏与专注延迟普通提醒、仅保留紧急会议/到期提醒
    /// </summary>
    public sealed class ReminderScheduler
    {
        public const int IdleResetThresholdSeconds = 300; // 离开 5 分钟自动清零

        private readonly ReminderStore reminderStore;
        private readonly SettingsStore settingsStore;
        private readonly IDisturbanceProbe probe;
        private readonly Func<DateTime> nowLocalProvider;

        private DateTime? lastTickLocal;
        private int activeContinuousSeconds;
        private bool sedentaryNotified;
        private bool eyeCareNotified;
        private DateTime sedentarySnoozeUntil = DateTime.MinValue;
        private int confirmSeq;

        public ReminderStore Store { get { return reminderStore; } }
        public int ActiveContinuousSeconds { get { return activeContinuousSeconds; } }

        public ReminderScheduler(
            ReminderStore reminderStore,
            SettingsStore settingsStore,
            IDisturbanceProbe probe,
            Func<DateTime> nowLocalProvider)
        {
            this.reminderStore = reminderStore;
            this.settingsStore = settingsStore;
            this.probe = probe;
            this.nowLocalProvider = nowLocalProvider != null ? nowLocalProvider : delegate { return DateTime.Now; };
        }

        public void ResetSedentaryStreak()
        {
            activeContinuousSeconds = 0;
            sedentaryNotified = false;
            eyeCareNotified = false;
            sedentarySnoozeUntil = DateTime.MinValue;
        }

        public void SnoozeSedentary(int minutes)
        {
            sedentarySnoozeUntil = nowLocalProvider().AddMinutes(Math.Max(1, minutes));
            sedentaryNotified = false;
        }

        public List<ReminderNotification> EvaluateTick(AssistantSettings settings)
        {
            List<ReminderNotification> emitted = new List<ReminderNotification>();
            AssistantSettings cfg = settings ?? new AssistantSettings();
            DateTime now = nowLocalProvider();

            int elapsedSec = 0;
            if (lastTickLocal.HasValue)
            {
                double diff = (now - lastTickLocal.Value).TotalSeconds;
                if (diff > 0 && diff <= 300) elapsedSec = (int)Math.Round(diff);
            }
            lastTickLocal = now;

            DisturbanceState dnd = probe != null ? probe.Probe() : new DisturbanceState();
            int idleSec = probe != null ? probe.GetIdleSeconds() : 0;

            // 1. 追踪连续键鼠活跃时长（离开 ≥5 分钟或锁屏清零）
            if (dnd.IsLocked || idleSec >= IdleResetThresholdSeconds)
            {
                activeContinuousSeconds = 0;
                sedentaryNotified = false;
                eyeCareNotified = false;
            }
            else if (elapsedSec > 0)
            {
                activeContinuousSeconds += elapsedSec;
            }

            if (!cfg.RemindersEnabled)
                return emitted;

            // 2. 防打扰规则 #1：锁屏状态绝不播报或展示任何提醒（保护私人待办正文）
            if (dnd.IsLocked)
                return emitted;

            bool suppressNormal = dnd.IsFullscreenBusy || dnd.IsFocusRunning;

            // 3. 久坐提醒（Normal）
            int sedentaryTargetSec = Math.Max(15, cfg.SedentaryMinutes) * 60;
            if (!sedentaryNotified &&
                activeContinuousSeconds >= sedentaryTargetSec &&
                now >= sedentarySnoozeUntil)
            {
                if (!suppressNormal)
                {
                    sedentaryNotified = true;
                    emitted.Add(new ReminderNotification
                    {
                        Key = "sedentary_" + now.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture),
                        Kind = "sedentary",
                        Urgency = ReminderUrgency.Normal,
                        Title = "久坐提醒",
                        SpokenText = "你已经连续在电脑前坐了" + cfg.SedentaryMinutes + "分钟了，起来活动一下，喝口水吧。",
                        Subtext = "连续活跃 " + (activeContinuousSeconds / 60) + " 分钟",
                        ConfirmId = NextConfirmId("sed"),
                        Actions = new List<AssistantCardAction>
                        {
                            new AssistantCardAction { Id = "rest_5m", Label = "休息 5 分", IsPrimary = true },
                            new AssistantCardAction { Id = "snooze_15m", Label = "稍后 15 分", IsPrimary = false },
                            new AssistantCardAction { Id = "dismiss", Label = "忽略", IsPrimary = false }
                        }
                    });
                }
            }

            // 4. 可选护眼提醒（Normal）
            int eyeTargetSec = Math.Max(15, cfg.EyeCareMinutes) * 60;
            if (cfg.EyeCareEnabled && !eyeCareNotified && activeContinuousSeconds >= eyeTargetSec)
            {
                if (!suppressNormal)
                {
                    eyeCareNotified = true;
                    emitted.Add(new ReminderNotification
                    {
                        Key = "eyecare_" + now.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture),
                        Kind = "eyecare",
                        Urgency = ReminderUrgency.Normal,
                        Title = "护眼提醒",
                        SpokenText = "用眼已经" + cfg.EyeCareMinutes + "分钟了，抬头远眺休息二十秒吧。",
                        Subtext = "护眼间隔 " + cfg.EyeCareMinutes + " 分钟",
                        ConfirmId = NextConfirmId("eye"),
                        Actions = new List<AssistantCardAction>
                        {
                            new AssistantCardAction { Id = "dismiss", Label = "知道了", IsPrimary = true }
                        }
                    });
                }
            }

            // 5. 待办与会议到期提醒
            List<ReminderItem> items = reminderStore.SnapshotAllLocal();
            for (int i = 0; i < items.Count; i++)
            {
                ReminderItem it = items[i];
                if (it.Completed || it.Dismissed || String.IsNullOrWhiteSpace(it.DueAtLocal))
                    continue;

                DateTime due;
                if (!TryParseLocalTime(it.DueAtLocal, out due))
                    continue;

                if (!String.IsNullOrWhiteSpace(it.SnoozeUntilLocal))
                {
                    DateTime snoozeUntil;
                    if (TryParseLocalTime(it.SnoozeUntilLocal, out snoozeUntil) && now < snoozeUntil)
                        continue;
                }

                double minsLeft = (due - now).TotalMinutes;
                if (String.Equals(it.Kind, "meeting", StringComparison.OrdinalIgnoreCase))
                {
                    if (minsLeft <= 15.0 && minsLeft >= -5.0 && !it.Notified15m)
                    {
                        // 会议前 15 分钟属于 Urgent：专注/全屏仍允许提醒（锁屏已在上方拦截）
                        string appHint = String.IsNullOrWhiteSpace(it.LaunchAppHint) ? "腾讯会议" : it.LaunchAppHint;
                        int showMins = Math.Max(1, (int)Math.Ceiling(minsLeft));
                        string timeDesc = minsLeft <= 0.5 ? "马上开始了" : ("还有大约" + showMins + "分钟");

                        reminderStore.UpdateFlags(it.Id, delegate (ReminderItem target) { target.Notified15m = true; });
                        emitted.Add(new ReminderNotification
                        {
                            Key = "meeting_15m_" + it.Id,
                            ReminderId = it.Id,
                            Kind = "meeting",
                            Urgency = ReminderUrgency.Urgent,
                            Title = "会议提醒 · " + it.Title,
                            SpokenText = "提醒你，「" + it.Title + "」" + timeDesc + "，需要我帮你打开" + appHint + "吗？",
                            Subtext = due.ToString("HH:mm", CultureInfo.InvariantCulture) + " · 可直接说「打开」",
                            LaunchAppHint = appHint,
                            ConfirmId = NextConfirmId("mtg"),
                            Actions = new List<AssistantCardAction>
                            {
                                new AssistantCardAction { Id = "open_meeting", Label = "打开" + appHint, IsPrimary = true },
                                new AssistantCardAction { Id = "snooze_5m", Label = "稍后 5 分", IsPrimary = false },
                                new AssistantCardAction { Id = "dismiss", Label = "忽略", IsPrimary = false }
                            }
                        });
                    }
                }
                else
                {
                    // 普通待办：提前 30m (Normal)、提前 10m (Urgent)、到期 (Urgent)
                    if (minsLeft <= 0.0 && minsLeft >= -10.0 && !it.NotifiedDue)
                    {
                        reminderStore.UpdateFlags(it.Id, delegate (ReminderItem target)
                        {
                            target.NotifiedDue = true;
                            target.Notified10m = true;
                            target.Notified30m = true;
                        });
                        emitted.Add(new ReminderNotification
                        {
                            Key = "todo_due_" + it.Id,
                            ReminderId = it.Id,
                            Kind = "todo",
                            Urgency = ReminderUrgency.Urgent,
                            Title = "待办到期 · " + it.Title,
                            SpokenText = "时间到了，别忘了处理「" + it.Title + "」。",
                            Subtext = "预定时间 " + due.ToString("HH:mm", CultureInfo.InvariantCulture),
                            ConfirmId = NextConfirmId("td"),
                            Actions = new List<AssistantCardAction>
                            {
                                new AssistantCardAction { Id = "complete", Label = "已完成", IsPrimary = true },
                                new AssistantCardAction { Id = "snooze_5m", Label = "稍后 5 分", IsPrimary = false },
                                new AssistantCardAction { Id = "dismiss", Label = "忽略", IsPrimary = false }
                            }
                        });
                    }
                    else if (minsLeft > 0.0 && minsLeft <= 10.0 && !it.Notified10m)
                    {
                        int showMins = Math.Max(1, (int)Math.Ceiling(minsLeft));
                        reminderStore.UpdateFlags(it.Id, delegate (ReminderItem target)
                        {
                            target.Notified10m = true;
                            target.Notified30m = true;
                        });
                        emitted.Add(new ReminderNotification
                        {
                            Key = "todo_10m_" + it.Id,
                            ReminderId = it.Id,
                            Kind = "todo",
                            Urgency = ReminderUrgency.Urgent,
                            Title = "待办临近 · " + it.Title,
                            SpokenText = "「" + it.Title + "」还有大约" + showMins + "分钟就到期了。",
                            Subtext = due.ToString("HH:mm", CultureInfo.InvariantCulture) + " 截止",
                            ConfirmId = NextConfirmId("td"),
                            Actions = new List<AssistantCardAction>
                            {
                                new AssistantCardAction { Id = "complete", Label = "已完成", IsPrimary = true },
                                new AssistantCardAction { Id = "snooze_5m", Label = "稍后 5 分", IsPrimary = false }
                            }
                        });
                    }
                    else if (minsLeft > 10.0 && minsLeft <= 30.0 && !it.Notified30m)
                    {
                        if (!suppressNormal)
                        {
                            reminderStore.UpdateFlags(it.Id, delegate (ReminderItem target) { target.Notified30m = true; });
                            emitted.Add(new ReminderNotification
                            {
                                Key = "todo_30m_" + it.Id,
                                ReminderId = it.Id,
                                Kind = "todo",
                                Urgency = ReminderUrgency.Normal,
                                Title = "待办预告 · " + it.Title,
                                SpokenText = "半小时后有一项待办：「" + it.Title + "」。",
                                Subtext = due.ToString("HH:mm", CultureInfo.InvariantCulture) + " 截止",
                                ConfirmId = NextConfirmId("td"),
                                Actions = new List<AssistantCardAction>
                                {
                                    new AssistantCardAction { Id = "dismiss", Label = "知道了", IsPrimary = true }
                                }
                            });
                        }
                    }
                }
            }

            // 6. 节日提前 1 天提醒（每天至多一次，Normal）
            string todayStr = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (!suppressNormal && now.Hour >= 9 && !String.Equals(cfg.LastHolidayNotifyDate, todayStr, StringComparison.Ordinal))
            {
                string holidayTomorrow = OfflineCalendar.GetHolidayTomorrow(now.Date);
                if (!String.IsNullOrEmpty(holidayTomorrow))
                {
                    cfg.LastHolidayNotifyDate = todayStr;
                    if (settingsStore != null)
                    {
                        try { settingsStore.Save(cfg); } catch { }
                    }
                    emitted.Add(new ReminderNotification
                    {
                        Key = "holiday_" + todayStr,
                        Kind = "holiday",
                        Urgency = ReminderUrgency.Normal,
                        Title = "节日预告",
                        SpokenText = "明天就是" + holidayTomorrow + "了，提前祝你节日愉快。",
                        Subtext = "明日节日：" + holidayTomorrow,
                        ConfirmId = NextConfirmId("hol"),
                        Actions = new List<AssistantCardAction>
                        {
                            new AssistantCardAction { Id = "dismiss", Label = "收到", IsPrimary = true }
                        }
                    });
                }
            }

            return emitted;
        }

        public string HandleCardAction(ReminderNotification notif, string actionId, AppLauncher launcher)
        {
            if (notif == null || String.IsNullOrWhiteSpace(actionId)) return "";
            string act = actionId.Trim().ToLowerInvariant();
            DateTime now = nowLocalProvider();

            if (act == "open_meeting" && launcher != null)
            {
                string target = String.IsNullOrWhiteSpace(notif.LaunchAppHint) ? "腾讯会议" : notif.LaunchAppHint;
                AppLaunchResult r = launcher.LaunchByQuery(target, false, null);
                return r.Message;
            }
            if (act == "rest_5m")
            {
                ResetSedentaryStreak();
                return "好的，久坐计时已重置，好好休息一下。";
            }
            if (act == "snooze_15m")
            {
                SnoozeSedentary(15);
                return "好的，15 分钟后再提醒你。";
            }
            if (act == "snooze_5m")
            {
                if (!String.IsNullOrEmpty(notif.ReminderId))
                    reminderStore.SnoozeItem(notif.ReminderId, 5, now);
                else
                    SnoozeSedentary(5);
                return "好的，5 分钟后再提醒你。";
            }
            if (act == "complete" && !String.IsNullOrEmpty(notif.ReminderId))
            {
                reminderStore.MarkCompleted(notif.ReminderId);
                return "已标记为完成。";
            }
            if (act == "dismiss" && !String.IsNullOrEmpty(notif.ReminderId))
            {
                reminderStore.DismissItem(notif.ReminderId);
            }
            return "";
        }

        private string NextConfirmId(string prefix)
        {
            confirmSeq++;
            return prefix + "_" + confirmSeq + "_" + Guid.NewGuid().ToString("N").Substring(0, 4);
        }

        public static bool TryParseLocalTime(string iso, out DateTime dt)
        {
            dt = DateTime.MinValue;
            if (String.IsNullOrWhiteSpace(iso)) return false;
            return DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out dt);
        }
    }
}
