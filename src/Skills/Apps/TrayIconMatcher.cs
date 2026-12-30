using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace DesktopAssistant
{
    public enum LumeBarEdge
    {
        Unknown = 0,
        Bottom = 1,
        Top = 2,
        Left = 3,
        Right = 4
    }

    public sealed class LumeBarWindowInfo
    {
        public IntPtr Hwnd { get; set; }
        public string ProcessName { get; set; }
        public string ClassName { get; set; }
        public string Title { get; set; }
        public Rectangle WindowRectPx { get; set; }
        public Rectangle MonitorBoundsPx { get; set; }
        public double DpiScale { get; set; }

        public LumeBarWindowInfo()
        {
            ProcessName = "";
            ClassName = "";
            Title = "";
            DpiScale = 1.0;
        }
    }

    public sealed class LumeBarLayoutConfig
    {
        public bool? DockEnabled { get; set; }
        public bool? DockNotificationArea { get; set; }
        public string DockPositionHint { get; set; }
        public bool? MenuBarEnabled { get; set; }
        public bool? MenuBarNotificationArea { get; set; }
        public string MenuBarPositionHint { get; set; }

        public LumeBarLayoutConfig()
        {
            DockPositionHint = "";
            MenuBarPositionHint = "";
        }

        public static LumeBarLayoutConfig FromSnapshot(LumeSnapshot snap)
        {
            if (snap == null || !snap.Available) return new LumeBarLayoutConfig();
            bool? dockEnabled;
            snap.Components.TryGetValue("Dock", out dockEnabled);
            bool? menuEnabled;
            snap.Components.TryGetValue("菜单栏", out menuEnabled);
            return new LumeBarLayoutConfig
            {
                DockEnabled = dockEnabled,
                DockNotificationArea = snap.NotificationArea,
                DockPositionHint = snap.DockPosition ?? "",
                MenuBarEnabled = menuEnabled,
                MenuBarNotificationArea = snap.MenuBarNotificationArea,
                MenuBarPositionHint = snap.MenuBarPosition ?? ""
            };
        }
    }

    public sealed class NotificationSearchRegion
    {
        public IntPtr SourceHwnd { get; set; }
        public string Role { get; set; } // "dock" | "menubar"
        public LumeBarEdge Edge { get; set; }
        public Rectangle PrimaryStripPx { get; set; }
        public Rectangle FullBarRectPx { get; set; }
        public double DpiScale { get; set; }

        public NotificationSearchRegion()
        {
            Role = "";
            DpiScale = 1.0;
        }
    }

    public sealed class IconMatchResult
    {
        public bool Matched { get; set; }
        public int CenterX { get; set; }
        public int CenterY { get; set; }
        public Rectangle MatchedRect { get; set; }
        public int ScalePx { get; set; }
        public double Score { get; set; }
        public double Zncc { get; set; }
        public double SecondBestScore { get; set; }
    }

    /// <summary>
    /// 方案 A 第 4 级（仅用户主动「打开 &lt;白名单应用&gt;」且原生任务栏被 Lume 隐藏时启用）：
    /// - 运行时动态获取可见 Lume Dock/MenuBar 实时矩形（GetWindowRect）并结合只读配置计算通知区方位（底/顶/左/右、多屏、DPI 自适应，不写死坐标）；
    /// - 从白名单 .exe 纯本地提取官方图标，执行多尺度归一化模板匹配（ZNCC）并对角标区降权/红点动态掩蔽；
    /// - 单击后立即将鼠标归回原位；零修改 Lume 文件/注册表/设置，零联网。
    /// </summary>
    public static class LumeTrayIconMatcher
    {
        private const uint GW_OWNER = 4;
        private const int DWMWA_CLOAKED = 14;
        private const uint MONITOR_DEFAULTTONEAREST = 2;
        private const uint INPUT_MOUSE = 0;
        private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
        private const uint MOUSEEVENTF_LEFTUP = 0x0004;

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left, Top, Right, Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X, Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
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

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hwnd);

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern uint PrivateExtractIcons(
            string szFileName, int nIconIndex, int cxIcon, int cyIcon,
            IntPtr[] phicon, uint[] piconid, uint nIcons, uint flags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        private static extern bool SetCursorPos(int x, int y);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        /// <summary>
        /// 运行时动态枚举当前可见的 Lume 顶层窗口（仅读取窗口几何，不发送任何消息、不修改任何配置）。
        /// </summary>
        public static List<LumeBarWindowInfo> EnumerateVisibleLumeWindows()
        {
            List<LumeBarWindowInfo> result = new List<LumeBarWindowInfo>();
            Dictionary<uint, string> lumePids = new Dictionary<uint, string>();

            try
            {
                Process[] all = Process.GetProcesses();
                for (int i = 0; i < all.Length; i++)
                {
                    Process p = all[i];
                    try
                    {
                        string pname = p.ProcessName ?? "";
                        if (pname.StartsWith("Lume", StringComparison.OrdinalIgnoreCase))
                        {
                            lumePids[(uint)p.Id] = pname;
                        }
                    }
                    catch { }
                    finally
                    {
                        try { p.Dispose(); } catch { }
                    }
                }
            }
            catch
            {
                return result;
            }

            if (lumePids.Count == 0) return result;

            EnumWindows(delegate (IntPtr hWnd, IntPtr lParam)
            {
                uint pid;
                GetWindowThreadProcessId(hWnd, out pid);
                string procName;
                if (!lumePids.TryGetValue(pid, out procName)) return true;
                if (!IsWindowVisible(hWnd) || IsIconic(hWnd)) return true;
                if (GetWindow(hWnd, GW_OWNER) != IntPtr.Zero) return true;

                int cloaked = 0;
                try
                {
                    if (DwmGetWindowAttribute(hWnd, DWMWA_CLOAKED, out cloaked, sizeof(int)) == 0 && cloaked != 0)
                        return true;
                }
                catch { }

                StringBuilder clsSb = new StringBuilder(128);
                GetClassName(hWnd, clsSb, clsSb.Capacity);
                string cls = clsSb.ToString();
                StringBuilder titleSb = new StringBuilder(256);
                GetWindowText(hWnd, titleSb, titleSb.Capacity);
                string title = titleSb.ToString();

                // 排除 Lume 设置壳层与对话框窗口
                if (cls.IndexOf("SettingsShell", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    title.IndexOf("设置", StringComparison.Ordinal) >= 0 ||
                    title.IndexOf("Settings", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }

                RECT wr;
                if (!GetWindowRect(hWnd, out wr)) return true;
                Rectangle winRect = Rectangle.FromLTRB(wr.Left, wr.Top, wr.Right, wr.Bottom);
                if (winRect.Width < 40 || winRect.Height < 16) return true;

                Rectangle monRect = winRect;
                try
                {
                    IntPtr hMon = MonitorFromWindow(hWnd, MONITOR_DEFAULTTONEAREST);
                    if (hMon != IntPtr.Zero)
                    {
                        MONITORINFO mi = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
                        if (GetMonitorInfo(hMon, ref mi))
                            monRect = Rectangle.FromLTRB(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.Right, mi.rcMonitor.Bottom);
                    }
                }
                catch { }

                double dpiScale = 1.0;
                try
                {
                    uint dpi = GetDpiForWindow(hWnd);
                    if (dpi >= 72 && dpi <= 480) dpiScale = dpi / 96.0;
                }
                catch { }

                result.Add(new LumeBarWindowInfo
                {
                    Hwnd = hWnd,
                    ProcessName = procName,
                    ClassName = cls,
                    Title = title,
                    WindowRectPx = winRect,
                    MonitorBoundsPx = monRect,
                    DpiScale = dpiScale
                });
                return true;
            }, IntPtr.Zero);

            return result;
        }

        /// <summary>
        /// 根据实时窗口矩形与所属显示器边界，动态判断是否为 Dock / MenuBar 及其贴附边缘（支持任意四边、多屏、负坐标、任意 DPI）。
        /// </summary>
        public static bool ClassifyBarWindow(LumeBarWindowInfo win, out string role, out LumeBarEdge edge)
        {
            role = "";
            edge = LumeBarEdge.Unknown;
            if (win == null) return false;

            Rectangle r = win.WindowRectPx;
            Rectangle mon = win.MonitorBoundsPx;
            double dpi = win.DpiScale > 0.25 ? win.DpiScale : 1.0;
            if (r.Width < 40 || r.Height < 16 || mon.Width <= 0 || mon.Height <= 0) return false;

            // 排除设置窗、毛玻璃共享底板与桌面部件（时钟、日历、天气、灵动岛、频谱等非通知栏窗口）
            string cls = win.ClassName ?? "";
            if (cls.IndexOf("SettingsShell", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cls.IndexOf("SharedMaterialSurface", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cls.IndexOf("WidgetDisplaySurface", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cls.IndexOf("DesktopWidget", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cls.IndexOf("DesktopClock", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cls.IndexOf("DesktopCalendar", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cls.IndexOf("DynamicIsland", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cls.Equals("LumeNativeDesktopDock", StringComparison.OrdinalIgnoreCase))
                return false;

            int maxThickness = (int)Math.Round(176.0 * dpi);
            int edgeTolerance = (int)Math.Round(72.0 * dpi);
            bool horizontal = r.Width >= r.Height * 2.0 && r.Height <= maxThickness;
            bool vertical = r.Height >= r.Width * 2.0 && r.Width <= maxThickness;
            if (!horizontal && !vertical) return false;

            if (horizontal)
            {
                int distTop = Math.Abs(r.Top - mon.Top);
                int distBottom = Math.Abs(mon.Bottom - r.Bottom);
                if (distTop <= edgeTolerance && distTop <= distBottom)
                {
                    // 排除居中窄条灵动岛（顶部极窄且宽度不足屏幕 35%，明显不是 MenuBar 或承载通知区的顶部 Dock）
                    int winCenterX = r.Left + r.Width / 2;
                    int monCenterX = mon.Left + mon.Width / 2;
                    bool looksLikeDynamicIsland =
                        r.Width < mon.Width * 0.32 &&
                        Math.Abs(winCenterX - monCenterX) < mon.Width * 0.12 &&
                        (win.Title ?? "").IndexOf("Dock", StringComparison.OrdinalIgnoreCase) < 0 &&
                        (win.ClassName ?? "").IndexOf("Dock", StringComparison.OrdinalIgnoreCase) < 0 &&
                        (win.Title ?? "").IndexOf("Menu", StringComparison.OrdinalIgnoreCase) < 0;
                    if (looksLikeDynamicIsland) return false;

                    edge = LumeBarEdge.Top;
                    bool isMenuBar = r.Height <= (int)Math.Round(56.0 * dpi) && r.Width >= mon.Width * 0.65;
                    if ((win.Title ?? "").IndexOf("Menu", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        (win.ClassName ?? "").IndexOf("MenuBar", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        isMenuBar = true;
                    }
                    role = isMenuBar ? "menubar" : "dock";
                    return true;
                }
                if (distBottom <= edgeTolerance && distBottom < distTop)
                {
                    edge = LumeBarEdge.Bottom;
                    role = "dock";
                    return true;
                }
                return false;
            }
            else
            {
                int distLeft = Math.Abs(r.Left - mon.Left);
                int distRight = Math.Abs(mon.Right - r.Right);
                if (distLeft <= edgeTolerance && distLeft <= distRight)
                {
                    edge = LumeBarEdge.Left;
                    role = "dock";
                    return true;
                }
                if (distRight <= edgeTolerance && distRight < distLeft)
                {
                    edge = LumeBarEdge.Right;
                    role = "dock";
                    return true;
                }
                return false;
            }
        }

        /// <summary>
        /// 结合实时可见 Lume 窗口矩形与只读 dock.json/menu-bar.json 配置，动态生成按优先级排序的通知区搜索条带（零硬编码屏幕坐标）。
        /// </summary>
        public static List<NotificationSearchRegion> ComputeNotificationRegions(
            IEnumerable<LumeBarWindowInfo> windows,
            LumeBarLayoutConfig config)
        {
            List<NotificationSearchRegion> regions = new List<NotificationSearchRegion>();
            if (windows == null) return regions;
            LumeBarLayoutConfig cfg = config ?? new LumeBarLayoutConfig();
            LumeBarEdge dockHint = ParseEdgeHint(cfg.DockPositionHint);

            List<KeyValuePair<int, NotificationSearchRegion>> scored = new List<KeyValuePair<int, NotificationSearchRegion>>();
            foreach (LumeBarWindowInfo win in windows)
            {
                string role;
                LumeBarEdge edge;
                if (!ClassifyBarWindow(win, out role, out edge)) continue;

                if (role == "dock" && (cfg.DockEnabled == false || cfg.DockNotificationArea == false))
                    continue;
                if (role == "menubar" && (cfg.MenuBarEnabled == false || cfg.MenuBarNotificationArea == false))
                    continue;

                Rectangle clipped = Rectangle.Intersect(win.WindowRectPx, win.MonitorBoundsPx);
                if (clipped.Width < 24 || clipped.Height < 16) continue;

                double dpi = win.DpiScale > 0.25 ? win.DpiScale : 1.0;
                Rectangle primary = BuildNotificationStrip(clipped, edge, dpi);

                int priority = 50;
                if (role == "dock")
                {
                    priority = (cfg.DockNotificationArea == true) ? 100 : 80;
                    if (dockHint != LumeBarEdge.Unknown && dockHint == edge)
                        priority += 25;
                }
                else if (role == "menubar")
                {
                    priority = (cfg.DockNotificationArea == false || cfg.DockEnabled == false) ? 95 : 65;
                    if (cfg.MenuBarNotificationArea == true)
                        priority += 20;
                }

                scored.Add(new KeyValuePair<int, NotificationSearchRegion>(priority, new NotificationSearchRegion
                {
                    SourceHwnd = win.Hwnd,
                    Role = role,
                    Edge = edge,
                    PrimaryStripPx = primary,
                    FullBarRectPx = clipped,
                    DpiScale = dpi
                }));
            }

            scored.Sort(delegate (KeyValuePair<int, NotificationSearchRegion> a, KeyValuePair<int, NotificationSearchRegion> b)
            {
                return b.Key.CompareTo(a.Key);
            });

            for (int i = 0; i < scored.Count; i++)
                regions.Add(scored[i].Value);

            return regions;
        }

        private static LumeBarEdge ParseEdgeHint(string hint)
        {
            string h = (hint ?? "").Trim().ToLowerInvariant();
            if (h == "bottom" || h == "down" || h == "south") return LumeBarEdge.Bottom;
            if (h == "top" || h == "up" || h == "north") return LumeBarEdge.Top;
            if (h == "left" || h == "west") return LumeBarEdge.Left;
            if (h == "right" || h == "east") return LumeBarEdge.Right;
            return LumeBarEdge.Unknown;
        }

        private static Rectangle BuildNotificationStrip(Rectangle barRect, LumeBarEdge edge, double dpi)
        {
            if (edge == LumeBarEdge.Bottom || edge == LumeBarEdge.Top)
            {
                int stripW = Math.Max((int)Math.Round(barRect.Width * 0.45), (int)Math.Round(360.0 * dpi));
                stripW = Math.Min(barRect.Width, stripW);
                return new Rectangle(barRect.Right - stripW, barRect.Top, stripW, barRect.Height);
            }
            if (edge == LumeBarEdge.Left || edge == LumeBarEdge.Right)
            {
                int stripH = Math.Max((int)Math.Round(barRect.Height * 0.45), (int)Math.Round(360.0 * dpi));
                stripH = Math.Min(barRect.Height, stripH);
                return new Rectangle(barRect.Left, barRect.Bottom - stripH, barRect.Width, stripH);
            }
            return barRect;
        }

        /// <summary>
        /// 从已核验的本地 .exe 提取带 Alpha 通道的官方图标位图。
        /// </summary>
        public static Bitmap ExtractAppIconBitmap(string exePath)
        {
            if (String.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return null;

            int[] preferredSizes = new[] { 48, 32 };
            for (int i = 0; i < preferredSizes.Length; i++)
            {
                int sz = preferredSizes[i];
                IntPtr[] icons = new IntPtr[1];
                uint[] ids = new uint[1];
                try
                {
                    uint count = PrivateExtractIcons(exePath, 0, sz, sz, icons, ids, 1, 0);
                    if (count > 0 && icons[0] != IntPtr.Zero)
                    {
                        try
                        {
                            using (Icon ic = Icon.FromHandle(icons[0]))
                            {
                                return ToArgb32(ic.ToBitmap());
                            }
                        }
                        finally
                        {
                            DestroyIcon(icons[0]);
                        }
                    }
                }
                catch { }
            }

            try
            {
                using (Icon assoc = Icon.ExtractAssociatedIcon(exePath))
                {
                    if (assoc != null)
                        return ToArgb32(assoc.ToBitmap());
                }
            }
            catch { }

            return null;
        }

        private struct TemplateSample
        {
            public int Dx;
            public int Dy;
            public float R;
            public float G;
            public float B;
            public float BaseWeight;
            public bool InBadgeCorner;
            public bool TemplateIsRed;
        }

        /// <summary>
        /// 纯本地多尺度归一化模板匹配（加权 ZNCC + 色彩一致性 + 右上/右下角标降权与未读红点动态屏蔽）。
        /// </summary>
        public static IconMatchResult MatchIconInImage(Bitmap sceneBitmap, Bitmap templateIcon, double dpiScale)
        {
            IconMatchResult best = new IconMatchResult();
            if (sceneBitmap == null || templateIcon == null) return best;
            if (sceneBitmap.Width < 14 || sceneBitmap.Height < 14) return best;

            using (Bitmap scene = ToArgb32(sceneBitmap))
            using (Bitmap croppedTemplate = TightCropByAlpha(templateIcon))
            {
                if (croppedTemplate == null || croppedTemplate.Width < 4 || croppedTemplate.Height < 4)
                    return best;

                int sceneW = scene.Width;
                int sceneH = scene.Height;
                byte[] sceneBytes = CopyBgraBytes(scene);
                int sceneStride = sceneW * 4;

                List<int> scales = BuildCandidateScales(dpiScale, sceneW, sceneH);
                double globalBestScore = -1.0;
                double globalSecondBest = -1.0;
                IconMatchResult globalBestResult = new IconMatchResult();

                for (int si = 0; si < scales.Count; si++)
                {
                    int sz = scales[si];
                    if (sz > sceneW || sz > sceneH) continue;

                    TemplateSample[] samples = BuildWeightedSamples(croppedTemplate, sz);
                    if (samples.Length < 16) continue;

                    int maxX = sceneW - sz;
                    int maxY = sceneH - sz;
                    int coarseStep = sz >= 22 ? 2 : 1;

                    // 粗搜保留前 5 个候选点（用于精搜与次佳峰对比）
                    List<IconMatchResult> topCoarse = new List<IconMatchResult>(8);
                    for (int y = 0; y <= maxY; y += coarseStep)
                    {
                        for (int x = 0; x <= maxX; x += coarseStep)
                        {
                            double zncc;
                            double score = EvaluateAt(sceneBytes, sceneStride, x, y, samples, out zncc);
                            if (score < 0.45) continue;
                            InsertTopCandidate(topCoarse, new IconMatchResult
                            {
                                CenterX = x + sz / 2,
                                CenterY = y + sz / 2,
                                MatchedRect = new Rectangle(x, y, sz, sz),
                                ScalePx = sz,
                                Score = score,
                                Zncc = zncc
                            }, sz, 6);
                        }
                    }

                    // 在粗搜候选点附近 ±coarseStep 精搜（步长 1px）
                    for (int ci = 0; ci < topCoarse.Count; ci++)
                    {
                        IconMatchResult cand = topCoarse[ci];
                        int x0 = Math.Max(0, cand.MatchedRect.X - coarseStep);
                        int x1 = Math.Min(maxX, cand.MatchedRect.X + coarseStep);
                        int y0 = Math.Max(0, cand.MatchedRect.Y - coarseStep);
                        int y1 = Math.Min(maxY, cand.MatchedRect.Y + coarseStep);

                        IconMatchResult refined = cand;
                        for (int y = y0; y <= y1; y++)
                        {
                            for (int x = x0; x <= x1; x++)
                            {
                                double zncc;
                                double score = EvaluateAt(sceneBytes, sceneStride, x, y, samples, out zncc);
                                if (score > refined.Score)
                                {
                                    refined = new IconMatchResult
                                    {
                                        CenterX = x + sz / 2,
                                        CenterY = y + sz / 2,
                                        MatchedRect = new Rectangle(x, y, sz, sz),
                                        ScalePx = sz,
                                        Score = score,
                                        Zncc = zncc
                                    };
                                }
                            }
                        }

                        if (refined.Score > globalBestScore)
                        {
                            if (globalBestScore > 0 && !IsSameSpot(globalBestResult, refined))
                                globalSecondBest = Math.Max(globalSecondBest, globalBestScore);
                            globalBestScore = refined.Score;
                            globalBestResult = refined;
                        }
                        else if (!IsSameSpot(globalBestResult, refined) && refined.Score > globalSecondBest)
                        {
                            globalSecondBest = refined.Score;
                        }
                    }
                }

                if (globalBestScore > 0)
                {
                    globalBestResult.SecondBestScore = Math.Max(0.0, globalSecondBest);
                    bool passesThreshold =
                        globalBestResult.Score >= 0.65 &&
                        globalBestResult.Zncc >= 0.56 &&
                        (globalBestResult.Score >= 0.76 || (globalBestResult.Score - globalBestResult.SecondBestScore) >= 0.05);
                    globalBestResult.Matched = passesThreshold;
                    return globalBestResult;
                }
            }

            return best;
        }

        private static bool IsSameSpot(IconMatchResult a, IconMatchResult b)
        {
            if (a == null || b == null || a.ScalePx == 0) return false;
            int minDist = Math.Max(10, Math.Min(a.ScalePx, b.ScalePx) * 3 / 4);
            int dx = a.CenterX - b.CenterX;
            int dy = a.CenterY - b.CenterY;
            return (dx * dx + dy * dy) <= minDist * minDist;
        }

        private static void InsertTopCandidate(List<IconMatchResult> list, IconMatchResult item, int scalePx, int maxKeep)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (IsSameSpot(list[i], item))
                {
                    if (item.Score > list[i].Score)
                        list[i] = item;
                    return;
                }
            }
            list.Add(item);
            if (list.Count > maxKeep)
            {
                int minIdx = 0;
                for (int i = 1; i < list.Count; i++)
                {
                    if (list[i].Score < list[minIdx].Score) minIdx = i;
                }
                list.RemoveAt(minIdx);
            }
        }

        internal static List<int> BuildCandidateScales(double dpiScale, int sceneW, int sceneH)
        {
            double dpi = dpiScale > 0.25 ? dpiScale : 1.0;
            // 仅搜索真实系统托盘小图标尺度（14–28 DIP，200% DPI 下最高 56px），避免误匹配 Dock 左侧 36+ DIP（72px）固定启动快捷方式
            int maxDim = Math.Min((int)Math.Round(28.0 * dpi), Math.Min(sceneW, sceneH));
            int[] baseDipSizes = new[] { 14, 16, 18, 20, 22, 24, 28 };
            List<int> scales = new List<int>();
            for (int i = 0; i < baseDipSizes.Length; i++)
            {
                int px = (int)Math.Round(baseDipSizes[i] * dpi);
                if (px < 14 || px > maxDim) continue;
                bool dup = false;
                for (int j = 0; j < scales.Count; j++)
                {
                    if (Math.Abs(scales[j] - px) < 2) { dup = true; break; }
                }
                if (!dup) scales.Add(px);
            }
            if (scales.Count == 0 && maxDim >= 14) scales.Add(maxDim);
            return scales;
        }

        private static TemplateSample[] BuildWeightedSamples(Bitmap croppedTemplate, int targetSize)
        {
            using (Bitmap resized = new Bitmap(targetSize, targetSize, PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(resized))
                {
                    g.Clear(Color.Transparent);
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.SmoothingMode = SmoothingMode.HighQuality;

                    double ratio = Math.Min((double)targetSize / croppedTemplate.Width, (double)targetSize / croppedTemplate.Height);
                    int drawW = Math.Max(1, (int)Math.Round(croppedTemplate.Width * ratio));
                    int drawH = Math.Max(1, (int)Math.Round(croppedTemplate.Height * ratio));
                    int ox = (targetSize - drawW) / 2;
                    int oy = (targetSize - drawH) / 2;
                    g.DrawImage(croppedTemplate, ox, oy, drawW, drawH);
                }

                byte[] bytes = CopyBgraBytes(resized);
                int stride = targetSize * 4;
                // 大尺度时采用 2x2 均匀抽样保持实时性能（<40ms）
                int sampleStep = targetSize >= 44 ? 2 : 1;
                List<TemplateSample> list = new List<TemplateSample>((targetSize * targetSize) / (sampleStep * sampleStep));

                for (int y = 0; y < targetSize; y += sampleStep)
                {
                    int row = y * stride;
                    for (int x = 0; x < targetSize; x += sampleStep)
                    {
                        int off = row + x * 4;
                        byte a = bytes[off + 3];
                        if (a < 64) continue; // 忽略透明外缘，自适应任意深色/浅色/毛玻璃 Dock 背景

                        float b = bytes[off];
                        float gVal = bytes[off + 1];
                        float r = bytes[off + 2];

                        // 角标区降权：右上角（常见未读红点/数字角标）及右下角（状态角标）降权至 0.15
                        bool topRightBadge = x >= targetSize * 0.56 && y <= targetSize * 0.44;
                        bool bottomRightBadge = x >= targetSize * 0.68 && y >= targetSize * 0.68;
                        bool inBadge = topRightBadge || bottomRightBadge;
                        float weight = (a / 255.0f) * (inBadge ? 0.15f : 1.0f);
                        bool templateIsRed = (r >= 170f && (r - gVal) >= 55f && (r - b) >= 55f);

                        list.Add(new TemplateSample
                        {
                            Dx = x,
                            Dy = y,
                            R = r,
                            G = gVal,
                            B = b,
                            BaseWeight = weight,
                            InBadgeCorner = inBadge,
                            TemplateIsRed = templateIsRed
                        });
                    }
                }
                return list.ToArray();
            }
        }

        private static double EvaluateAt(byte[] sceneBytes, int sceneStride, int ox, int oy, TemplateSample[] samples, out double znccOut)
        {
            znccOut = 0.0;
            double sumW = 0.0;
            double sumTR = 0.0, sumTG = 0.0, sumTB = 0.0;
            double sumSR = 0.0, sumSG = 0.0, sumSB = 0.0;
            double sumAbsDiff = 0.0;

            int count = samples.Length;
            for (int i = 0; i < count; i++)
            {
                TemplateSample s = samples[i];
                int off = (oy + s.Dy) * sceneStride + (ox + s.Dx) * 4;
                float sb = sceneBytes[off];
                float sg = sceneBytes[off + 1];
                float sr = sceneBytes[off + 2];

                float w = s.BaseWeight;
                // 动态屏蔽角标区叠加的高亮未读红点
                if (s.InBadgeCorner && !s.TemplateIsRed &&
                    sr >= 175f && (sr - sg) >= 65f && (sr - sb) >= 65f)
                {
                    continue;
                }

                sumW += w;
                sumTR += w * s.R;
                sumTG += w * s.G;
                sumTB += w * s.B;
                sumSR += w * sr;
                sumSG += w * sg;
                sumSB += w * sb;
                sumAbsDiff += w * (Math.Abs(sr - s.R) + Math.Abs(sg - s.G) + Math.Abs(sb - s.B));
            }

            if (sumW < 8.0) return 0.0;

            double meanTR = sumTR / sumW, meanTG = sumTG / sumW, meanTB = sumTB / sumW;
            double meanSR = sumSR / sumW, meanSG = sumSG / sumW, meanSB = sumSB / sumW;

            double covR = 0.0, covG = 0.0, covB = 0.0;
            double varTR = 0.0, varTG = 0.0, varTB = 0.0;
            double varSR = 0.0, varSG = 0.0, varSB = 0.0;

            for (int i = 0; i < count; i++)
            {
                TemplateSample s = samples[i];
                int off = (oy + s.Dy) * sceneStride + (ox + s.Dx) * 4;
                float sb = sceneBytes[off];
                float sg = sceneBytes[off + 1];
                float sr = sceneBytes[off + 2];

                float w = s.BaseWeight;
                if (s.InBadgeCorner && !s.TemplateIsRed &&
                    sr >= 175f && (sr - sg) >= 65f && (sr - sb) >= 65f)
                {
                    continue;
                }

                double dtr = s.R - meanTR, dtg = s.G - meanTG, dtb = s.B - meanTB;
                double dsr = sr - meanSR, dsg = sg - meanSG, dsb = sb - meanSB;

                covR += w * dtr * dsr;
                covG += w * dtg * dsg;
                covB += w * dtb * dsb;
                varTR += w * dtr * dtr;
                varTG += w * dtg * dtg;
                varTB += w * dtb * dtb;
                varSR += w * dsr * dsr;
                varSG += w * dsg * dsg;
                varSB += w * dsb * dsb;
            }

            double denomR = Math.Sqrt(varTR * varSR);
            double denomG = Math.Sqrt(varTG * varSG);
            double denomB = Math.Sqrt(varTB * varSB);

            // 使用全通道联合能量向量计算 ZNCC（避免纯绿/纯蓝图标在某一常量通道方差接近 0 导致退化）
            double totalCov = covR + covG + covB;
            double totalVarT = varTR + varTG + varTB;
            double totalVarS = varSR + varSG + varSB;
            if (totalVarT < 25.0 * sumW || totalVarS < 15.0 * sumW) return 0.0;

            double jointZncc = totalCov / Math.Sqrt(totalVarT * totalVarS);
            double chanSum = 0.0;
            int validChans = 0;
            if (denomR > 10.0 * sumW) { chanSum += covR / denomR; validChans++; }
            if (denomG > 10.0 * sumW) { chanSum += covG / denomG; validChans++; }
            if (denomB > 10.0 * sumW) { chanSum += covB / denomB; validChans++; }
            double zncc = validChans > 0 ? (0.5 * jointZncc + 0.5 * (chanSum / validChans)) : jointZncc;

            if (zncc <= 0.0) return 0.0;
            znccOut = zncc;

            double meanAbsDiff = sumAbsDiff / (3.0 * sumW);
            double colorSim = Math.Max(0.0, 1.0 - meanAbsDiff / 255.0);
            return 0.72 * zncc + 0.28 * colorSim;
        }

        /// <summary>
        /// 方案 A 第 4 级正式执行入口：仅在原生任务栏隐藏且为用户主动「打开 &lt;白名单应用&gt;」时调用。
        /// 只截取动态定位的 Lume 通知区条带，纯本地图标匹配，点击后鼠标立即归位，并校验目标进程弹出可见主窗。
        /// </summary>
        public static bool TryActivateFromLumeTray(
            string appNameOrTitle,
            string resolvedExePath,
            LumeDataReader lumeReader,
            out IntPtr activatedHwnd)
        {
            activatedHwnd = IntPtr.Zero;
            if (WindowActivator.IsNativeWindowsTrayVisible()) return false;

            string exePath = ResolveIconExecutablePath(appNameOrTitle, resolvedExePath);
            if (String.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return false;

            LumeBarLayoutConfig cfg = new LumeBarLayoutConfig();
            if (lumeReader != null)
            {
                try { cfg = LumeBarLayoutConfig.FromSnapshot(lumeReader.ReadSnapshot(DateTime.Now, false)); }
                catch { }
            }

            List<LumeBarWindowInfo> bars = EnumerateVisibleLumeWindows();
            List<NotificationSearchRegion> regions = ComputeNotificationRegions(bars, cfg);
            if (regions.Count == 0) return false;

            using (Bitmap iconBmp = ExtractAppIconBitmap(exePath))
            {
                if (iconBmp == null) return false;

                // 第一轮：先扫各通知区优先条带；第二轮：仅对 MenuBar 允许扫整条（严禁对 Dock 扫全条，防止误点左侧固定 .lnk 启动图标）
                for (int pass = 0; pass < 2; pass++)
                {
                    for (int i = 0; i < regions.Count; i++)
                    {
                        NotificationSearchRegion reg = regions[i];
                        if (pass == 1 && !AllowsFullBarFallback(reg)) continue;
                        Rectangle rect = (pass == 0) ? reg.PrimaryStripPx : reg.FullBarRectPx;
                        if (pass == 1 && rect == reg.PrimaryStripPx) continue;
                        if (rect.Width < 16 || rect.Height < 16) continue;

                        IconMatchResult hit = CaptureAndMatchRegion(rect, iconBmp, reg.DpiScale);
                        if (hit != null && hit.Matched)
                        {
                            int clickX = rect.Left + hit.CenterX;
                            int clickY = rect.Top + hit.CenterY;
                            ClickAndRestoreCursor(clickX, clickY);

                            bool ambiguous;
                            if (WindowActivator.WaitForVisibleMainWindow(appNameOrTitle, 1700, out activatedHwnd, out ambiguous))
                            {
                                return true;
                            }
                            if (ambiguous) return false;
                        }
                    }
                }
            }

            return false;
        }

        private static string ResolveIconExecutablePath(string appNameOrTitle, string hintExePath)
        {
            if (!String.IsNullOrWhiteSpace(hintExePath) &&
                hintExePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(hintExePath))
            {
                return hintExePath;
            }

            string[] procNames = WindowActivator.ResolveSingleInstanceProcessNames(appNameOrTitle);
            for (int i = 0; i < procNames.Length; i++)
            {
                try
                {
                    Process[] procs = Process.GetProcessesByName(procNames[i]);
                    for (int p = 0; p < procs.Length; p++)
                    {
                        try
                        {
                            string path = procs[p].MainModule != null ? procs[p].MainModule.FileName : "";
                            if (!String.IsNullOrWhiteSpace(path) && File.Exists(path))
                                return path;
                        }
                        catch { }
                        finally
                        {
                            try { procs[p].Dispose(); } catch { }
                        }
                    }
                }
                catch { }
            }
            return "";
        }

        private static IconMatchResult CaptureAndMatchRegion(Rectangle rectPx, Bitmap templateIcon, double dpiScale)
        {
            try
            {
                using (Bitmap strip = new Bitmap(rectPx.Width, rectPx.Height, PixelFormat.Format32bppArgb))
                {
                    using (Graphics g = Graphics.FromImage(strip))
                    {
                        g.CopyFromScreen(rectPx.Left, rectPx.Top, 0, 0, rectPx.Size, CopyPixelOperation.SourceCopy);
                    }
                    return MatchIconInImage(strip, templateIcon, dpiScale);
                }
            }
            catch
            {
                return null;
            }
        }

        internal static bool AllowsFullBarFallback(NotificationSearchRegion region)
        {
            return region != null && String.Equals(region.Role, "menubar", StringComparison.OrdinalIgnoreCase);
        }

        internal static void ClickAndRestoreCursor(int screenX, int screenY)
        {
            POINT orig;
            bool hasOrig = GetCursorPos(out orig);
            try
            {
                SetCursorPos(screenX, screenY);
                Thread.Sleep(25);
                INPUT[] inputs = new INPUT[2];
                inputs[0].type = INPUT_MOUSE;
                inputs[0].U.mi.dwFlags = MOUSEEVENTF_LEFTDOWN;
                inputs[1].type = INPUT_MOUSE;
                inputs[1].U.mi.dwFlags = MOUSEEVENTF_LEFTUP;
                SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(INPUT)));
                Thread.Sleep(30);
            }
            finally
            {
                if (hasOrig) SetCursorPos(orig.X, orig.Y);
            }
        }

        internal static void DoubleClickAndRestoreCursor(int screenX, int screenY)
        {
            POINT orig;
            bool hasOrig = GetCursorPos(out orig);
            try
            {
                SetCursorPos(screenX, screenY);
                Thread.Sleep(25);
                INPUT[] click = new INPUT[2];
                click[0].type = INPUT_MOUSE;
                click[0].U.mi.dwFlags = MOUSEEVENTF_LEFTDOWN;
                click[1].type = INPUT_MOUSE;
                click[1].U.mi.dwFlags = MOUSEEVENTF_LEFTUP;
                SendInput((uint)click.Length, click, Marshal.SizeOf(typeof(INPUT)));
                Thread.Sleep(45);
                SendInput((uint)click.Length, click, Marshal.SizeOf(typeof(INPUT)));
                Thread.Sleep(30);
            }
            finally
            {
                if (hasOrig) SetCursorPos(orig.X, orig.Y);
            }
        }

        private static Bitmap TightCropByAlpha(Bitmap src)
        {
            using (Bitmap argb = ToArgb32(src))
            {
                int w = argb.Width, h = argb.Height;
                byte[] bytes = CopyBgraBytes(argb);
                int stride = w * 4;
                int minX = w, minY = h, maxX = -1, maxY = -1;
                for (int y = 0; y < h; y++)
                {
                    int row = y * stride;
                    for (int x = 0; x < w; x++)
                    {
                        if (bytes[row + x * 4 + 3] >= 48)
                        {
                            if (x < minX) minX = x;
                            if (x > maxX) maxX = x;
                            if (y < minY) minY = y;
                            if (y > maxY) maxY = y;
                        }
                    }
                }
                if (maxX < minX || maxY < minY) return ToArgb32(src);
                Rectangle crop = new Rectangle(minX, minY, maxX - minX + 1, maxY - minY + 1);
                return argb.Clone(crop, PixelFormat.Format32bppArgb);
            }
        }

        private static Bitmap ToArgb32(Bitmap src)
        {
            Bitmap dst = new Bitmap(src.Width, src.Height, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(dst))
            {
                g.CompositingMode = CompositingMode.SourceCopy;
                g.DrawImage(src, 0, 0, src.Width, src.Height);
            }
            return dst;
        }

        private static byte[] CopyBgraBytes(Bitmap bmp32)
        {
            Rectangle rect = new Rectangle(0, 0, bmp32.Width, bmp32.Height);
            BitmapData data = bmp32.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                int rowBytes = bmp32.Width * 4;
                byte[] output = new byte[rowBytes * bmp32.Height];
                for (int y = 0; y < bmp32.Height; y++)
                {
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), output, y * rowBytes, rowBytes);
                }
                return output;
            }
            finally
            {
                bmp32.UnlockBits(data);
            }
        }
    }
}
