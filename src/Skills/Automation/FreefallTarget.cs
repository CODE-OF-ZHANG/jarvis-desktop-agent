using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Automation;

namespace DesktopAssistant
{
    internal sealed class FreefallStep
    {
        public string Kind, Label, Component, Style;
        public int Left, Top, Width, Height, X, Y;
        public bool Focused, Unobstructed, Free, QuotaKnown;
        public bool Risky { get; set; }
        public AutomationElement Element;

        internal bool Allowed(L2ActionRequest req)
        {
            if (req.ActionType == "notepad_write") return Kind == "write" && req.PrivateAppName == "notepad";
            if (req.ActionType != "lume_control" || Component != req.Component || Risky ||
                !Focused || !Unobstructed || X < 0 || Y < 0 || X >= Width || Y >= Height ||
                String.IsNullOrEmpty(Label) || Width > 8192 || Height > 8192) return false;
            if (Kind == "navigate") return Label == Component;
            if (Kind != req.Operation || Style != req.Style) return false;
            if (Kind == "enable" || Kind == "disable") return Label == Component;
            if (Kind == "style") return Label == "应用" + Style || Label == Style;
            return Kind == "download" && Free && QuotaKnown && Label == "免费下载并应用" + Style;
        }
    }

    internal interface IFreefallTarget : IDisposable
    {
        bool Paused { get; }
        bool Stopped { get; }
        string Prepare(L2ActionRequest request);
        void Open(L2ActionRequest request, Func<bool> active);
        void Resume();
        FreefallStep Next(L2ActionRequest request);
        bool Check(FreefallStep step, L2ActionRequest request);
        string Apply(FreefallStep step, L2ActionRequest request, Func<bool> active);
        bool Verified(L2ActionRequest request);
    }

    internal sealed class FreefallTarget : IFreefallTarget
    {
        private readonly SettingsStore store;
        private readonly AssistantSettings settings;
        private FreefallRuntime runtime;
        private FreefallNotepad notepad;
        private bool wrote;
        private FreefallLumeWindow window;
        private readonly LumeDataReader reader = new LumeDataReader();
        private string originalDirectory;
        private string style;
        private bool navigated;

        public FreefallTarget(SettingsStore store, AssistantSettings settings)
        {
            this.store = store;
            this.settings = settings;
        }

        public bool Paused { get { return runtime != null && runtime.Paused; } }
        public bool Stopped { get { return runtime != null && runtime.Stopped; } }

        public string Prepare(L2ActionRequest req)
        {
            if (req.ActionType == "notepad_write") return "";
            var snapshot = reader.ReadSnapshot(DateTime.Today);
            originalDirectory = snapshot.DataDirectory;
            if (!snapshot.Available || String.IsNullOrEmpty(originalDirectory)) return "无法核验 Lume 数据目录，未操作。";
            if (req.Operation == "style" || req.Operation == "download")
            {
                if (req.Component != "时钟" && req.Component != "日历")
                    return "该组件没有可复核的样式字段，请手动操作。";
                style = req.Style == "像素风" || req.Style == "像素" ? "pixel" : req.Style;
                if (req.Component == "时钟" && req.Operation == "style")
                {
                    var matches = snapshot.ClockAvailableStyles.FindAll(delegate(string name)
                    {
                        return name.Equals(req.Style, StringComparison.OrdinalIgnoreCase) ||
                            name.Equals(style, StringComparison.OrdinalIgnoreCase);
                    });
                    if (matches.Count != 1) return "没有唯一匹配的时钟样式，请指定本地配置名。";
                    style = matches[0];
                }
            }
            else
            {
                bool? state;
                if (!snapshot.Components.TryGetValue(req.Component, out state) || !state.HasValue)
                    return "无法核验组件当前状态，请手动操作。";
            }
            return Matches(snapshot, req) ? "Lume 已是目标状态，未进行任何操作。" : "";
        }

        public void Open(L2ActionRequest req, Func<bool> active)
        {
            var install = FreefallDesktopRunner.DiscoverInstallation(settings);
            if (req.ActionType == "notepad_write" && !install.IsBackgroundReady)
                throw new InvalidOperationException("后台不可用，缺少 Freefall 内置 Python 或 Windows 客户端。");
            runtime = new FreefallRuntime(install, store, active);
            if (req.ActionType == "notepad_write")
            {
                notepad = new FreefallNotepad();
                notepad.Open();
                runtime.VerifyDependencies();
                runtime.VerifyBackground();
                return;
            }
            window = new FreefallLumeWindow(store);
            runtime.StartMonitor();
        }

        public void Resume() { runtime.Resume(); }

        public FreefallStep Next(L2ActionRequest req)
        {
            return notepad != null ? new FreefallStep { Kind = "write" } : window.Inspect(req, navigated);
        }

        public bool Check(FreefallStep step, L2ActionRequest req)
        {
            return notepad != null || runtime.CheckStep(step, req.TaskPrompt);
        }

        public string Apply(FreefallStep step, L2ActionRequest req, Func<bool> active)
        {
            if (notepad != null)
            {
                wrote = notepad.WriteOnce(req.MessageBody, active);
                return wrote ? "done" : "unverified";
            }
            if (!String.Equals(originalDirectory, reader.ResolveActiveDataDirectory(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("数据目录发生变化，已停止。");
            var current = window.Inspect(req, navigated);
            if (current == null || !current.Allowed(req) || current.Kind != step.Kind || current.Label != step.Label ||
                current.X != step.X || current.Y != step.Y || !Automation.Compare(step.Element, current.Element))
                return "unverified";
            if (!active() || Paused || Stopped) throw new OperationCanceledException();
            if (current.Kind == "enable" || current.Kind == "disable")
            {
                var toggle = (TogglePattern)current.Element.GetCurrentPattern(TogglePattern.Pattern);
                if (toggle.Current.ToggleState != (current.Kind == "enable" ? ToggleState.Off : ToggleState.On))
                    return "unverified";
                if (!active() || Paused || !window.StillValid(current)) throw new OperationCanceledException();
                toggle.Toggle();
            }
            else if (current.Kind == "navigate")
            {
                var select = (SelectionItemPattern)current.Element.GetCurrentPattern(SelectionItemPattern.Pattern);
                if (!active() || Paused || !window.StillValid(current)) throw new OperationCanceledException();
                select.Select();
                navigated = true;
                Thread.Sleep(250);
                return "next";
            }
            else
            {
                var invoke = (InvokePattern)current.Element.GetCurrentPattern(InvokePattern.Pattern);
                if (!active() || Paused || !window.StillValid(current)) throw new OperationCanceledException();
                invoke.Invoke();
            }
            // 等待配置刷新只重读，不重复操作。
            int attempts = req.Operation == "download" ? 75 : 12;
            while (attempts-- > 0 && active() && !Paused && window.StillValid(current))
            {
                if (Verified(req)) return "done";
                Thread.Sleep(150);
            }
            return "unverified";
        }

        public bool Verified(L2ActionRequest req)
        {
            return notepad != null ? wrote : Matches(reader.ReadSnapshot(DateTime.Today), req);
        }

        private bool Matches(LumeSnapshot snapshot, L2ActionRequest req)
        {
            if (!snapshot.Available || !String.Equals(snapshot.DataDirectory, originalDirectory, StringComparison.OrdinalIgnoreCase))
                return false;
            if (!String.IsNullOrEmpty(style))
                return String.Equals(req.Component == "时钟" ? snapshot.ClockStyle : snapshot.CalendarTheme,
                    style, StringComparison.OrdinalIgnoreCase);
            bool? state;
            return snapshot.Components.TryGetValue(req.Component, out state) && state == (req.Operation == "enable");
        }

        public void Dispose() { if (runtime != null) runtime.Dispose(); }
    }

    // 只接受已在前台且与白名单快捷方式目标一致的设置窗。不对自绘区域猜坐标。
    internal sealed class FreefallLumeWindow
    {
        [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int count);
        [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hwnd, out Rect rect);
        [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr hwnd, ref Point point);
        [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, int flag);
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);
        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);

        private readonly IntPtr hwnd, monitor;
        private readonly int pid;
        private readonly long started;
        private readonly uint dpi;
        private readonly string appPath;
        private readonly Rect client;
        private readonly Point origin;

        internal FreefallLumeWindow(SettingsStore store)
        {
            hwnd = GetForegroundWindow();
            var cls = new StringBuilder(128);
            if (hwnd == IntPtr.Zero || GetClassName(hwnd, cls, 128) <= 0 || cls.ToString() != "Lume.Remake.SettingsShell")
                throw new InvalidOperationException("请先打开 Lume 设置并保持在前台，未切换窗口。");
            GetWindowThreadProcessId(hwnd, out pid);
            using (var process = Process.GetProcessById(pid))
            {
                started = process.StartTime.ToUniversalTime().Ticks;
                appPath = process.MainModule.FileName;
            }
            bool trusted = false;
            if (Regex.IsMatch(Path.GetFileName(appPath), @"^Lume(?:\.Remake)?\.exe$", RegexOptions.IgnoreCase) &&
                !AssistantPaths.IsLinked(appPath))
            {
                foreach (var entry in AppLauncher.CreateDefault(store).DiscoverWhitelist())
                {
                    if (!Regex.IsMatch(entry.Title, @"^Lume(?:\s*Desktop|桌面)?$", RegexOptions.IgnoreCase) ||
                        !entry.Path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) || AssistantPaths.IsLinked(entry.Path)) continue;
                    string args;
                    string target = WhitelistAppEntry.ResolveShortcutTarget(entry.Path, out args);
                    if (String.IsNullOrWhiteSpace(args) && String.Equals(target, appPath, StringComparison.OrdinalIgnoreCase))
                        trusted = true;
                }
            }
            if (!trusted || !GetClientRect(hwnd, out client) || !ClientToScreen(hwnd, ref origin) ||
                client.Right <= 0 || client.Bottom <= 0)
                throw new InvalidOperationException("无法核对 Lume 设置窗进程或客户区，已停止。");
            dpi = GetDpiForWindow(hwnd);
            monitor = MonitorFromWindow(hwnd, 0);
        }

        internal bool StillValid(FreefallStep step)
        {
            int current;
            Rect area;
            var point = new Point();
            var name = new StringBuilder(128);
            GetWindowThreadProcessId(hwnd, out current);
            if (current != pid || hwnd != GetForegroundWindow() || !GetClientRect(hwnd, out area) ||
                GetClassName(hwnd, name, 128) <= 0 || name.ToString() != "Lume.Remake.SettingsShell" ||
                !area.Equals(client) || !ClientToScreen(hwnd, ref point) || !point.Equals(origin) ||
                dpi == 0 || GetDpiForWindow(hwnd) != dpi || monitor == IntPtr.Zero || MonitorFromWindow(hwnd, 0) != monitor)
                return false;
            using (var proc = Process.GetProcessById(current))
                if (proc.StartTime.ToUniversalTime().Ticks != started || proc.MainModule.FileName != appPath) return false;
            if (step == null) return true;
            var hit = new Point { X = step.X + origin.X, Y = step.Y + origin.Y };
            return GetAncestor(WindowFromPoint(hit), 2) == hwnd;
        }

        private static AutomationElement Unique(AutomationElement root, string name, ControlType type)
        {
            var list = root.FindAll(TreeScope.Descendants, new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, type),
                new PropertyCondition(AutomationElement.IsOffscreenProperty, false),
                new PropertyCondition(AutomationElement.NameProperty, name)));
            return list.Count == 1 && list[0].Current.IsEnabled ? list[0] : null;
        }

        internal FreefallStep Inspect(L2ActionRequest req, bool navigated)
        {
            if (!StillValid(null)) return null;
            var root = AutomationElement.FromHandle(hwnd);
            var controls = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.IsOffscreenProperty, false));
            if (controls.Count == 0 || controls.Count > 500)
                throw new InvalidOperationException("设置窗没有可核验的控件，已停止，不会改用整屏。");
            foreach (AutomationElement item in controls)
                if (item.Current.IsPassword || item.Current.ControlType == ControlType.Window ||
                    Regex.IsMatch(item.Current.Name ?? "", "登录|扫码|会员|付费|支付|充值|购买|验证码|限额|用尽|额度不足|跳转|外部|https?://|￥|¥"))
                    return null;

            var step = new FreefallStep {
                Kind = req.Operation, Label = req.Component, Component = req.Component, Style = req.Style,
                Width = client.Right, Height = client.Bottom, Left = origin.X, Top = origin.Y, Focused = true
            };
            if (req.Operation == "enable" || req.Operation == "disable")
                step.Element = Unique(root, req.Component, ControlType.CheckBox);
            else
            {
                var tab = Unique(root, req.Component, ControlType.TabItem);
                if (tab == null) return null;
                if (!((SelectionItemPattern)tab.GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected)
                {
                    if (navigated) return null;
                    step.Kind = "navigate";
                    step.Element = tab;
                }
                else if (req.Operation == "style")
                {
                    step.Label = "应用" + req.Style;
                    step.Element = Unique(root, step.Label, ControlType.Button);
                    if (step.Element == null)
                    {
                        step.Label = req.Style;
                        step.Element = Unique(root, step.Label, ControlType.Button);
                    }
                }
                else
                {
                    var group = Unique(root, req.Style, ControlType.Group);
                    if (group == null) return null;
                    step.Free = Unique(group, "免费", ControlType.Text) != null;
                    step.QuotaKnown = Unique(group, "不限次数", ControlType.Text) != null ||
                        Unique(group, "下载额度充足", ControlType.Text) != null;
                    step.Label = "免费下载并应用" + req.Style;
                    step.Element = Unique(group, step.Label, ControlType.Button);
                }
            }
            if (step.Element == null || step.Element.Current.ProcessId != pid) return null;
            var bounds = step.Element.Current.BoundingRectangle;
            if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0) return null;
            step.X = (int)(bounds.Left + bounds.Width / 2) - origin.X;
            step.Y = (int)(bounds.Top + bounds.Height / 2) - origin.Y;
            step.Unobstructed = StillValid(step);
            return step;
        }
    }
}
