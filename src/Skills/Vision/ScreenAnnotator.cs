using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace DesktopAssistant
{
    public sealed class AnnotatorThemePalette
    {
        public string ThemeId { get; set; }
        public Color Accent { get; set; }
        public Color AccentSecondary { get; set; }
        public Color CardBgTop { get; set; }
        public Color CardBgBottom { get; set; }
        public Color CardBorder { get; set; }
        public Color TextPrimary { get; set; }
        public Color TextMuted { get; set; }
        public Color BadgeBg { get; set; }
        public Color ShadowColor { get; set; }

        public static AnnotatorThemePalette FromThemeId(string themeId)
        {
            string id = (themeId ?? "crimson-obsidian").Trim().ToLowerInvariant();
            switch (id)
            {
                case "obsidian-mint":
                    return Make(id, "#9AE7D0", "#5CE1E6", "#F011161A", "#F60A0E11", "#669AE7D0", "#F3F7F6", "#A4B4B7", "#2B9AE7D0", "#000000");
                case "cyber-cyan":
                    return Make(id, "#5CE1E6", "#5B9BFF", "#F00C141F", "#F6060B12", "#665CE1E6", "#EFF7FB", "#98B0C2", "#2B5CE1E6", "#020814");
                case "amber-cockpit":
                    return Make(id, "#FFB86C", "#FF8E53", "#F0191512", "#F60F0C0A", "#66FFB86C", "#F8F3EC", "#B8A898", "#2BFFB86C", "#090604");
                case "violet-nebula":
                    return Make(id, "#C29BFF", "#6CE5E8", "#F0161221", "#F60B0914", "#66C29BFF", "#F4F0FA", "#B0A4C4", "#2BC29BFF", "#05030C");
                case "frosted-graphite":
                    return Make(id, "#E2ECF0", "#9AE7D0", "#F023272C", "#F6171A1D", "#66E6EEF2", "#F4F7F9", "#A6B0B8", "#2AE2ECF0", "#000000");
                case "glacier-light":
                    return Make(id, "#0F8C72", "#0D7EA4", "#F4F6F9F8", "#F8E9F0EE", "#660F8C72", "#142123", "#4E6366", "#220F8C72", "#102220");
                case "crimson-obsidian":
                default:
                    return Make("crimson-obsidian", "#E24B5E", "#E6EDF2", "#F2140D10", "#F80A0608", "#7AE24B5E", "#F5EFF1", "#C2B0B7", "#30E24B5E", "#060204");
            }
        }

        private static AnnotatorThemePalette Make(
            string id,
            string accent,
            string secondary,
            string bgTop,
            string bgBottom,
            string border,
            string textPrimary,
            string textMuted,
            string badgeBg,
            string shadow)
        {
            return new AnnotatorThemePalette
            {
                ThemeId = id,
                Accent = ParseColor(accent),
                AccentSecondary = ParseColor(secondary),
                CardBgTop = ParseColor(bgTop),
                CardBgBottom = ParseColor(bgBottom),
                CardBorder = ParseColor(border),
                TextPrimary = ParseColor(textPrimary),
                TextMuted = ParseColor(textMuted),
                BadgeBg = ParseColor(badgeBg),
                ShadowColor = ParseColor(shadow)
            };
        }

        private static Color ParseColor(string hex)
        {
            return (Color)ColorConverter.ConvertFromString(hex);
        }
    }

    public sealed class AnnotationLayoutResult
    {
        public double ViewportWidthDip { get; set; }
        public double ViewportHeightDip { get; set; }
        public Rect TargetDip { get; set; }
        public bool UseEllipseHighlight { get; set; }
        public Rect CardDip { get; set; }
        public string PlacementSide { get; set; } // right | left | bottom | top
        public Point ArrowStart { get; set; }
        public Point ArrowControl { get; set; }
        public Point ArrowEnd { get; set; }
        public Point ArrowHeadLeft { get; set; }
        public Point ArrowHeadRight { get; set; }

        public AnnotationLayoutResult()
        {
            PlacementSide = "right";
        }
    }

    /// <summary>
    /// 纯几何坐标与避边布局引擎（物理像素 → DIP，支持多屏负坐标、100%–200% DPI 与四边/灵动岛顶边避让）。
    /// </summary>
    public static class AnnotationLayoutEngine
    {
        public const double EdgeMarginDip = 22.0;
        public const double TopIslandClearanceDip = 58.0;
        public const double ArrowGapDip = 44.0;
        public const double DefaultCardWidthDip = 310.0;

        public static AnnotationLayoutResult ComputeLayout(
            ScreenRect monitorBoundsPx,
            ScreenRect targetBoundsPx,
            double dpiScaleX,
            double dpiScaleY,
            string title,
            string explanation)
        {
            double sx = dpiScaleX > 0.25 ? dpiScaleX : 1.0;
            double sy = dpiScaleY > 0.25 ? dpiScaleY : 1.0;

            double vpW = Math.Max(320.0, (monitorBoundsPx != null ? monitorBoundsPx.Width : 1920) / sx);
            double vpH = Math.Max(240.0, (monitorBoundsPx != null ? monitorBoundsPx.Height : 1080) / sy);

            int monLeft = monitorBoundsPx != null ? monitorBoundsPx.Left : 0;
            int monTop = monitorBoundsPx != null ? monitorBoundsPx.Top : 0;

            double tx = targetBoundsPx != null ? (targetBoundsPx.Left - monLeft) / sx : vpW * 0.45;
            double ty = targetBoundsPx != null ? (targetBoundsPx.Top - monTop) / sy : vpH * 0.45;
            double tw = targetBoundsPx != null ? Math.Max(22.0, targetBoundsPx.Width / sx) : 96.0;
            double th = targetBoundsPx != null ? Math.Max(22.0, targetBoundsPx.Height / sy) : 40.0;

            // 外扩少量内边距，让高亮框清晰包裹目标按钮或文字
            double pad = 6.0;
            double rx = Clamp(tx - pad, 4.0, vpW - 24.0);
            double ry = Clamp(ty - pad, 4.0, vpH - 24.0);
            double rw = Clamp(tw + pad * 2.0, 24.0, vpW - rx - 4.0);
            double rh = Clamp(th + pad * 2.0, 24.0, vpH - ry - 4.0);
            Rect target = new Rect(rx, ry, rw, rh);

            // 近似正方形的较小按钮/图标使用椭圆光环，宽条文本或大控件使用圆角矩形框
            double aspect = rw / Math.Max(1.0, rh);
            bool useEllipse = rw <= 150.0 && rh <= 120.0 && aspect >= 0.48 && aspect <= 2.3;

            double cardW = Math.Min(DefaultCardWidthDip, vpW - EdgeMarginDip * 2.0);
            int totalChars = (title ?? "").Length + (explanation ?? "").Length;
            int approxLines = Math.Max(2, (int)Math.Ceiling(Math.Max(1, (explanation ?? "").Length) / 18.0));
            double cardH = Clamp(68.0 + approxLines * 22.0, 96.0, 230.0);

            double spaceRight = vpW - EdgeMarginDip - target.Right;
            double spaceLeft = target.Left - EdgeMarginDip;
            double spaceBottom = vpH - EdgeMarginDip - target.Bottom;
            double spaceTop = target.Top - TopIslandClearanceDip;

            string side = ChooseBestSide(spaceRight, spaceLeft, spaceBottom, spaceTop, cardW + ArrowGapDip, cardH + ArrowGapDip);

            double cx, cy;
            double tCx = target.Left + target.Width * 0.5;
            double tCy = target.Top + target.Height * 0.5;

            if (side == "right")
            {
                cx = target.Right + ArrowGapDip;
                cy = tCy - cardH * 0.5;
            }
            else if (side == "left")
            {
                cx = target.Left - ArrowGapDip - cardW;
                cy = tCy - cardH * 0.5;
            }
            else if (side == "bottom")
            {
                cx = tCx - cardW * 0.5;
                cy = target.Bottom + ArrowGapDip;
            }
            else
            {
                cx = tCx - cardW * 0.5;
                cy = target.Top - ArrowGapDip - cardH;
            }

            cx = Clamp(cx, EdgeMarginDip, Math.Max(EdgeMarginDip, vpW - EdgeMarginDip - cardW));
            cy = Clamp(cy, TopIslandClearanceDip, Math.Max(TopIslandClearanceDip, vpH - EdgeMarginDip - cardH));
            Rect card = new Rect(cx, cy, cardW, cardH);

            Point start;
            Point end;
            Point ctrl;

            if (side == "right")
            {
                start = new Point(card.Left, Clamp(tCy, card.Top + 20.0, card.Bottom - 20.0));
                end = new Point(target.Right + 4.0, tCy);
                ctrl = new Point((start.X + end.X) * 0.5, (start.Y + end.Y) * 0.5 - 16.0);
            }
            else if (side == "left")
            {
                start = new Point(card.Right, Clamp(tCy, card.Top + 20.0, card.Bottom - 20.0));
                end = new Point(target.Left - 4.0, tCy);
                ctrl = new Point((start.X + end.X) * 0.5, (start.Y + end.Y) * 0.5 - 16.0);
            }
            else if (side == "bottom")
            {
                start = new Point(Clamp(tCx, card.Left + 24.0, card.Right - 24.0), card.Top);
                end = new Point(tCx, target.Bottom + 4.0);
                ctrl = new Point((start.X + end.X) * 0.5 + 18.0, (start.Y + end.Y) * 0.5);
            }
            else
            {
                start = new Point(Clamp(tCx, card.Left + 24.0, card.Right - 24.0), card.Bottom);
                end = new Point(tCx, target.Top - 4.0);
                ctrl = new Point((start.X + end.X) * 0.5 + 18.0, (start.Y + end.Y) * 0.5);
            }

            // 沿终点切线方向（由控制点指向终点）构造箭头两翼
            double dx = end.X - ctrl.X;
            double dy = end.Y - ctrl.Y;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 0.001) { dx = 1.0; dy = 0.0; len = 1.0; }
            double ux = dx / len;
            double uy = dy / len;
            double headLen = 11.0;
            double wingWidth = 5.5;

            Point basePt = new Point(end.X - ux * headLen, end.Y - uy * headLen);
            Point leftWing = new Point(basePt.X - uy * wingWidth, basePt.Y + ux * wingWidth);
            Point rightWing = new Point(basePt.X + uy * wingWidth, basePt.Y - ux * wingWidth);

            return new AnnotationLayoutResult
            {
                ViewportWidthDip = vpW,
                ViewportHeightDip = vpH,
                TargetDip = target,
                UseEllipseHighlight = useEllipse,
                CardDip = card,
                PlacementSide = side,
                ArrowStart = start,
                ArrowControl = ctrl,
                ArrowEnd = end,
                ArrowHeadLeft = leftWing,
                ArrowHeadRight = rightWing
            };
        }

        private static string ChooseBestSide(
            double right,
            double left,
            double bottom,
            double top,
            double needHoriz,
            double needVert)
        {
            if (right >= needHoriz) return "right";
            if (left >= needHoriz) return "left";
            if (bottom >= needVert) return "bottom";
            if (top >= needVert) return "top";

            double best = right;
            string side = "right";
            if (left > best) { best = left; side = "left"; }
            if (bottom > best) { best = bottom; side = "bottom"; }
            if (top > best) { side = "top"; }
            return side;
        }

        private static double Clamp(double val, double min, double max)
        {
            if (max < min) return min;
            if (val < min) return min;
            if (val > max) return max;
            return val;
        }
    }

    public sealed class ScreenAnnotationRequest
    {
        public ScreenRect MonitorBoundsPx { get; set; }
        public ScreenRect TargetBoundsPx { get; set; }
        public double FallbackDpiScale { get; set; }
        public IntPtr CapturedForegroundHwnd { get; set; }
        public string Title { get; set; }
        public string Explanation { get; set; }
        public string BadgeText { get; set; }
        public string ThemeId { get; set; }
        public int HoldAfterSpeechMs { get; set; }
        public int MaxLifetimeMs { get; set; }

        public ScreenAnnotationRequest()
        {
            FallbackDpiScale = 1.0;
            CapturedForegroundHwnd = IntPtr.Zero;
            Title = "";
            Explanation = "";
            BadgeText = "JARVIS · L2-A";
            ThemeId = "crimson-obsidian";
            HoldAfterSpeechMs = 3000;
            MaxLifetimeMs = 28000;
        }
    }

    /// <summary>
    /// L2-A WPF 全屏透明点击穿透标注层（平时 0 窗口 0 内存驻留）：
    /// - 仅在收到有效定位结果后在独立短生命周期 STA 线程按目标显示器边界创建；
    /// - 设置 WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOPMOST | WS_EX_TOOLWINDOW，绝不抢焦点；
    /// - 播完语音 3 秒自动淡出销毁；期间按 Esc、滚轮大幅滚动或切换前台窗口立即销毁。
    /// </summary>
    public sealed class ScreenAnnotator : IDisposable
    {
        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_TOPMOST = 0x00000008;
        private const int WS_EX_NOACTIVATE = 0x08000000;

        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_SHOWWINDOW = 0x0040;
        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);

        private const int WH_KEYBOARD_LL = 13;
        private const int WH_MOUSE_LL = 14;
        private const int WM_KEYDOWN = 0x0100;
        private const int WM_SYSKEYDOWN = 0x0104;
        private const int WM_MOUSEWHEEL = 0x020A;
        private const int VK_ESCAPE = 0x1B;

        [StructLayout(LayoutKind.Sequential)]
        private struct KBDLLHOOKSTRUCT
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int x;
            public int y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MSLLHOOKSTRUCT
        {
            public POINT pt;
            public uint mouseData;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);

        private sealed class ActiveOverlaySession
        {
            public Thread StaThread;
            public Dispatcher Dispatcher;
            public Window Window;
            public DispatcherTimer AutoCloseTimer;
            public DispatcherTimer MaxLifeTimer;
            public DispatcherTimer GuardTimer;
            public IntPtr KbHook;
            public IntPtr MouseHook;
            public HookProc KbProcRef;
            public HookProc MouseProcRef;
            public int AccumulatedWheelDelta;
            public bool Closing;
            public ManualResetEventSlim Ready = new ManualResetEventSlim(false);
            public ManualResetEventSlim Closed = new ManualResetEventSlim(false);
            public int HoldAfterSpeechMs;
        }

        private readonly object gate = new object();
        private ActiveOverlaySession current;

        public bool IsShowing
        {
            get
            {
                lock (gate)
                {
                    return current != null && !current.Closed.IsSet;
                }
            }
        }

        public void ShowAnnotation(ScreenAnnotationRequest req)
        {
            if (req == null || req.MonitorBoundsPx == null || req.TargetBoundsPx == null)
                return;

            DismissImmediate();

            ActiveOverlaySession session = new ActiveOverlaySession
            {
                HoldAfterSpeechMs = Math.Max(400, req.HoldAfterSpeechMs)
            };

            lock (gate)
            {
                current = session;
            }

            session.StaThread = new Thread(delegate ()
            {
                RunOverlayThread(session, req);
            });
            session.StaThread.IsBackground = true;
            session.StaThread.Name = "ScreenAnnotatorOverlay";
            session.StaThread.SetApartmentState(ApartmentState.STA);
            session.StaThread.Start();

            session.Ready.Wait(1500);
        }

        /// <summary>
        /// 语音播报完成后调用：默认停留 3 秒后平滑淡出并销毁窗口。
        /// </summary>
        public void NotifySpeechFinished()
        {
            ActiveOverlaySession s;
            lock (gate) { s = current; }
            if (s == null || s.Closed.IsSet || s.Dispatcher == null) return;

            try
            {
                s.Dispatcher.BeginInvoke(new Action(delegate ()
                {
                    if (s.Closing) return;
                    if (s.AutoCloseTimer != null) s.AutoCloseTimer.Stop();
                    s.AutoCloseTimer = new DispatcherTimer
                    {
                        Interval = TimeSpan.FromMilliseconds(s.HoldAfterSpeechMs)
                    };
                    s.AutoCloseTimer.Tick += delegate
                    {
                        s.AutoCloseTimer.Stop();
                        FadeOutAndClose(s);
                    };
                    s.AutoCloseTimer.Start();
                }));
            }
            catch
            {
            }
        }

        public void WaitForClose(int timeoutMs)
        {
            ActiveOverlaySession s;
            lock (gate) { s = current; }
            if (s == null) return;
            try { s.Closed.Wait(timeoutMs); } catch { }
        }

        public void DismissImmediate()
        {
            ActiveOverlaySession s;
            lock (gate)
            {
                s = current;
                current = null;
            }
            if (s == null) return;

            try
            {
                if (s.Dispatcher != null && !s.Dispatcher.HasShutdownStarted)
                {
                    s.Dispatcher.BeginInvoke(new Action(delegate () { CloseSessionImmediate(s); }));
                }
                s.Closed.Wait(600);
            }
            catch
            {
            }
        }

        public void Dispose()
        {
            DismissImmediate();
        }

        private void RunOverlayThread(ActiveOverlaySession session, ScreenAnnotationRequest req)
        {
            session.Dispatcher = Dispatcher.CurrentDispatcher;
            try
            {
                AnnotatorThemePalette palette = AnnotatorThemePalette.FromThemeId(req.ThemeId);
                double initDpi = req.FallbackDpiScale > 0.25 ? req.FallbackDpiScale : 1.0;

                Window win = new Window
                {
                    WindowStyle = WindowStyle.None,
                    AllowsTransparency = true,
                    Background = Brushes.Transparent,
                    Topmost = true,
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    Focusable = false,
                    IsHitTestVisible = false,
                    ResizeMode = ResizeMode.NoResize,
                    Left = req.MonitorBoundsPx.Left / initDpi,
                    Top = req.MonitorBoundsPx.Top / initDpi,
                    Width = req.MonitorBoundsPx.Width / initDpi,
                    Height = req.MonitorBoundsPx.Height / initDpi,
                    Opacity = 1.0
                };

                Canvas rootCanvas = new Canvas
                {
                    Background = Brushes.Transparent,
                    IsHitTestVisible = false,
                    ClipToBounds = true
                };
                win.Content = rootCanvas;
                session.Window = win;

                win.SourceInitialized += delegate
                {
                    IntPtr hwnd = new WindowInteropHelper(win).Handle;
                    if (hwnd != IntPtr.Zero)
                    {
                        int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
                        ex |= WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOPMOST | WS_EX_TOOLWINDOW;
                        SetWindowLong(hwnd, GWL_EXSTYLE, ex);

                        // 以物理像素精准对齐目标显示器（完美兼容多屏负坐标与异构 DPI）
                        SetWindowPos(
                            hwnd,
                            HWND_TOPMOST,
                            req.MonitorBoundsPx.Left,
                            req.MonitorBoundsPx.Top,
                            req.MonitorBoundsPx.Width,
                            req.MonitorBoundsPx.Height,
                            SWP_NOACTIVATE | SWP_SHOWWINDOW);
                    }
                };

                win.Loaded += delegate
                {
                    double dpiX = initDpi;
                    double dpiY = initDpi;
                    try
                    {
                        PresentationSource src = PresentationSource.FromVisual(win);
                        if (src != null && src.CompositionTarget != null)
                        {
                            Matrix fromDev = src.CompositionTarget.TransformFromDevice;
                            if (fromDev.M11 > 0.01) dpiX = 1.0 / fromDev.M11;
                            if (fromDev.M22 > 0.01) dpiY = 1.0 / fromDev.M22;
                        }
                    }
                    catch
                    {
                    }

                    AnnotationLayoutResult layout = AnnotationLayoutEngine.ComputeLayout(
                        req.MonitorBoundsPx,
                        req.TargetBoundsPx,
                        dpiX,
                        dpiY,
                        req.Title,
                        req.Explanation);

                    rootCanvas.Width = layout.ViewportWidthDip;
                    rootCanvas.Height = layout.ViewportHeightDip;
                    RenderOverlayVisuals(rootCanvas, layout, palette, req);
                    InstallDismissGuards(session, req.CapturedForegroundHwnd, req.MaxLifetimeMs);
                    session.Ready.Set();
                };

                win.Show();
                Dispatcher.Run();
            }
            catch
            {
                session.Ready.Set();
            }
            finally
            {
                UninstallHooks(session);
                if (session.AutoCloseTimer != null) { try { session.AutoCloseTimer.Stop(); } catch { } }
                if (session.MaxLifeTimer != null) { try { session.MaxLifeTimer.Stop(); } catch { } }
                if (session.GuardTimer != null) { try { session.GuardTimer.Stop(); } catch { } }
                session.Closed.Set();
                lock (gate)
                {
                    if (current == session) current = null;
                }
            }
        }

        private static void RenderOverlayVisuals(
            Canvas canvas,
            AnnotationLayoutResult layout,
            AnnotatorThemePalette palette,
            ScreenAnnotationRequest req)
        {
            SolidColorBrush accentBrush = new SolidColorBrush(palette.Accent);
            SolidColorBrush secondaryBrush = new SolidColorBrush(palette.AccentSecondary);
            SolidColorBrush softFill = new SolidColorBrush(Color.FromArgb(26, palette.Accent.R, palette.Accent.G, palette.Accent.B));

            DropShadowEffect glowEffect = new DropShadowEffect
            {
                Color = palette.Accent,
                BlurRadius = 16.0,
                ShadowDepth = 0.0,
                Opacity = 0.85
            };

            // 1. 目标框或高亮光环 + 平滑描边绘制动画
            Shape highlightShape;
            double perimeter;
            if (layout.UseEllipseHighlight)
            {
                Ellipse el = new Ellipse
                {
                    Width = layout.TargetDip.Width,
                    Height = layout.TargetDip.Height,
                    Stroke = accentBrush,
                    StrokeThickness = 3.2,
                    Fill = softFill,
                    Effect = glowEffect,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round
                };
                double a = layout.TargetDip.Width * 0.5;
                double b = layout.TargetDip.Height * 0.5;
                perimeter = Math.PI * (3.0 * (a + b) - Math.Sqrt((3.0 * a + b) * (a + 3.0 * b)));
                highlightShape = el;
            }
            else
            {
                Rectangle rect = new Rectangle
                {
                    Width = layout.TargetDip.Width,
                    Height = layout.TargetDip.Height,
                    RadiusX = 9.0,
                    RadiusY = 9.0,
                    Stroke = accentBrush,
                    StrokeThickness = 3.2,
                    Fill = softFill,
                    Effect = glowEffect,
                    StrokeLineJoin = PenLineJoin.Round
                };
                perimeter = 2.0 * (layout.TargetDip.Width + layout.TargetDip.Height);
                highlightShape = rect;
            }

            double dashUnits = Math.Max(12.0, perimeter / 3.2);
            highlightShape.StrokeDashArray = new DoubleCollection(new[] { dashUnits, dashUnits });
            highlightShape.StrokeDashOffset = dashUnits;

            Canvas.SetLeft(highlightShape, layout.TargetDip.Left);
            Canvas.SetTop(highlightShape, layout.TargetDip.Top);
            canvas.Children.Add(highlightShape);

            DoubleAnimation drawAnim = new DoubleAnimation(dashUnits, 0.0, new Duration(TimeSpan.FromMilliseconds(380)))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            highlightShape.BeginAnimation(Shape.StrokeDashOffsetProperty, drawAnim);

            // 2. 贝塞尔引导曲线 + 箭头
            PathGeometry curveGeo = new PathGeometry();
            PathFigure curveFig = new PathFigure { StartPoint = layout.ArrowStart, IsClosed = false };
            curveFig.Segments.Add(new QuadraticBezierSegment(layout.ArrowControl, layout.ArrowEnd, true));
            curveGeo.Figures.Add(curveFig);

            System.Windows.Shapes.Path arrowCurve = new System.Windows.Shapes.Path
            {
                Data = curveGeo,
                Stroke = accentBrush,
                StrokeThickness = 2.6,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Effect = glowEffect,
                Opacity = 0.0
            };
            canvas.Children.Add(arrowCurve);

            Polygon arrowHead = new Polygon
            {
                Points = new PointCollection(new[] { layout.ArrowEnd, layout.ArrowHeadLeft, layout.ArrowHeadRight }),
                Fill = accentBrush,
                Effect = glowEffect,
                Opacity = 0.0
            };
            canvas.Children.Add(arrowHead);

            DoubleAnimation arrowFade = new DoubleAnimation(0.0, 1.0, new Duration(TimeSpan.FromMilliseconds(260)))
            {
                BeginTime = TimeSpan.FromMilliseconds(160)
            };
            arrowCurve.BeginAnimation(UIElement.OpacityProperty, arrowFade);
            arrowHead.BeginAnimation(UIElement.OpacityProperty, arrowFade);

            // 3. 微玻璃高对比讲解浮卡
            LinearGradientBrush cardBg = new LinearGradientBrush(palette.CardBgTop, palette.CardBgBottom, new Point(0, 0), new Point(0.25, 1));
            Border cardBorder = new Border
            {
                Width = layout.CardDip.Width,
                MinHeight = 82.0,
                CornerRadius = new CornerRadius(14.0),
                Background = cardBg,
                BorderBrush = new SolidColorBrush(palette.CardBorder),
                BorderThickness = new Thickness(1.3),
                Padding = new Thickness(14.0, 11.0, 14.0, 12.0),
                Opacity = 0.0,
                Effect = new DropShadowEffect
                {
                    Color = palette.ShadowColor,
                    BlurRadius = 24.0,
                    ShadowDepth = 6.0,
                    Opacity = 0.65
                }
            };

            TranslateTransform cardSlide = new TranslateTransform(0.0, 8.0);
            cardBorder.RenderTransform = cardSlide;

            StackPanel stack = new StackPanel();

            DockPanel header = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            Border badge = new Border
            {
                Background = new SolidColorBrush(palette.BadgeBg),
                BorderBrush = accentBrush,
                BorderThickness = new Thickness(0.9),
                CornerRadius = new CornerRadius(6.0),
                Padding = new Thickness(6.0, 1.5, 6.0, 1.5)
            };
            badge.Child = new TextBlock
            {
                Text = String.IsNullOrWhiteSpace(req.BadgeText) ? "JARVIS · L2-A" : req.BadgeText,
                Foreground = secondaryBrush,
                FontFamily = new FontFamily("Segoe UI"),
                FontSize = 10.0,
                FontWeight = FontWeights.SemiBold
            };
            DockPanel.SetDock(badge, Dock.Left);
            header.Children.Add(badge);

            TextBlock escHint = new TextBlock
            {
                Text = "Esc 关闭",
                Foreground = new SolidColorBrush(palette.TextMuted),
                FontFamily = new FontFamily("Microsoft YaHei UI"),
                FontSize = 10.0,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right
            };
            DockPanel.SetDock(escHint, Dock.Right);
            header.Children.Add(escHint);
            stack.Children.Add(header);

            if (!String.IsNullOrWhiteSpace(req.Title))
            {
                stack.Children.Add(new TextBlock
                {
                    Text = req.Title.Trim(),
                    Foreground = new SolidColorBrush(palette.TextPrimary),
                    FontFamily = new FontFamily("Microsoft YaHei UI"),
                    FontSize = 14.0,
                    FontWeight = FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 4)
                });
            }

            stack.Children.Add(new TextBlock
            {
                Text = String.IsNullOrWhiteSpace(req.Explanation) ? "已为你标出目标区域。" : req.Explanation.Trim(),
                Foreground = new SolidColorBrush(palette.TextPrimary),
                Opacity = 0.92,
                FontFamily = new FontFamily("Microsoft YaHei UI"),
                FontSize = 12.5,
                LineHeight = 19.0,
                TextWrapping = TextWrapping.Wrap
            });

            cardBorder.Child = stack;
            Canvas.SetLeft(cardBorder, layout.CardDip.Left);
            Canvas.SetTop(cardBorder, layout.CardDip.Top);
            canvas.Children.Add(cardBorder);

            DoubleAnimation cardFade = new DoubleAnimation(0.0, 1.0, new Duration(TimeSpan.FromMilliseconds(260)))
            {
                BeginTime = TimeSpan.FromMilliseconds(120)
            };
            DoubleAnimation slideAnim = new DoubleAnimation(8.0, 0.0, new Duration(TimeSpan.FromMilliseconds(260)))
            {
                BeginTime = TimeSpan.FromMilliseconds(120),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            cardBorder.BeginAnimation(UIElement.OpacityProperty, cardFade);
            cardSlide.BeginAnimation(TranslateTransform.YProperty, slideAnim);
        }

        private void InstallDismissGuards(ActiveOverlaySession session, IntPtr capturedForegroundHwnd, int maxLifetimeMs)
        {
            IntPtr hMod = IntPtr.Zero;
            try
            {
                using (Process curProc = Process.GetCurrentProcess())
                using (ProcessModule curMod = curProc.MainModule)
                {
                    if (curMod != null) hMod = GetModuleHandle(curMod.ModuleName);
                }
            }
            catch
            {
            }

            // 1. Esc 全局瞬时销毁（仅叠层显示期间短时挂钩，关闭立即卸载）
            session.KbProcRef = delegate (int nCode, IntPtr wParam, IntPtr lParam)
            {
                if (nCode >= 0 && (wParam == (IntPtr)WM_KEYDOWN || wParam == (IntPtr)WM_SYSKEYDOWN))
                {
                    KBDLLHOOKSTRUCT kb = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(KBDLLHOOKSTRUCT));
                    if (kb.vkCode == VK_ESCAPE)
                    {
                        session.Dispatcher.BeginInvoke(new Action(delegate () { CloseSessionImmediate(session); }));
                    }
                }
                return CallNextHookEx(session.KbHook, nCode, wParam, lParam);
            };
            session.KbHook = SetWindowsHookEx(WH_KEYBOARD_LL, session.KbProcRef, hMod, 0);

            // 2. 滚轮大幅滚动（累计 ≥ 2 格 = 240）立刻销毁，避免页面滚动后圈错位
            session.MouseProcRef = delegate (int nCode, IntPtr wParam, IntPtr lParam)
            {
                if (nCode >= 0 && wParam == (IntPtr)WM_MOUSEWHEEL)
                {
                    MSLLHOOKSTRUCT ms = (MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(MSLLHOOKSTRUCT));
                    short wheelDelta = (short)((ms.mouseData >> 16) & 0xFFFF);
                    session.AccumulatedWheelDelta += Math.Abs((int)wheelDelta);
                    if (session.AccumulatedWheelDelta >= 240)
                    {
                        session.Dispatcher.BeginInvoke(new Action(delegate () { CloseSessionImmediate(session); }));
                    }
                }
                return CallNextHookEx(session.MouseHook, nCode, wParam, lParam);
            };
            session.MouseHook = SetWindowsHookEx(WH_MOUSE_LL, session.MouseProcRef, hMod, 0);

            // 3. 前台窗口切换检测（用户切窗后立即销毁）
            if (capturedForegroundHwnd != IntPtr.Zero)
            {
                session.GuardTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
                session.GuardTimer.Tick += delegate
                {
                    if (session.Closing) return;
                    IntPtr fg = GetForegroundWindow();
                    if (fg != IntPtr.Zero && fg != capturedForegroundHwnd)
                    {
                        CloseSessionImmediate(session);
                    }
                };
                session.GuardTimer.Start();
            }

            // 4. 最长存活安全兜底（避免语音挂起导致窗口常驻）
            session.MaxLifeTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(Math.Max(5000, maxLifetimeMs))
            };
            session.MaxLifeTimer.Tick += delegate
            {
                session.MaxLifeTimer.Stop();
                FadeOutAndClose(session);
            };
            session.MaxLifeTimer.Start();
        }

        private static void FadeOutAndClose(ActiveOverlaySession session)
        {
            if (session == null || session.Closing) return;
            session.Closing = true;
            UninstallHooks(session);

            if (session.Window == null)
            {
                try { session.Dispatcher.InvokeShutdown(); } catch { }
                return;
            }

            DoubleAnimation fade = new DoubleAnimation(1.0, 0.0, new Duration(TimeSpan.FromMilliseconds(220)));
            fade.Completed += delegate
            {
                try { session.Window.Close(); } catch { }
                try { session.Dispatcher.InvokeShutdown(); } catch { }
            };
            session.Window.BeginAnimation(UIElement.OpacityProperty, fade);
        }

        private static void CloseSessionImmediate(ActiveOverlaySession session)
        {
            if (session == null || session.Closing) return;
            session.Closing = true;
            UninstallHooks(session);
            if (session.AutoCloseTimer != null) { try { session.AutoCloseTimer.Stop(); } catch { } }
            if (session.MaxLifeTimer != null) { try { session.MaxLifeTimer.Stop(); } catch { } }
            if (session.GuardTimer != null) { try { session.GuardTimer.Stop(); } catch { } }
            if (session.Window != null) { try { session.Window.Close(); } catch { } }
            try { session.Dispatcher.InvokeShutdown(); } catch { }
        }

        private static void UninstallHooks(ActiveOverlaySession session)
        {
            if (session == null) return;
            if (session.KbHook != IntPtr.Zero)
            {
                try { UnhookWindowsHookEx(session.KbHook); } catch { }
                session.KbHook = IntPtr.Zero;
            }
            if (session.MouseHook != IntPtr.Zero)
            {
                try { UnhookWindowsHookEx(session.MouseHook); } catch { }
                session.MouseHook = IntPtr.Zero;
            }
        }
    }
}
