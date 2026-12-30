using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Automation;
using System.Xml.Linq;
using Microsoft.Win32;

namespace DesktopAssistant
{
    public sealed class WindowCandidate
    {
        public IntPtr Hwnd { get; set; }
        public uint ProcessId { get; set; }
        public string ProcessName { get; set; }
        public string ClassName { get; set; }
        public string Title { get; set; }
        public bool IsVisible { get; set; }
        public bool IsIconic { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }

        public WindowCandidate()
        {
            Hwnd = IntPtr.Zero;
            ProcessId = 0;
            ProcessName = "";
            ClassName = "";
            Title = "";
        }
    }

    public sealed class MainWindowSelectionResult
    {
        public WindowCandidate Selected { get; set; }
        public bool IsAmbiguous { get; set; }
        public List<WindowCandidate> ValidCandidates { get; set; }

        public MainWindowSelectionResult()
        {
            ValidCandidates = new List<WindowCandidate>();
        }
    }

    public enum AppActivationOutcome
    {
        NotRunning = 0,
        ActivatedVisibleWindow = 1,
        AmbiguousMultipleWindows = 2,
        ActivatedViaHotkey = 3,
        ActivatedViaNativeTray = 4,
        ActivatedViaLumeTray = 5,
        ActivatedViaSingleInstanceRelaunch = 6,
        HiddenInTrayUnresolved = 7
    }

    public sealed class AppActivationResult
    {
        public AppActivationOutcome Outcome { get; set; }
        public IntPtr Hwnd { get; set; }
        public bool ProcessAlreadyRunning { get; set; }
        public int CandidateCount { get; set; }
        public string Detail { get; set; }

        public bool Activated
        {
            get
            {
                return Outcome == AppActivationOutcome.ActivatedVisibleWindow ||
                       Outcome == AppActivationOutcome.ActivatedViaHotkey ||
                       Outcome == AppActivationOutcome.ActivatedViaNativeTray ||
                       Outcome == AppActivationOutcome.ActivatedViaLumeTray ||
                       Outcome == AppActivationOutcome.ActivatedViaSingleInstanceRelaunch;
            }
        }

        public AppActivationResult()
        {
            Detail = "";
        }
    }

    /// <summary>
    /// 共享应用窗口查找与方案 A 四级安全唤起器：
    /// 1. 仅对唯一可见或任务栏最小化（IsVisible=true）的主窗口恢复置前；检测到多主窗/多账号时停止并提示选择，严禁按面积盲选；
    /// 2. 官方全局热键（RegisterHotKey 无副作用探测已注册后触发并校验主窗）；
    /// 3. Windows 原生任务栏可见时，UIA 严格边界名称匹配（常驻通知区 + 溢出区）并校验主窗；
    /// 4. 原生任务栏被 Lume 隐藏且为用户主动「打开 &lt;白名单应用&gt;」时，动态获取 Lume Dock/MenuBar 实时矩形做纯本地图标匹配；
    /// 严禁对 IsVisible=false 隐藏句柄硬调 Win32 ShowWindow(SW_SHOW)，严禁后台重跑微信 4.x / QQ 弹新登录窗。
    /// </summary>
    public static partial class WindowActivator
    {
        private const int SW_RESTORE = 9;
        private const uint GW_OWNER = 4;
        private const int DWMWA_CLOAKED = 14;
        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_LAYERED = 0x00080000;
        private const uint LWA_ALPHA = 0x00000002;
        private const uint MOD_ALT = 0x0001;
        private const uint MOD_CONTROL = 0x0002;
        private const uint MOD_SHIFT = 0x0004;
        private const uint MOD_WIN = 0x0008;
        private const uint MOD_NOREPEAT = 0x4000;
        private const int ERROR_HOTKEY_ALREADY_REGISTERED = 1409;
        private const uint INPUT_KEYBOARD = 1;
        private const uint KEYEVENTF_KEYUP = 0x0002;
        private const ushort VK_SHIFT = 0x10;
        private const ushort VK_CONTROL = 0x11;
        private const ushort VK_MENU = 0x12;
        private const ushort VK_LWIN = 0x5B;

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct INPUTUNION
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint type;
            public INPUTUNION U;
        }

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindow(string lpClassName, string lpWindowName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowEx(IntPtr hwndParent, IntPtr hwndChildAfter, string lpszClass, string lpszWindow);

        [DllImport("user32.dll")]
        private static extern IntPtr GetShellWindow();

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        private static extern bool GetLayeredWindowAttributes(IntPtr hwnd, out uint pcrKey, out byte pbAlpha, out uint pdwFlags);

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        internal static bool IsWeChatPersonalName(string appNameOrTitle)
        {
            string a = NormalizeAppTag(appNameOrTitle);
            if (String.IsNullOrEmpty(a)) return false;
            if (a.Contains("企业微信") || a.Contains("wecom") || a.Contains("wxwork") ||
                a.Contains("开发者工具") || a.Contains("devtools") || a.Contains("输入法"))
                return false;
            return a == "微信" || a == "wechat" || a == "weixin" || a == "weixin.exe" || a == "wechat.exe";
        }

        internal static bool IsQqPersonalName(string appNameOrTitle)
        {
            string a = NormalizeAppTag(appNameOrTitle);
            if (String.IsNullOrEmpty(a)) return false;
            if (a.Contains("音乐") || a.Contains("music") || a.Contains("浏览器") || a.Contains("browser") ||
                a.Contains("影音") || a.Contains("游戏") || a.Contains("输入法") || a.Contains("拼音") ||
                a.Contains("邮箱") || a.Contains("管家"))
                return false;
            return a == "qq" || a == "腾讯qq" || a == "扣扣" || a == "qqnt" || a == "qq.exe" || a == "qqnt.exe";
        }

        internal static bool IsTimName(string appNameOrTitle)
        {
            string a = NormalizeAppTag(appNameOrTitle);
            return a == "tim" || a == "tim.exe";
        }

        private static string NormalizeAppTag(string appNameOrTitle)
        {
            return (appNameOrTitle ?? "").Trim().Replace(" ", "").Replace("（公用）", "").Replace("(公用)", "").ToLowerInvariant();
        }

        public static string[] ResolveSingleInstanceProcessNames(string appNameOrTitle)
        {
            string a = NormalizeAppTag(appNameOrTitle);
            if (IsWeChatPersonalName(a)) return new[] { "Weixin", "WeChat" };
            if (IsQqPersonalName(a)) return new[] { "QQ", "QQNT" };
            if (IsTimName(a)) return new[] { "TIM" };
            if (a.Contains("企业微信") || a.Contains("wecom") || a.Contains("wxwork")) return new[] { "WXWork" };
            if (a.Contains("飞书") || a.Contains("lark")) return new[] { "Feishu", "Lark" };
            if (a.Contains("钉钉") || a.Contains("dingtalk")) return new[] { "DingTalk" };
            if (a.Contains("腾讯会议") || a.Contains("wemeet")) return new[] { "wemeetapp", "WeMeet" };
            if (a == "qq音乐" || a == "qqmusic" || a == "腾讯音乐") return new[] { "QQMusic" };
            if (a == "网易云音乐" || a == "cloudmusic") return new[] { "cloudmusic" };
            return new string[0];
        }

        public static bool IsAnyProcessRunning(string[] processNames)
        {
            if (processNames == null || processNames.Length == 0) return false;
            for (int i = 0; i < processNames.Length; i++)
            {
                try
                {
                    Process[] procs = Process.GetProcessesByName(processNames[i]);
                    bool found = procs.Length > 0;
                    for (int p = 0; p < procs.Length; p++)
                    {
                        try { procs[p].Dispose(); } catch { }
                    }
                    if (found) return true;
                }
                catch
                {
                }
            }
            return false;
        }

        public static IntPtr FindExistingMainWindow(string[] processNames)
        {
            bool ambiguous;
            List<WindowCandidate> valid;
            return FindExistingMainWindow(processNames, out ambiguous, out valid);
        }

        public static IntPtr FindExistingMainWindow(string[] processNames, out bool isAmbiguous, out List<WindowCandidate> validCandidates)
        {
            isAmbiguous = false;
            validCandidates = new List<WindowCandidate>();
            if (processNames == null || processNames.Length == 0) return IntPtr.Zero;

            List<WindowCandidate> candidates = EnumerateProcessTopWindows(processNames);
            MainWindowSelectionResult sel = SelectMainWindow(candidates);
            isAmbiguous = sel.IsAmbiguous;
            validCandidates = sel.ValidCandidates;
            return sel.Selected != null ? sel.Selected.Hwnd : IntPtr.Zero;
        }

        internal static List<WindowCandidate> EnumerateProcessTopWindows(string[] processNames)
        {
            List<WindowCandidate> candidates = new List<WindowCandidate>();
            if (processNames == null || processNames.Length == 0) return candidates;
            Dictionary<uint, string> pidToProc = new Dictionary<uint, string>();

            for (int i = 0; i < processNames.Length; i++)
            {
                try
                {
                    Process[] procs = Process.GetProcessesByName(processNames[i]);
                    for (int p = 0; p < procs.Length; p++)
                    {
                        try
                        {
                            pidToProc[(uint)procs[p].Id] = procs[p].ProcessName ?? processNames[i];
                        }
                        finally
                        {
                            try { procs[p].Dispose(); } catch { }
                        }
                    }
                }
                catch
                {
                }
            }

            if (pidToProc.Count == 0) return candidates;

            EnumWindows(delegate (IntPtr hWnd, IntPtr lParam)
            {
                uint pid;
                GetWindowThreadProcessId(hWnd, out pid);
                string procName;
                if (!pidToProc.TryGetValue(pid, out procName)) return true;
                if (GetWindow(hWnd, GW_OWNER) != IntPtr.Zero) return true;

                StringBuilder clsSb = new StringBuilder(128);
                GetClassName(hWnd, clsSb, clsSb.Capacity);
                StringBuilder titleSb = new StringBuilder(256);
                GetWindowText(hWnd, titleSb, titleSb.Capacity);

                RECT wr;
                int w = 0, h = 0;
                if (GetWindowRect(hWnd, out wr))
                {
                    w = Math.Max(0, wr.Right - wr.Left);
                    h = Math.Max(0, wr.Bottom - wr.Top);
                }

                bool isVis = IsWindowVisible(hWnd);
                if (isVis)
                {
                    int cloaked = 0;
                    try
                    {
                        if (DwmGetWindowAttribute(hWnd, DWMWA_CLOAKED, out cloaked, sizeof(int)) == 0 && cloaked != 0)
                            isVis = false;
                    }
                    catch { }
                }

                candidates.Add(new WindowCandidate
                {
                    Hwnd = hWnd,
                    ProcessId = pid,
                    ProcessName = procName,
                    ClassName = clsSb.ToString(),
                    Title = titleSb.ToString(),
                    IsVisible = isVis,
                    IsIconic = IsIconic(hWnd),
                    Width = w,
                    Height = h
                });
                return true;
            }, IntPtr.Zero);

            return candidates;
        }

        /// <summary>
        /// 严禁同分按窗口面积盲选：
        /// 当存在多个有效可见主窗（同分、跨多账号 PID、或均为高分主窗且分差不足 80）时，
        /// 明确标记 IsAmbiguous = true 且返回 Selected = null，交由上层停止并提示用户选择。
        /// </summary>
        public static MainWindowSelectionResult SelectMainWindow(List<WindowCandidate> candidates)
        {
            MainWindowSelectionResult res = new MainWindowSelectionResult();
            if (candidates == null || candidates.Count == 0) return res;

            List<KeyValuePair<WindowCandidate, int>> scored = new List<KeyValuePair<WindowCandidate, int>>();
            for (int i = 0; i < candidates.Count; i++)
            {
                WindowCandidate c = candidates[i];
                int s = ScoreWindowCandidate(c);
                if (s >= 80)
                {
                    scored.Add(new KeyValuePair<WindowCandidate, int>(c, s));
                }
            }

            if (scored.Count == 0) return res;

            scored.Sort(delegate (KeyValuePair<WindowCandidate, int> a, KeyValuePair<WindowCandidate, int> b)
            {
                return b.Value.CompareTo(a.Value);
            });

            for (int i = 0; i < scored.Count; i++)
                res.ValidCandidates.Add(scored[i].Key);

            if (scored.Count == 1)
            {
                res.Selected = scored[0].Key;
                return res;
            }

            int topScore = scored[0].Value;
            int secondScore = scored[1].Value;

            // 多账号（不同非零 PID 的有效主窗）或同分或两个高分主窗分差不足 80，一律禁止盲选
            HashSet<uint> distinctPids = new HashSet<uint>();
            for (int i = 0; i < scored.Count; i++)
            {
                if (scored[i].Key.ProcessId != 0)
                    distinctPids.Add(scored[i].Key.ProcessId);
            }

            if (topScore == secondScore || distinctPids.Count > 1 || (topScore - secondScore) < 80)
            {
                res.IsAmbiguous = true;
                res.Selected = null;
                return res;
            }

            res.Selected = scored[0].Key;
            return res;
        }

        public static WindowCandidate SelectBestMainWindow(List<WindowCandidate> candidates)
        {
            return SelectMainWindow(candidates).Selected;
        }

        public static int ScoreWindowCandidate(WindowCandidate c)
        {
            if (c == null || c.Hwnd == IntPtr.Zero) return 0;
            // 仅选择可见或任务栏最小化（IsVisible=true）的主窗口；
            // 已收起到系统托盘的隐藏窗（IsVisible=false）不可通过 Win32 ShowWindow(SW_SHOW) 硬拉，
            // 否则会绕过 Qt (Weixin 4.x) / Electron (QQNT) 内部状态机导致窗口无法手动关闭。
            if (!c.IsVisible) return 0;
            string cls = (c.ClassName ?? "").Trim();
            string clsLow = cls.ToLowerInvariant();
            string title = (c.Title ?? "").Trim();
            string titleLow = title.ToLowerInvariant();

            // 排除极小无标题隐藏工具窗、阴影窗、托盘辅助窗与独立登录弹窗
            if (clsLow.Contains("shadow") || clsLow.Contains("tray") || clsLow.Contains("tooltip") ||
                clsLow.Contains("ime") || clsLow.Contains("msctfime") || clsLow == "dummy")
            {
                return 0;
            }
            if (clsLow.Contains("login") || titleLow == "登录" || titleLow == "微信登录" || titleLow == "qq登录")
            {
                return 20;
            }

            int score = 0;

            // 微信 3.x / 微信 4.x (Weixin.exe) / QQ / QQNT / 飞书 / 钉钉 已知主窗口类
            if (cls.Equals("WeChatMainWndForPC", StringComparison.OrdinalIgnoreCase) ||
                clsLow.Contains("mmui::mainwindow") ||
                cls.Equals("TXGuiFoundation", StringComparison.OrdinalIgnoreCase))
            {
                score += 220;
            }
            else if (clsLow.StartsWith("qt", StringComparison.Ordinal) ||
                     cls.Equals("Chrome_WidgetWin_1", StringComparison.OrdinalIgnoreCase))
            {
                score += 70;
            }

            if (title.Equals("微信", StringComparison.Ordinal) ||
                title.Equals("WeChat", StringComparison.OrdinalIgnoreCase) ||
                title.Equals("QQ", StringComparison.OrdinalIgnoreCase) ||
                title.Equals("TIM", StringComparison.OrdinalIgnoreCase) ||
                title.Equals("飞书", StringComparison.Ordinal) ||
                title.Equals("钉钉", StringComparison.Ordinal) ||
                title.Equals("腾讯会议", StringComparison.Ordinal))
            {
                score += 140;
            }
            else if (!String.IsNullOrEmpty(title))
            {
                score += 45;
            }

            if (c.Width >= 420 && c.Height >= 300) score += 50;
            else if (c.Width >= 240 && c.Height >= 200) score += 25;
            else if (!c.IsIconic && score < 180) return 0;

            score += 35;
            if (c.IsIconic) score += 20;

            return score;
        }

        public static bool ForceActivateWindow(IntPtr hwnd)
        {
            // 禁止对已隐藏到系统托盘的原生句柄硬调 ShowWindow(SW_SHOW)
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd) || !IsWindowVisible(hwnd)) return false;
            try
            {
                if (IsIconic(hwnd))
                    ShowWindow(hwnd, SW_RESTORE);

                IntPtr fg = GetForegroundWindow();
                uint fgPid;
                uint fgThread = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out fgPid) : 0;
                uint curThread = GetCurrentThreadId();
                uint targetPid;
                uint targetThread = GetWindowThreadProcessId(hwnd, out targetPid);

                bool attachedFg = false;
                bool attachedTarget = false;
                try
                {
                    if (fgThread != 0 && fgThread != curThread)
                        attachedFg = AttachThreadInput(curThread, fgThread, true);
                    if (targetThread != 0 && targetThread != curThread && targetThread != fgThread)
                        attachedTarget = AttachThreadInput(curThread, targetThread, true);

                    BringWindowToTop(hwnd);
                    SetForegroundWindow(hwnd);
                }
                finally
                {
                    if (attachedTarget) AttachThreadInput(curThread, targetThread, false);
                    if (attachedFg) AttachThreadInput(curThread, fgThread, false);
                }
                return GetForegroundWindow() == hwnd || IsWindowVisible(hwnd);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 微信 4.x（Weixin.exe）与 QQ/TIM 均支持多开登录，后台运行时重跑 .exe 会弹出新登录窗，一律返回 false；
        /// 仅保留实测单实例安全唤起的应用（如飞书、钉钉、腾讯会议）。
        /// </summary>
        public static bool AllowsSingleInstanceRelaunch(string appNameOrTitle)
        {
            if (IsWeChatPersonalName(appNameOrTitle) || IsQqPersonalName(appNameOrTitle) || IsTimName(appNameOrTitle))
                return false;

            string a = NormalizeAppTag(appNameOrTitle);
            if (a.Contains("飞书") || a.Contains("lark") ||
                a.Contains("钉钉") || a.Contains("dingtalk") ||
                a.Contains("腾讯会议") || a.Contains("wemeet"))
            {
                return true;
            }
            return false;
        }

        public static bool WaitForVisibleMainWindow(string appNameOrTitle, int timeoutMs, out IntPtr hwnd)
        {
            bool ambiguous;
            return WaitForVisibleMainWindow(appNameOrTitle, timeoutMs, out hwnd, out ambiguous);
        }

        public static bool WaitForVisibleMainWindow(string appNameOrTitle, int timeoutMs, out IntPtr hwnd, out bool isAmbiguous)
        {
            hwnd = IntPtr.Zero;
            isAmbiguous = false;
            string[] procNames = ResolveSingleInstanceProcessNames(appNameOrTitle);
            if (procNames.Length == 0) return false;
            return WaitForVisibleMainWindowByProcesses(procNames, timeoutMs, out hwnd, out isAmbiguous);
        }

        public static bool WaitForVisibleMainWindowByProcesses(string[] procNames, int timeoutMs, out IntPtr hwnd, out bool isAmbiguous)
        {
            hwnd = IntPtr.Zero;
            isAmbiguous = false;
            if (procNames == null || procNames.Length == 0) return false;
            int limit = Math.Max(200, timeoutMs);
            Stopwatch sw = Stopwatch.StartNew();
            do
            {
                List<WindowCandidate> valid;
                hwnd = FindExistingMainWindow(procNames, out isAmbiguous, out valid);
                if (isAmbiguous) return false;
                if (hwnd != IntPtr.Zero)
                    return ForceActivateWindow(hwnd);
                Thread.Sleep(120);
            }
            while (sw.ElapsedMilliseconds < limit);
            return false;
        }

        public static bool IsNativeWindowsTrayVisible()
        {
            IntPtr shellTray = FindWindow("Shell_TrayWnd", null);
            return shellTray != IntPtr.Zero && IsWindowVisible(shellTray);
        }

        public static bool HasNativeWindowsTrayHost()
        {
            return FindWindow("Shell_TrayWnd", null) != IntPtr.Zero;
        }

        internal static string[] ResolveTrayIconKeywords(string appNameOrTitle)
        {
            string raw = (appNameOrTitle ?? "").Trim();
            if (IsWeChatPersonalName(raw)) return new[] { "微信", "WeChat", "Weixin" };
            if (IsQqPersonalName(raw)) return new[] { "QQ" }; // 移除 TIM，防止误中 Time Tracker 或混用软件
            if (IsTimName(raw)) return new[] { "TIM" };
            string a = NormalizeAppTag(raw);
            if (a.Contains("企业微信") || a.Contains("wecom") || a.Contains("wxwork")) return new[] { "企业微信", "WeCom" };
            if (a.Contains("飞书") || a.Contains("lark")) return new[] { "飞书", "Lark" };
            if (a.Contains("钉钉") || a.Contains("dingtalk")) return new[] { "钉钉", "DingTalk" };
            if (a.Contains("腾讯会议") || a.Contains("wemeet")) return new[] { "腾讯会议", "WeMeet" };
            if (a == "qq音乐" || a == "qqmusic" || a == "腾讯音乐") return new[] { "QQ音乐", "QQ 音乐" };
            return String.IsNullOrEmpty(raw) ? new string[0] : new[] { raw };
        }

        private static readonly string[] TrayCompoundSuffixBlacklist = new[]
        {
            "音乐", "浏览器", "开发者工具", "输入法", "拼音", "影音", "游戏", "邮箱", "管家", "安全", "旋风",
            "devtools", "tracker", "music", "browser", "player", "input", "game", "mail", "work"
        };

        /// <summary>
        /// 托盘图标名称严格前缀边界匹配：
        /// 禁止宽松子串 Contains，防止「微信」误中「企业微信」/「微信开发者工具」、
        /// 「QQ」误中「QQ音乐」/「QQ浏览器」、「TIM」误中「Time Tracker」。
        /// </summary>
        internal static bool MatchesTrayIconName(string uiName, string[] keywords)
        {
            if (String.IsNullOrWhiteSpace(uiName) || keywords == null || keywords.Length == 0) return false;
            string name = StripInvisibleFormatChars(uiName).Trim();
            if (String.IsNullOrEmpty(name)) return false;
            for (int i = 0; i < keywords.Length; i++)
            {
                string kw = (keywords[i] ?? "").Trim();
                if (String.IsNullOrEmpty(kw)) continue;

                if (IsWeChatPersonalName(kw))
                {
                    if (name.IndexOf("企业微信", StringComparison.Ordinal) >= 0 ||
                        name.IndexOf("微信开发者工具", StringComparison.Ordinal) >= 0 ||
                        name.IndexOf("微信输入法", StringComparison.Ordinal) >= 0 ||
                        name.IndexOf("WeChat DevTools", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        name.IndexOf("WeCom", StringComparison.OrdinalIgnoreCase) >= 0)
                        continue;
                }
                else if (kw.Equals("QQ", StringComparison.OrdinalIgnoreCase))
                {
                    if (name.IndexOf("QQ音乐", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        name.IndexOf("QQ 音乐", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        name.IndexOf("QQ浏览器", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        name.IndexOf("QQ 浏览器", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        name.IndexOf("QQ影音", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        name.IndexOf("QQ游戏", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        name.IndexOf("QQ输入法", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        name.IndexOf("QQ拼音", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        name.IndexOf("QQ邮箱", StringComparison.OrdinalIgnoreCase) >= 0)
                        continue;
                }

                if (name.Equals(kw, StringComparison.OrdinalIgnoreCase))
                    return true;

                if (!name.StartsWith(kw, StringComparison.OrdinalIgnoreCase) || name.Length <= kw.Length)
                    continue;

                char next = name[kw.Length];
                if (!IsTrayBoundaryChar(next))
                    continue;

                if (next == ' ' || next == '\t')
                {
                    string tail = name.Substring(kw.Length).TrimStart(' ', '\t');
                    if (StartsWithBlockedProductSuffix(tail))
                        continue;
                }

                return true;
            }
            return false;
        }

        private static bool IsTrayBoundaryChar(char ch)
        {
            return ch == '\r' || ch == '\n' || ch == '\t' || ch == ' ' ||
                   ch == '(' || ch == '（' || ch == ':' || ch == '：' ||
                   ch == '-' || ch == '—' || ch == '·' || ch == '/' ||
                   ch == '|' || ch == ',' || ch == '，' || ch == '[' || ch == '【';
        }

        private static bool StartsWithBlockedProductSuffix(string tail)
        {
            if (String.IsNullOrEmpty(tail)) return false;
            for (int i = 0; i < TrayCompoundSuffixBlacklist.Length; i++)
            {
                string bad = TrayCompoundSuffixBlacklist[i];
                if (tail.StartsWith(bad, StringComparison.OrdinalIgnoreCase))
                {
                    if (tail.Length == bad.Length || IsTrayBoundaryChar(tail[bad.Length]) || !IsAsciiLetter(bad[0]))
                        return true;
                }
            }
            return false;
        }

        private static bool IsAsciiLetter(char c)
        {
            return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
        }

        private static string StripInvisibleFormatChars(string s)
        {
            if (String.IsNullOrEmpty(s)) return "";
            StringBuilder sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char ch = s[i];
                if (ch == '\u200E' || ch == '\u200F' || ch == '\u200B' || ch == '\uFEFF')
                    continue;
                sb.Append(ch);
            }
            return sb.ToString();
        }

    }
}
