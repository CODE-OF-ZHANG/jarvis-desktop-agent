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
    public static partial class WindowActivator
    {
        internal sealed class TrayButtonSnapshot
        {
            public string Name { get; set; }
            public string AutomationId { get; set; }
            public string ClassName { get; set; }
            public bool IsEnabled { get; set; }
            public bool CanInvoke { get; set; }
            public bool IsTrayIconButton { get; set; }
        }

        internal enum TrayButtonSelectionOutcome
        {
            None = 0,
            MatchedSingle = 1,
            AmbiguousMultiple = 2
        }

        internal static TrayButtonSelectionOutcome SelectTrayTargetFromButtons(
            IList<TrayButtonSnapshot> buttons,
            string[] keywords,
            bool isOverflowPanel,
            out int matchedIndex,
            out int chevronIndex)
        {
            matchedIndex = -1;
            chevronIndex = -1;
            if (buttons == null || buttons.Count == 0) return TrayButtonSelectionOutcome.None;

            List<int> matched = new List<int>();
            for (int i = 0; i < buttons.Count; i++)
            {
                TrayButtonSnapshot b = buttons[i];
                if (b == null || !b.IsEnabled) continue;

                string name = b.Name ?? "";
                string aid = b.AutomationId ?? "";
                string cls = b.ClassName ?? "";

                if (IsTrayOverflowChevron(name, aid, cls))
                {
                    if (!isOverflowPanel && chevronIndex < 0 && b.CanInvoke)
                        chevronIndex = i;
                    continue;
                }

                if (!isOverflowPanel && !b.IsTrayIconButton)
                    continue;

                if (MatchesTrayIconName(name, keywords))
                {
                    matched.Add(i);
                }
            }

            if (matched.Count > 1) return TrayButtonSelectionOutcome.AmbiguousMultiple;
            if (matched.Count == 1)
            {
                matchedIndex = matched[0];
                return TrayButtonSelectionOutcome.MatchedSingle;
            }
            return TrayButtonSelectionOutcome.None;
        }

        /// <summary>
        /// 无副作用探测指定全局热键是否已被外部进程注册（RegisterHotKey 返回 1409 表示已注册；若成功注册则立即注销并返回 false）。
        /// 自动排除助手自身注册的热键，避免自触发。
        /// </summary>
        public static bool IsGlobalHotkeyRegisteredExternally(string hotkeySpec, IEnumerable<string> assistantOwnHotkeys)
        {
            if (String.IsNullOrWhiteSpace(hotkeySpec)) return false;
            uint mods, vk;
            if (!GlobalHotkeyMonitor.ParseHotkey(hotkeySpec, out mods, out vk) || vk == 0)
                return false;
            uint coreMods = mods & ~MOD_NOREPEAT;
            if (coreMods == 0) return false;

            if (IsSameHotkeyAsAny(coreMods, vk, assistantOwnHotkeys))
                return false;

            const int probeId = 0x7F1A;
            bool registered = RegisterHotKey(IntPtr.Zero, probeId, coreMods, vk);
            if (registered)
            {
                try { UnregisterHotKey(IntPtr.Zero, probeId); } catch { }
                return false;
            }
            int err = Marshal.GetLastWin32Error();
            return err == ERROR_HOTKEY_ALREADY_REGISTERED;
        }

        internal static bool IsSameHotkeyAsAny(uint coreMods, uint vk, IEnumerable<string> ownHotkeys)
        {
            if (ownHotkeys == null) return false;
            foreach (string spec in ownHotkeys)
            {
                if (String.IsNullOrWhiteSpace(spec)) continue;
                uint om, ovk;
                if (GlobalHotkeyMonitor.ParseHotkey(spec, out om, out ovk) &&
                    (om & ~MOD_NOREPEAT) == coreMods && ovk == vk)
                {
                    return true;
                }
            }
            return false;
        }

        private static void WaitModifiersReleased(int maxWaitMs)
        {
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < maxWaitMs)
            {
                bool anyDown = (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0 ||
                               (GetAsyncKeyState(VK_MENU) & 0x8000) != 0 ||
                               (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0 ||
                               (GetAsyncKeyState(VK_LWIN) & 0x8000) != 0;
                if (!anyDown) return;
                Thread.Sleep(25);
            }
        }

        internal static void SendGlobalHotkeyChord(uint coreMods, uint vk)
        {
            // 等待用户刚按完 Ctrl+Alt+Space / Ctrl+Alt+J 等快捷键松手，避免修饰键粘连导致微信 Ctrl+Alt+W 失灵
            WaitModifiersReleased(250);

            List<ushort> modKeys = new List<ushort>(4);
            if ((coreMods & MOD_CONTROL) != 0) modKeys.Add(VK_CONTROL);
            if ((coreMods & MOD_ALT) != 0) modKeys.Add(VK_MENU);
            if ((coreMods & MOD_SHIFT) != 0) modKeys.Add(VK_SHIFT);
            if ((coreMods & MOD_WIN) != 0) modKeys.Add(VK_LWIN);

            List<ushort> pressedMods = new List<ushort>(4);
            try
            {
                for (int i = 0; i < modKeys.Count; i++)
                {
                    SendKeyEvent(modKeys[i], false);
                    pressedMods.Add(modKeys[i]);
                }
                Thread.Sleep(20);
                SendKeyEvent((ushort)vk, false);
                Thread.Sleep(45);
                SendKeyEvent((ushort)vk, true);
                Thread.Sleep(15);
            }
            finally
            {
                for (int i = pressedMods.Count - 1; i >= 0; i--)
                {
                    try { SendKeyEvent(pressedMods[i], true); } catch { }
                }
            }
        }

        private static void SendKeyEvent(ushort vk, bool keyUp)
        {
            INPUT[] inp = new INPUT[1];
            inp[0].type = INPUT_KEYBOARD;
            inp[0].U.ki.wVk = vk;
            inp[0].U.ki.dwFlags = keyUp ? KEYEVENTF_KEYUP : 0;
            SendInput(1, inp, Marshal.SizeOf(typeof(INPUT)));
        }

        /// <summary>
        /// 方案 A 第 2 级：核验外部已注册全局热键后触发并校验目标进程弹出唯一可见主窗。
        /// 支持注入探测/发送/等待委托以便 0 按键单元测试。
        /// </summary>
        public static bool TryActivateViaGlobalHotkey(
            string appNameOrTitle,
            string[] processNames,
            string hotkeySpec,
            IEnumerable<string> assistantOwnHotkeys,
            out IntPtr hwnd,
            out bool isAmbiguous,
            Func<string, bool> probeOverride = null,
            Action<uint, uint> sendOverride = null,
            Func<string[], int, Tuple<bool, IntPtr, bool>> waitOverride = null)
        {
            hwnd = IntPtr.Zero;
            isAmbiguous = false;
            if (String.IsNullOrWhiteSpace(hotkeySpec)) return false;

            uint mods, vk;
            if (!GlobalHotkeyMonitor.ParseHotkey(hotkeySpec, out mods, out vk) || vk == 0)
                return false;
            uint coreMods = mods & ~MOD_NOREPEAT;
            if (coreMods == 0) return false;
            if (IsSameHotkeyAsAny(coreMods, vk, assistantOwnHotkeys))
                return false;

            bool isRegistered = probeOverride != null
                ? probeOverride(hotkeySpec)
                : IsGlobalHotkeyRegisteredExternally(hotkeySpec, assistantOwnHotkeys);
            if (!isRegistered) return false;

            if (sendOverride != null) sendOverride(coreMods, vk);
            else SendGlobalHotkeyChord(coreMods, vk);

            string[] procs = (processNames != null && processNames.Length > 0)
                ? processNames
                : ResolveSingleInstanceProcessNames(appNameOrTitle);
            if (waitOverride != null)
            {
                Tuple<bool, IntPtr, bool> r = waitOverride(procs, 2000);
                if (r != null)
                {
                    hwnd = r.Item2;
                    isAmbiguous = r.Item3;
                    return r.Item1;
                }
                return false;
            }
            return WaitForVisibleMainWindowByProcesses(procs, 2000, out hwnd, out isAmbiguous);
        }

        /// <summary>
        /// 方案 A 第 3 级：通过 Windows 原生 Explorer 系统托盘 UIA 严格边界匹配点击托盘图标
        /// （兼容 Windows 11 原生任务栏被 Lume 隐藏时的 DesktopWindowContentBridge 子桥接窗口，以及常驻区 + 溢出区），
        /// 多账号托盘图标歧义时中止不盲选，点击后校验目标进程弹出唯一可见主窗；全程 0 触碰 Lume。
        /// </summary>
        public static bool TryActivateFromNativeWindowsTray(string appNameOrTitle, out IntPtr hwnd)
        {
            bool ambiguous;
            return TryActivateFromNativeWindowsTray(appNameOrTitle, null, out hwnd, out ambiguous);
        }

        public static bool TryActivateFromNativeWindowsTray(string appNameOrTitle, string[] expectedProcNames, out IntPtr hwnd, out bool isAmbiguous)
        {
            string diag;
            return TryActivateFromNativeWindowsTray(appNameOrTitle, expectedProcNames, out hwnd, out isAmbiguous, out diag);
        }

        internal static bool TryActivateFromNativeWindowsTray(string appNameOrTitle, string[] expectedProcNames, out IntPtr hwnd, out bool isAmbiguous, out string diagnosticStage)
        {
            hwnd = IntPtr.Zero;
            isAmbiguous = false;
            diagnosticStage = "";
            IntPtr shellTray = FindExplorerTrayWindow();
            if (shellTray == IntPtr.Zero)
            {
                diagnosticStage = "未找到 Explorer 任务栏宿主";
                return false;
            }

            uint trayPid;
            GetWindowThreadProcessId(shellTray, out trayPid);
            if (trayPid == 0)
            {
                diagnosticStage = "任务栏进程标识无效";
                return false;
            }

            string[] keywords = ResolveTrayIconKeywords(appNameOrTitle);
            if (keywords.Length == 0) return false;
            string[] procNames = (expectedProcNames != null && expectedProcNames.Length > 0)
                ? expectedProcNames
                : ResolveSingleInstanceProcessNames(appNameOrTitle);

            try
            {
                // 1. 优先扫描常驻通知区（Win11 隐藏任务栏时经由 DesktopWindowContentBridge 仍可读取）
                List<AutomationElement> mainButtons = CollectTrayButtonsFromHost(shellTray, trayPid);
                List<TrayButtonSnapshot> mainSnaps = BuildTrayButtonSnapshots(mainButtons, false);

                int matchedIdx, chevronIdx;
                TrayButtonSelectionOutcome mainSel = SelectTrayTargetFromButtons(
                    mainSnaps, keywords, false, out matchedIdx, out chevronIdx);
                if (mainSel == TrayButtonSelectionOutcome.AmbiguousMultiple)
                {
                    isAmbiguous = true;
                    diagnosticStage = "常驻通知区存在多个同名账号图标";
                    return false;
                }
                if (mainSel == TrayButtonSelectionOutcome.MatchedSingle && matchedIdx >= 0)
                {
                    bool canClickVisibleBar = IsWindowVisible(shellTray);
                    if (TryActivateTrayButtonElement(
                        mainButtons[matchedIdx], procNames, shellTray, trayPid, canClickVisibleBar, out hwnd, out isAmbiguous))
                        return true;
                    diagnosticStage = isAmbiguous ? "唤起后检测到多个主窗口" : "已触发常驻托盘图标但等待主窗超时";
                    return false;
                }

                // 2. 若托盘溢出窗已可见则直接扫描；否则通过 UIA 触发「显示隐藏的图标」展开原生溢出窗
                AutomationElement chevron = (chevronIdx >= 0 && chevronIdx < mainButtons.Count)
                    ? mainButtons[chevronIdx]
                    : null;
                IntPtr overflowHwnd = FindVisibleOverflowWindow(trayPid);
                bool openedByUs = false;

                if (overflowHwnd == IntPtr.Zero)
                {
                    if (chevron == null)
                    {
                        diagnosticStage = "未在任务栏桥接层找到溢出展开按钮";
                        return false;
                    }
                    if (!TryInvokeElement(chevron))
                    {
                        diagnosticStage = "触发溢出托盘展开按钮失败";
                        return false;
                    }
                    openedByUs = true;

                    Stopwatch sw = Stopwatch.StartNew();
                    while (sw.ElapsedMilliseconds < 1800)
                    {
                        overflowHwnd = FindVisibleOverflowWindow(trayPid);
                        if (overflowHwnd != IntPtr.Zero) break;
                        Thread.Sleep(40);
                    }
                    if (overflowHwnd == IntPtr.Zero)
                    {
                        diagnosticStage = "展开溢出托盘后未检测到可见面板";
                        return false;
                    }
                }

                // Win11 XAML 溢出窗刚弹出时 UIA 按钮树及其 Name 提示可能延迟就绪；
                // 命中即立即退出，未命中且已加载出带名称按钮时最多宽限 400ms 防偶发漏检。
                List<AutomationElement> overflowButtons = new List<AutomationElement>();
                int ovMatchedIdx = -1, ovChevronIdx = -1;
                TrayButtonSelectionOutcome ovSel = TrayButtonSelectionOutcome.None;
                Stopwatch loadSw = Stopwatch.StartNew();
                long firstNamedMs = -1;

                while (loadSw.ElapsedMilliseconds < 1200)
                {
                    overflowButtons = CollectTrayButtonsFromHost(overflowHwnd, trayPid);
                    if (overflowButtons.Count > 0)
                    {
                        List<TrayButtonSnapshot> overflowSnaps = BuildTrayButtonSnapshots(overflowButtons, true);
                        ovSel = SelectTrayTargetFromButtons(overflowSnaps, keywords, true, out ovMatchedIdx, out ovChevronIdx);
                        if (ovSel != TrayButtonSelectionOutcome.None) break;

                        bool anyNamed = false;
                        for (int i = 0; i < overflowSnaps.Count; i++)
                        {
                            if (overflowSnaps[i] != null && !String.IsNullOrWhiteSpace(overflowSnaps[i].Name))
                            {
                                anyNamed = true;
                                break;
                            }
                        }
                        if (anyNamed)
                        {
                            if (firstNamedMs < 0) firstNamedMs = loadSw.ElapsedMilliseconds;
                            else if (loadSw.ElapsedMilliseconds - firstNamedMs >= 400) break;
                        }
                    }
                    Thread.Sleep(60);
                }

                if (ovSel == TrayButtonSelectionOutcome.AmbiguousMultiple)
                {
                    if (openedByUs && chevron != null && FindVisibleOverflowWindow(trayPid) != IntPtr.Zero)
                        TryInvokeElement(chevron);
                    isAmbiguous = true;
                    diagnosticStage = "溢出托盘存在多个同名账号图标";
                    return false;
                }

                if (ovSel == TrayButtonSelectionOutcome.MatchedSingle && ovMatchedIdx >= 0)
                {
                    bool ok = TryActivateTrayButtonElement(
                        overflowButtons[ovMatchedIdx], procNames, overflowHwnd, trayPid, true, out hwnd, out isAmbiguous);
                    if (ok) return true;
                    diagnosticStage = isAmbiguous ? "唤起后检测到多个主窗口" : "已触发溢出托盘图标但等待主窗超时";
                    if (openedByUs && chevron != null && FindVisibleOverflowWindow(trayPid) != IntPtr.Zero)
                        TryInvokeElement(chevron);
                    return false;
                }

                diagnosticStage = overflowButtons.Count == 0
                    ? "溢出托盘按钮树为空"
                    : "溢出托盘未找到匹配图标";

                // 未在溢出区找到目标，收回我们本次展开的溢出浮层避免残留
                if (openedByUs && chevron != null && FindVisibleOverflowWindow(trayPid) != IntPtr.Zero)
                    TryInvokeElement(chevron);
            }
            catch
            {
                diagnosticStage = "托盘 UIA 读取异常";
            }
            return false;
        }

        private static IntPtr FindExplorerTrayWindow()
        {
            IntPtr shellWnd = GetShellWindow();
            uint shellPid = 0;
            if (shellWnd != IntPtr.Zero)
                GetWindowThreadProcessId(shellWnd, out shellPid);

            IntPtr tray = IntPtr.Zero;
            while ((tray = FindWindowEx(IntPtr.Zero, tray, "Shell_TrayWnd", null)) != IntPtr.Zero)
            {
                if (shellPid == 0) return tray;
                uint pid;
                GetWindowThreadProcessId(tray, out pid);
                if (pid == shellPid) return tray;
            }
            return FindWindow("Shell_TrayWnd", null);
        }

        internal static List<IntPtr> EnumerateTrayUiaHostHandles(IntPtr rootHwnd, uint expectedPid)
        {
            List<IntPtr> hosts = new List<IntPtr>();
            if (rootHwnd == IntPtr.Zero) return hosts;

            IntPtr bridge = IntPtr.Zero;
            while (hosts.Count < 4)
            {
                bridge = FindWindowEx(rootHwnd, bridge, "Windows.UI.Composition.DesktopWindowContentBridge", null);
                if (bridge == IntPtr.Zero) break;
                uint bPid;
                GetWindowThreadProcessId(bridge, out bPid);
                if (expectedPid == 0 || bPid == expectedPid)
                    hosts.Add(bridge);
            }
            hosts.Add(rootHwnd);
            return hosts;
        }

        private static List<AutomationElement> CollectTrayButtonsFromHost(IntPtr rootHwnd, uint expectedPid)
        {
            List<AutomationElement> collected = new List<AutomationElement>();
            List<IntPtr> hosts = EnumerateTrayUiaHostHandles(rootHwnd, expectedPid);
            for (int hi = 0; hi < hosts.Count; hi++)
            {
                IntPtr host = hosts[hi];
                // 当 XAML 桥接子窗已成功枚举到按钮时，不再重复扫描根句柄避免重复计数
                if (host == rootHwnd && collected.Count > 0) break;
                try
                {
                    AutomationElement elRoot = AutomationElement.FromHandle(host);
                    if (elRoot == null) continue;
                    AutomationElementCollection btns = elRoot.FindAll(
                        TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
                    if (btns == null || btns.Count == 0) continue;

                    for (int i = 0; i < btns.Count && collected.Count < 128; i++)
                    {
                        AutomationElement btn = btns[i];
                        if (btn == null) continue;
                        if (expectedPid != 0)
                        {
                            try
                            {
                                if ((uint)btn.Current.ProcessId != expectedPid) continue;
                            }
                            catch { continue; }
                        }
                        if (!ContainsSameAutomationElement(collected, btn))
                            collected.Add(btn);
                    }
                }
                catch
                {
                }
            }
            return collected;
        }

        private static bool ContainsSameAutomationElement(List<AutomationElement> list, AutomationElement item)
        {
            for (int i = 0; i < list.Count; i++)
            {
                try
                {
                    if (Automation.Compare(list[i], item)) return true;
                }
                catch { }
            }
            return false;
        }

        private static List<TrayButtonSnapshot> BuildTrayButtonSnapshots(List<AutomationElement> buttons, bool isOverflowPanel)
        {
            List<TrayButtonSnapshot> snaps = new List<TrayButtonSnapshot>(buttons.Count);
            for (int i = 0; i < buttons.Count; i++)
            {
                AutomationElement btn = buttons[i];
                string name, aid, cls;
                bool enabled;
                if (!TryReadElementInfo(btn, out name, out aid, out cls, out enabled))
                {
                    snaps.Add(null);
                    continue;
                }
                snaps.Add(new TrayButtonSnapshot
                {
                    Name = name,
                    AutomationId = aid,
                    ClassName = cls,
                    IsEnabled = enabled,
                    CanInvoke = CanInvokeOrToggle(btn),
                    IsTrayIconButton = isOverflowPanel || IsSystemTrayIconButton(btn, aid, cls)
                });
            }
            return snaps;
        }

        private static bool TryActivateTrayButtonElement(
            AutomationElement btn,
            string[] procNames,
            IntPtr containerHwnd,
            uint trayPid,
            bool allowVisibleRectClickFallback,
            out IntPtr hwnd,
            out bool isAmbiguous)
        {
            hwnd = IntPtr.Zero;
            isAmbiguous = false;
            if (btn == null) return false;

            // 优先无鼠标侵入的 UIA InvokePattern
            if (TryInvokeElement(btn))
            {
                if (WaitForVisibleMainWindowByProcesses(procNames, 2000, out hwnd, out isAmbiguous))
                    return true;
                if (isAmbiguous) return false;
            }

            // 兜底：若目标托盘图标未响应 UIA Invoke（例如仅监听真实鼠标单击/双击的托盘宿主），
            // 仅当其所在原生托盘容器当前确实可见且坐标严格落在该容器内时，执行点击并立刻归回鼠标。
            if (!allowVisibleRectClickFallback) return false;

            int clickX, clickY;
            if (!TryGetVerifiedVisibleButtonCenter(btn, containerHwnd, trayPid, out clickX, out clickY))
                return false;

            LumeTrayIconMatcher.ClickAndRestoreCursor(clickX, clickY);
            if (WaitForVisibleMainWindowByProcesses(procNames, 2000, out hwnd, out isAmbiguous))
                return true;
            if (isAmbiguous) return false;

            // 若单击后溢出窗仍可见且目标仍在该位置（典型需双击唤起的托盘客户端），再补一次双击并归位鼠标
            if (TryGetVerifiedVisibleButtonCenter(btn, containerHwnd, trayPid, out clickX, out clickY))
            {
                LumeTrayIconMatcher.DoubleClickAndRestoreCursor(clickX, clickY);
                if (WaitForVisibleMainWindowByProcesses(procNames, 2000, out hwnd, out isAmbiguous))
                    return true;
            }

            return false;
        }

        private static bool TryGetVerifiedVisibleButtonCenter(
            AutomationElement btn,
            IntPtr containerHwnd,
            uint expectedPid,
            out int centerX,
            out int centerY)
        {
            centerX = 0;
            centerY = 0;
            if (btn == null || !IsVisibleTrayPanelWindow(containerHwnd, expectedPid)) return false;

            RECT cr;
            if (!GetWindowRect(containerHwnd, out cr)) return false;

            try
            {
                System.Windows.Rect br = btn.Current.BoundingRectangle;
                if (br.IsEmpty || Double.IsNaN(br.Left) || Double.IsNaN(br.Top) || br.Width < 8 || br.Height < 8)
                    return false;
                int cx = (int)Math.Round(br.Left + br.Width / 2.0);
                int cy = (int)Math.Round(br.Top + br.Height / 2.0);
                if (cx <= cr.Left || cx >= cr.Right || cy <= cr.Top || cy >= cr.Bottom)
                    return false;
                centerX = cx;
                centerY = cy;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsVisibleTrayPanelWindow(IntPtr panel, uint expectedPid)
        {
            if (panel == IntPtr.Zero || !IsWindowVisible(panel) || IsIconic(panel)) return false;
            if (expectedPid != 0)
            {
                uint pid;
                GetWindowThreadProcessId(panel, out pid);
                if (pid != expectedPid) return false;
            }
            int cloaked = 0;
            try
            {
                if (DwmGetWindowAttribute(panel, DWMWA_CLOAKED, out cloaked, sizeof(int)) == 0 && cloaked != 0)
                    return false;
            }
            catch { }

            int exStyle = GetWindowLong(panel, GWL_EXSTYLE);
            if ((exStyle & WS_EX_LAYERED) != 0)
            {
                uint key, flags;
                byte alpha;
                if (GetLayeredWindowAttributes(panel, out key, out alpha, out flags) &&
                    (flags & LWA_ALPHA) != 0 && alpha == 0)
                {
                    return false;
                }
            }

            RECT wr;
            return GetWindowRect(panel, out wr) && (wr.Right - wr.Left) > 8 && (wr.Bottom - wr.Top) > 8;
        }

        private static IntPtr FindVisibleOverflowWindow(uint expectedPid)
        {
            string[] classes = new[] { "TopLevelWindowForOverflowXamlIsland", "NotifyIconOverflowWindow" };
            for (int i = 0; i < classes.Length; i++)
            {
                IntPtr panel = IntPtr.Zero;
                while ((panel = FindWindowEx(IntPtr.Zero, panel, classes[i], null)) != IntPtr.Zero)
                {
                    if (IsVisibleTrayPanelWindow(panel, expectedPid))
                        return panel;
                }
            }
            return IntPtr.Zero;
        }

        private static bool TryReadElementInfo(AutomationElement el, out string name, out string aid, out string cls, out bool enabled)
        {
            name = "";
            aid = "";
            cls = "";
            enabled = false;
            try
            {
                name = el.Current.Name ?? "";
                aid = el.Current.AutomationId ?? "";
                cls = el.Current.ClassName ?? "";
                enabled = el.Current.IsEnabled;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool CanInvokeOrToggle(AutomationElement el)
        {
            if (el == null) return false;
            try
            {
                object pat;
                return el.TryGetCurrentPattern(InvokePattern.Pattern, out pat) ||
                       el.TryGetCurrentPattern(TogglePattern.Pattern, out pat);
            }
            catch
            {
                return false;
            }
        }

        internal static bool IsTrayOverflowChevron(string name, string aid, string cls)
        {
            string cleanAid = (aid ?? "").Trim();
            string cleanCls = (cls ?? "").Trim();
            string cleanName = StripInvisibleFormatChars(name ?? "").Trim();

            if (cleanAid.Equals("NotifyIconChevron", StringComparison.OrdinalIgnoreCase) ||
                cleanAid.Equals("SystemTrayChevron", StringComparison.OrdinalIgnoreCase) ||
                cleanAid.Equals("OverflowChevron", StringComparison.OrdinalIgnoreCase) ||
                cleanAid.Equals("HiddenIconsButton", StringComparison.OrdinalIgnoreCase) ||
                cleanAid.Equals("ChevronButton", StringComparison.OrdinalIgnoreCase) ||
                cleanCls.Equals("SystemTray.ChevronIconView", StringComparison.OrdinalIgnoreCase))
                return true;

            return cleanName.IndexOf("显示隐藏的图标", StringComparison.Ordinal) >= 0 ||
                   cleanName.IndexOf("显示隐藏图标", StringComparison.Ordinal) >= 0 ||
                   cleanName.IndexOf("隐藏隐藏的图标", StringComparison.Ordinal) >= 0 ||
                   cleanName.IndexOf("隐藏图标菜单", StringComparison.Ordinal) >= 0 ||
                   cleanName.IndexOf("收起隐藏的图标", StringComparison.Ordinal) >= 0 ||
                   cleanName.IndexOf("Show hidden icons", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   cleanName.IndexOf("Hide hidden icons", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   cleanName.IndexOf("Hidden icon", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   cleanName.IndexOf("通知V形", StringComparison.Ordinal) >= 0 ||
                   cleanName.IndexOf("Notification Chevron", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsSystemTrayIconButton(AutomationElement btn, string aid, string cls)
        {
            if (aid.StartsWith("Appid:", StringComparison.OrdinalIgnoreCase) ||
                aid.StartsWith("StartButton", StringComparison.OrdinalIgnoreCase) ||
                aid.StartsWith("SearchButton", StringComparison.OrdinalIgnoreCase) ||
                aid.StartsWith("TaskViewButton", StringComparison.OrdinalIgnoreCase))
                return false;
            if (aid.Equals("NotifyItemIcon", StringComparison.OrdinalIgnoreCase) ||
                aid.StartsWith("SystemTrayIcon", StringComparison.OrdinalIgnoreCase) ||
                cls.Equals("SystemTray.NormalButton", StringComparison.OrdinalIgnoreCase) ||
                cls.Equals("SystemTray.IconView", StringComparison.OrdinalIgnoreCase))
                return true;
            try
            {
                AutomationElement cur = TreeWalker.ControlViewWalker.GetParent(btn);
                for (int depth = 0; cur != null && depth < 4; depth++)
                {
                    string pCls = cur.Current.ClassName ?? "";
                    if (pCls.Equals("TrayNotifyWnd", StringComparison.OrdinalIgnoreCase) ||
                        pCls.Equals("ToolbarWindow32", StringComparison.OrdinalIgnoreCase))
                        return true;
                    cur = TreeWalker.ControlViewWalker.GetParent(cur);
                }
            }
            catch
            {
            }
            return false;
        }

        private static bool TryInvokeElement(AutomationElement el)
        {
            if (el == null) return false;
            try
            {
                object pat;
                if (el.TryGetCurrentPattern(InvokePattern.Pattern, out pat))
                {
                    ((InvokePattern)pat).Invoke();
                    return true;
                }
                if (el.TryGetCurrentPattern(TogglePattern.Pattern, out pat))
                {
                    ((TogglePattern)pat).Toggle();
                    return true;
                }
            }
            catch
            {
            }
            return false;
        }

        public static bool TryActivateExistingApp(string appNameOrTitle, out IntPtr hwnd, out bool processAlreadyRunning)
        {
            bool ambiguous;
            return TryActivateExistingApp(appNameOrTitle, out hwnd, out processAlreadyRunning, out ambiguous);
        }

        public static bool TryActivateExistingApp(string appNameOrTitle, out IntPtr hwnd, out bool processAlreadyRunning, out bool isAmbiguous)
        {
            hwnd = IntPtr.Zero;
            processAlreadyRunning = false;
            isAmbiguous = false;
            string[] procNames = ResolveSingleInstanceProcessNames(appNameOrTitle);
            if (procNames.Length == 0) return false;

            processAlreadyRunning = IsAnyProcessRunning(procNames);
            if (!processAlreadyRunning) return false;

            List<WindowCandidate> valid;
            hwnd = FindExistingMainWindow(procNames, out isAmbiguous, out valid);
            if (isAmbiguous) return false;
            if (hwnd != IntPtr.Zero)
            {
                return ForceActivateWindow(hwnd);
            }
            return false;
        }

        /// <summary>
        /// 方案 A 四级联动总入口：
        /// 1. 唯一可见/最小化主窗恢复置前（多主窗/多账号直接停止并回报歧义）
        /// 2. 官方全局热键（先探测已注册再触发并校验主窗）
        /// 3. Windows 原生任务栏可见时的 UIA 严格边界匹配（含对飞书/钉钉/腾讯会议的安全单实例重跑）
        /// 4. 原生任务栏被 Lume 隐藏且 allowLumeTrayFallback=true 时，动态 Lume 通知区本地图标匹配点击并归位鼠标
        /// </summary>
        public static AppActivationResult TryActivateRunningAppPlanA(
            string appNameOrTitle,
            string resolvedExePath,
            ProcessStartInfo relaunchPsi,
            string configuredHotkey,
            IEnumerable<string> assistantOwnHotkeys,
            LumeDataReader lumeReader,
            bool allowLumeTrayFallback)
        {
            AppActivationResult result = new AppActivationResult();
            string[] singleProcNames = ResolveSingleInstanceProcessNames(appNameOrTitle);
            bool isKnownTraySingleApp = singleProcNames.Length > 0;
            string[] procNames = singleProcNames;
            if (procNames.Length == 0 && !String.IsNullOrWhiteSpace(resolvedExePath))
            {
                string exeNoExt = Path.GetFileNameWithoutExtension(resolvedExePath);
                if (!String.IsNullOrWhiteSpace(exeNoExt)) procNames = new[] { exeNoExt };
            }
            if (procNames.Length == 0)
            {
                result.Outcome = AppActivationOutcome.NotRunning;
                return result;
            }

            result.ProcessAlreadyRunning = IsAnyProcessRunning(procNames);
            if (!result.ProcessAlreadyRunning)
            {
                result.Outcome = AppActivationOutcome.NotRunning;
                return result;
            }

            // 第 1 级：唯一可见或最小化主窗
            bool ambiguous;
            List<WindowCandidate> valid;
            IntPtr hwnd = FindExistingMainWindow(procNames, out ambiguous, out valid);
            if (ambiguous)
            {
                // 已知托盘/多账号应用（微信/QQ/飞书/钉钉等）或显式配置热键的应用遇到多主窗时，必须停下提示选择，绝不盲选；
                // 普通多文档软件（如记事本/浏览器）在已有多个窗口且未配置唤起热键时，允许外层正常启动新实例。
                if (isKnownTraySingleApp || !String.IsNullOrWhiteSpace(configuredHotkey))
                {
                    result.Outcome = AppActivationOutcome.AmbiguousMultipleWindows;
                    result.CandidateCount = valid.Count;
                    return result;
                }
                result.Outcome = AppActivationOutcome.NotRunning;
                return result;
            }
            if (hwnd != IntPtr.Zero && ForceActivateWindow(hwnd))
            {
                result.Outcome = AppActivationOutcome.ActivatedVisibleWindow;
                result.Hwnd = hwnd;
                return result;
            }

            // 第 2 级：官方全局热键（100% 脱离桌面与 Lume 布局变化）
            if (!String.IsNullOrWhiteSpace(configuredHotkey))
            {
                if (TryActivateViaGlobalHotkey(appNameOrTitle, procNames, configuredHotkey, assistantOwnHotkeys, out hwnd, out ambiguous))
                {
                    result.Outcome = AppActivationOutcome.ActivatedViaHotkey;
                    result.Hwnd = hwnd;
                    result.Detail = configuredHotkey;
                    return result;
                }
                if (ambiguous)
                {
                    result.Outcome = AppActivationOutcome.AmbiguousMultipleWindows;
                    return result;
                }
            }

            // 仅对实测单实例安全的应用（飞书/钉钉/腾讯会议，严禁微信 4.x 与 QQ/TIM）允许单实例重跑
            if (AllowsSingleInstanceRelaunch(appNameOrTitle) && relaunchPsi != null)
            {
                try
                {
                    Process.Start(relaunchPsi);
                    if (WaitForVisibleMainWindowByProcesses(procNames, 1800, out hwnd, out ambiguous))
                    {
                        result.Outcome = AppActivationOutcome.ActivatedViaSingleInstanceRelaunch;
                        result.Hwnd = hwnd;
                        return result;
                    }
                    if (ambiguous)
                    {
                        result.Outcome = AppActivationOutcome.AmbiguousMultipleWindows;
                        return result;
                    }
                }
                catch { }
            }

            // 第 3 级：Windows 原生系统托盘 UIA 严格边界匹配
            // （同时支持原生任务栏可见场景与 Lume 隐藏 Win11 任务栏后的 DesktopWindowContentBridge 溢出托盘，全程 0 触碰 Lume）
            string trayDiag = "";
            if (HasNativeWindowsTrayHost())
            {
                if (TryActivateFromNativeWindowsTray(appNameOrTitle, procNames, out hwnd, out ambiguous, out trayDiag))
                {
                    result.Outcome = AppActivationOutcome.ActivatedViaNativeTray;
                    result.Hwnd = hwnd;
                    return result;
                }
                if (ambiguous)
                {
                    result.Outcome = AppActivationOutcome.AmbiguousMultipleWindows;
                    return result;
                }
            }

            // 第 4 级：仅当原生任务栏隐藏、第 3 级未命中且为用户主动「打开 <白名单应用>」时，兜底动态 Lume 通知区本地图标匹配
            if (allowLumeTrayFallback && !IsNativeWindowsTrayVisible())
            {
                if (LumeTrayIconMatcher.TryActivateFromLumeTray(appNameOrTitle, resolvedExePath, lumeReader, out hwnd))
                {
                    result.Outcome = AppActivationOutcome.ActivatedViaLumeTray;
                    result.Hwnd = hwnd;
                    return result;
                }
            }

            result.Outcome = AppActivationOutcome.HiddenInTrayUnresolved;
            result.Detail = trayDiag;
            return result;
        }
    }
}
