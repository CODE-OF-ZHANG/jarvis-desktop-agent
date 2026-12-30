using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Forms;

namespace DesktopAssistant
{
    public sealed class ScreenRect
    {
        public int Left { get; set; }
        public int Top { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }

        public int Right { get { return Left + Width; } }
        public int Bottom { get { return Top + Height; } }

        public ScreenRect() { }
        public ScreenRect(int left, int top, int width, int height)
        {
            Left = left;
            Top = top;
            Width = width;
            Height = height;
        }

        public Rectangle ToDrawingRect()
        {
            return new Rectangle(Left, Top, Width, Height);
        }

        public override string ToString()
        {
            return String.Format("({0},{1},{2}x{3})", Left, Top, Width, Height);
        }
    }

    public sealed class UiaMarkItem
    {
        public int MarkId { get; set; }
        public string Name { get; set; }
        public string ControlType { get; set; }
        public ScreenRect ScreenBounds { get; set; }
        public double DistanceToCursor { get; set; }

        public UiaMarkItem()
        {
            Name = "";
            ControlType = "";
            ScreenBounds = new ScreenRect();
        }
    }

    public sealed class ScreenCaptureResult
    {
        public ScreenRect MonitorBounds { get; set; }
        public double DpiScale { get; set; }
        public int CursorScreenX { get; set; }
        public int CursorScreenY { get; set; }
        public string ForegroundWindowTitle { get; set; }
        public IntPtr ForegroundHwnd { get; set; }
        internal bool SafeFrame { get; set; }
        internal bool UploadApproved { get; set; }
        public int RedactedWindowCount { get; set; }
        public long UiaElapsedMs { get; set; }
        public long TotalCaptureMs { get; set; }
        public List<UiaMarkItem> Marks { get; set; }
        public byte[] AnnotatedJpegBytes { get; set; }
        public int AnnotatedWidth { get; set; }
        public int AnnotatedHeight { get; set; }

        public ScreenCaptureResult()
        {
            MonitorBounds = new ScreenRect();
            DpiScale = 1.0;
            ForegroundWindowTitle = "";
            ForegroundHwnd = IntPtr.Zero;
            Marks = new List<UiaMarkItem>();
            AnnotatedJpegBytes = new byte[0];
        }

        /// <summary>
        /// 截屏纯内存用完即焚：立即覆写并释放图像缓冲，绝不驻留内存或落盘。
        /// </summary>
        public void ClearImageBuffer()
        {
            if (AnnotatedJpegBytes != null && AnnotatedJpegBytes.Length > 0)
            {
                Array.Clear(AnnotatedJpegBytes, 0, AnnotatedJpegBytes.Length);
                AnnotatedJpegBytes = new byte[0];
            }
        }
    }

    /// <summary>
    /// 按需单帧屏幕采集 + 密码管理器自动遮黑 + UIA Set-of-Mark (最多 40 控件 / 250ms 超时) + 0..1000 归一化网格。
    /// </summary>
    public static class ScreenCapture
    {
        public const int MaxUiaMarks = 40;
        public const int UiaTimeoutMs = 250;
        public const int MaxAnnotatedEdge = 1280;

        private static readonly string[] PasswordManagerTokens = new[]
        {
            "1password", "bitwarden", "keepass", "keepassxc", "lastpass",
            "enpass", "dashlane", "roboform", "nordpass", "protonpass",
            "密码管理器", "密码库"
        };

        private static readonly HashSet<ControlType> InteractiveTypes = new HashSet<ControlType>
        {
            ControlType.Button,
            ControlType.MenuItem,
            ControlType.Hyperlink,
            ControlType.Edit,
            ControlType.CheckBox,
            ControlType.RadioButton,
            ControlType.TabItem,
            ControlType.ComboBox,
            ControlType.ListItem,
            ControlType.TreeItem,
            ControlType.SplitButton
        };

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

        [DllImport("shcore.dll")]
        private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

        public static bool IsSensitiveWindow(string processName, string windowTitle)
        {
            string p = (processName ?? "").ToLowerInvariant();
            string t = (windowTitle ?? "").ToLowerInvariant();
            for (int i = 0; i < PasswordManagerTokens.Length; i++)
            {
                string tok = PasswordManagerTokens[i];
                if (p.Contains(tok) || t.Contains(tok)) return true;
            }
            return false;
        }

        public static ScreenRect NormalizedBboxToScreenRect(int[] bbox1000, ScreenRect monitorBounds)
        {
            if (bbox1000 == null || bbox1000.Length < 4 || monitorBounds == null)
                return null;

            int x1 = Clamp(bbox1000[0], 0, 1000);
            int y1 = Clamp(bbox1000[1], 0, 1000);
            int x2 = Clamp(bbox1000[2], 0, 1000);
            int y2 = Clamp(bbox1000[3], 0, 1000);
            if (x2 < x1) { int tmp = x1; x1 = x2; x2 = tmp; }
            if (y2 < y1) { int tmp = y1; y1 = y2; y2 = tmp; }

            int left = monitorBounds.Left + (int)Math.Round(monitorBounds.Width * (x1 / 1000.0));
            int top = monitorBounds.Top + (int)Math.Round(monitorBounds.Height * (y1 / 1000.0));
            int right = monitorBounds.Left + (int)Math.Round(monitorBounds.Width * (x2 / 1000.0));
            int bottom = monitorBounds.Top + (int)Math.Round(monitorBounds.Height * (y2 / 1000.0));

            int width = Math.Max(4, right - left);
            int height = Math.Max(4, bottom - top);
            return new ScreenRect(left, top, width, height);
        }

        public static ScreenRect ResolveTargetRect(VisionLocateResult locate, ScreenCaptureResult capture)
        {
            if (locate == null || capture == null) return null;

            if (String.Equals(locate.TargetType, "uia_mark", StringComparison.OrdinalIgnoreCase) &&
                locate.MarkId > 0)
            {
                for (int i = 0; i < capture.Marks.Count; i++)
                {
                    if (capture.Marks[i].MarkId == locate.MarkId)
                        return capture.Marks[i].ScreenBounds;
                }
            }

            if (locate.Bbox != null && locate.Bbox.Length == 4)
            {
                return NormalizedBboxToScreenRect(locate.Bbox, capture.MonitorBounds);
            }

            return null;
        }

        // 仅取显示器几何信息和前台句柄，演示模式不读窗口标题、不枚举控件、不截屏。
        internal static ScreenCaptureResult GetDisplayContext(bool useForegroundMonitor)
        {
            ScreenCaptureResult result = new ScreenCaptureResult();

            POINT cursorPt;
            GetCursorPos(out cursorPt);
            result.CursorScreenX = cursorPt.X;
            result.CursorScreenY = cursorPt.Y;

            IntPtr fgHwnd = GetForegroundWindow();
            result.ForegroundHwnd = fgHwnd;

            Screen targetScreen = Screen.FromPoint(new System.Drawing.Point(cursorPt.X, cursorPt.Y));
            if (useForegroundMonitor && fgHwnd != IntPtr.Zero)
            {
                RECT fgRect;
                if (GetWindowRect(fgHwnd, out fgRect) && (fgRect.Right - fgRect.Left) > 20 && (fgRect.Bottom - fgRect.Top) > 20)
                {
                    int cx = (fgRect.Left + fgRect.Right) / 2;
                    int cy = (fgRect.Top + fgRect.Bottom) / 2;
                    targetScreen = Screen.FromPoint(new System.Drawing.Point(cx, cy));
                }
            }

            Rectangle monRect = targetScreen.Bounds;
            result.MonitorBounds = new ScreenRect(monRect.Left, monRect.Top, monRect.Width, monRect.Height);
            POINT monCenter = new POINT { X = monRect.Left + monRect.Width / 2, Y = monRect.Top + monRect.Height / 2 };
            result.DpiScale = ReadDpiScale(IntPtr.Zero, monCenter);
            return result;
        }

        internal static bool AllowedWindow(IntPtr handle, AutomationElement root)
        {
            if (handle == IntPtr.Zero || root == null || root.Current.IsPassword) return false;
            string app = ReadProcessName(handle);
            string title = ReadWindowTitle(handle);
            if (String.IsNullOrWhiteSpace(app) || AssistantPaths.RestrictedName(app) ||
                IsSensitiveWindow(app, title) || PrivateAnalysis.Sensitive(title) ||
                System.Text.RegularExpressions.Regex.IsMatch(app, @"(?i)^(wechat|weixin|qq|desktopassistant|credentialui.*)$")) return false;
            return root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.IsPasswordProperty, true)) == null;
        }

        internal static void MaskOutside(Graphics g, Rectangle bounds, Rectangle allowed)
        {
            using (var mask = new Region(bounds))
            {
                mask.Exclude(allowed);
                g.FillRegion(Brushes.Black, mask);
            }
        }

        public static ScreenCaptureResult CaptureActiveScreen()
        {
            Stopwatch totalSw = Stopwatch.StartNew();
            ScreenCaptureResult result = GetDisplayContext(true);
            var hwnd = result.ForegroundHwnd;
            var root = AutomationElement.FromHandle(hwnd);
            if (!AllowedWindow(hwnd, root)) throw new InvalidOperationException("前台窗口可能包含敏感信息，未采集。");
            Rectangle monRect = result.MonitorBounds.ToDrawingRect();
            Stopwatch uiaSw = Stopwatch.StartNew();
            var target = AutomationElement.FromPoint(new System.Windows.Point(result.CursorScreenX, result.CursorScreenY));
            if (target == null || target.Current.IsPassword || target.Current.ProcessId != root.Current.ProcessId ||
                PrivateAnalysis.Sensitive(target.Current.Name) ||
                !(InteractiveTypes.Contains(target.Current.ControlType) || target.Current.ControlType == ControlType.Text) ||
                target.Current.ControlType == ControlType.Edit)
                throw new InvalidOperationException("无法隔离目标。请指向前台窗口的非敏感按钮或短文本。");
            var box = target.Current.BoundingRectangle;
            if (box.IsEmpty || box.Width < 3 || box.Height < 3 || box.Width > 1100 || box.Height > 480)
                throw new InvalidOperationException("目标控件范围无法安全确认。");
            var allowed = Rectangle.Intersect(monRect, Rectangle.FromLTRB((int)Math.Ceiling(box.Left), (int)Math.Ceiling(box.Top),
                (int)box.Right, (int)box.Bottom));
            if (!allowed.Contains(result.CursorScreenX, result.CursorScreenY) || !Unobscured(hwnd, allowed))
                throw new InvalidOperationException("目标区域被遮挡或已移动。");
            result.Marks.Add(new UiaMarkItem { MarkId = 1, ControlType = target.Current.ControlType.ProgrammaticName,
                ScreenBounds = new ScreenRect(allowed.Left, allowed.Top, allowed.Width, allowed.Height) });
            result.RedactedWindowCount = 1;
            result.UiaElapsedMs = uiaSw.ElapsedMilliseconds;
            using (Bitmap rawBmp = new Bitmap(monRect.Width, monRect.Height, PixelFormat.Format24bppRgb))
            {
                using (Graphics g = Graphics.FromImage(rawBmp))
                {
                    var local = new Rectangle(allowed.Left - monRect.Left, allowed.Top - monRect.Top, allowed.Width, allowed.Height);
                    MaskOutside(g, new Rectangle(0, 0, rawBmp.Width, rawBmp.Height), local);
                    g.CopyFromScreen(allowed.Left, allowed.Top, local.Left, local.Top, allowed.Size, CopyPixelOperation.SourceCopy);
                    if (!Unobscured(hwnd, allowed) || !AllowedWindow(hwnd, root) || target.Current.BoundingRectangle != box ||
                        target.Current.IsPassword || PrivateAnalysis.Sensitive(target.Current.Name))
                        throw new InvalidOperationException("画面已变化，已丢弃。");
                    result.SafeFrame = true;
                }

                // 缩放并绘制 UIA Set-of-Mark + 0..1000 归一化坐标标尺 + 鼠标十字星
                double scale = 1.0;
                int maxDim = Math.Max(rawBmp.Width, rawBmp.Height);
                if (maxDim > MaxAnnotatedEdge)
                    scale = (double)MaxAnnotatedEdge / maxDim;

                int outW = Math.Max(1, (int)Math.Round(rawBmp.Width * scale));
                int outH = Math.Max(1, (int)Math.Round(rawBmp.Height * scale));
                result.AnnotatedWidth = outW;
                result.AnnotatedHeight = outH;

                using (Bitmap annotated = new Bitmap(outW, outH, PixelFormat.Format24bppRgb))
                {
                    using (Graphics g = Graphics.FromImage(annotated))
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.DrawImage(rawBmp, 0, 0, outW, outH);

                        DrawNormalizedGrid(g, outW, outH);
                        DrawUiaMarks(g, result.Marks, monRect, scale);
                        DrawCursorCrosshair(g, result.CursorScreenX - monRect.Left, result.CursorScreenY - monRect.Top, scale, outW, outH);
                    }
                    result.AnnotatedJpegBytes = EncodeJpeg(annotated, 85L);
                }
            }

            totalSw.Stop();
            result.TotalCaptureMs = totalSw.ElapsedMilliseconds;
            return result;
        }

        public static string SaveVerificationOverlay(
            ScreenCaptureResult capture,
            VisionLocateResult locate,
            ScreenRect resolvedRect,
            string debugDir)
        {
            if (capture == null || capture.AnnotatedJpegBytes == null || capture.AnnotatedJpegBytes.Length == 0)
                return "";

            AssistantPaths.RequireWritable(debugDir);
            Directory.CreateDirectory(debugDir);
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string inputPath = Path.Combine(debugDir, "vision_input_" + stamp + ".jpg");
            SettingsStore.WriteAllBytesAtomic(inputPath, capture.AnnotatedJpegBytes);

            if (locate == null || resolvedRect == null) return inputPath;

            string overlayPath = Path.Combine(debugDir, "vision_result_" + stamp + ".png");
            using (MemoryStream ms = new MemoryStream(capture.AnnotatedJpegBytes))
            using (Bitmap bmp = new Bitmap(ms))
            {
                double sx = (double)bmp.Width / Math.Max(1, capture.MonitorBounds.Width);
                double sy = (double)bmp.Height / Math.Max(1, capture.MonitorBounds.Height);
                float rx = (float)((resolvedRect.Left - capture.MonitorBounds.Left) * sx);
                float ry = (float)((resolvedRect.Top - capture.MonitorBounds.Top) * sy);
                float rw = (float)(resolvedRect.Width * sx);
                float rh = (float)(resolvedRect.Height * sy);

                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    using (Pen crimsonPen = new Pen(Color.FromArgb(245, 224, 72, 90), 3.5f))
                    using (SolidBrush cardBg = new SolidBrush(Color.FromArgb(225, 16, 18, 22)))
                    using (SolidBrush textBrush = new SolidBrush(Color.FromArgb(245, 230, 237, 242)))
                    using (Font titleFont = new Font("Microsoft YaHei UI", 11f, System.Drawing.FontStyle.Bold))
                    {
                        g.DrawRectangle(crimsonPen, rx, ry, rw, rh);
                        string label = String.Format("[{0}] {1}",
                            locate.TargetType == "uia_mark" ? ("#" + locate.MarkId) : "bbox",
                            locate.Title ?? "");
                        SizeF sz = g.MeasureString(label, titleFont);
                        float bx = Math.Max(4f, Math.Min(bmp.Width - sz.Width - 16f, rx));
                        float by = ry >= sz.Height + 16f ? (ry - sz.Height - 12f) : (ry + rh + 6f);
                        g.FillRectangle(cardBg, bx, by, sz.Width + 12f, sz.Height + 8f);
                        g.DrawRectangle(crimsonPen, bx, by, sz.Width + 12f, sz.Height + 8f);
                        g.DrawString(label, titleFont, textBrush, bx + 6f, by + 4f);
                    }
                }
                using (var encoded = new MemoryStream())
                {
                    bmp.Save(encoded, ImageFormat.Png);
                    SettingsStore.WriteAllBytesAtomic(overlayPath, encoded.ToArray());
                }
            }
            return overlayPath;
        }

        private static bool Unobscured(IntPtr hwnd, Rectangle area)
        {
            if (GetForegroundWindow() != hwnd) return false;
            bool found = false;
            EnumWindows(delegate(IntPtr top, IntPtr data)
            {
                if (top == hwnd) { found = true; return false; }
                RECT rect;
                if (!IsWindowVisible(top) || IsIconic(top)) return true;
                return GetWindowRect(top, out rect) &&
                    !area.IntersectsWith(Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom));
            }, IntPtr.Zero);
            return found;
        }

        private static List<UiaMarkItem> CollectUiaMarks(
            IntPtr fgHwnd,
            Rectangle monitorRect,
            int cursorX,
            int cursorY,
            List<Rectangle> redactedRects)
        {
            List<UiaMarkItem> candidates = new List<UiaMarkItem>();
            Stopwatch sw = Stopwatch.StartNew();

            AutomationElement root = null;
            try
            {
                if (fgHwnd != IntPtr.Zero) root = AutomationElement.FromHandle(fgHwnd);
            }
            catch
            {
            }

            if (root != null)
            {
                TraverseUiaSubtree(root, monitorRect, cursorX, cursorY, redactedRects, sw, candidates);
            }

            // 前台窗句柄为空或未检出控件时，用鼠标命中元素上溯其窗口作为兜底（共享 250ms 预算）
            if (candidates.Count == 0 && sw.ElapsedMilliseconds < UiaTimeoutMs - 30)
            {
                try
                {
                    AutomationElement hit = AutomationElement.FromPoint(new System.Windows.Point(cursorX, cursorY));
                    AutomationElement winRoot = FindTopWindowAncestor(hit);
                    if (winRoot != null && (root == null || !winRoot.Equals(root)))
                    {
                        TraverseUiaSubtree(winRoot, monitorRect, cursorX, cursorY, redactedRects, sw, candidates);
                    }
                }
                catch
                {
                }
            }

            // 优先保留离鼠标最近的前 40 个控件，再按阅读顺序编号 [1..N]
            List<UiaMarkItem> selected = candidates
                .OrderBy(c => c.DistanceToCursor)
                .Take(MaxUiaMarks)
                .OrderBy(c => c.ScreenBounds.Top / 24)
                .ThenBy(c => c.ScreenBounds.Left)
                .ToList();

            for (int i = 0; i < selected.Count; i++)
                selected[i].MarkId = i + 1;

            return selected;
        }

        private static AutomationElement FindTopWindowAncestor(AutomationElement el)
        {
            if (el == null) return null;
            TreeWalker walker = TreeWalker.ControlViewWalker;
            AutomationElement cur = el;
            AutomationElement desktop = AutomationElement.RootElement;
            int depth = 0;
            while (cur != null && depth < 16)
            {
                try
                {
                    AutomationElement parent = walker.GetParent(cur);
                    if (parent == null || parent.Equals(desktop)) return cur;
                    cur = parent;
                }
                catch
                {
                    return cur;
                }
                depth++;
            }
            return cur;
        }

        private static void TraverseUiaSubtree(
            AutomationElement root,
            Rectangle monitorRect,
            int cursorX,
            int cursorY,
            List<Rectangle> redactedRects,
            Stopwatch sw,
            List<UiaMarkItem> candidates)
        {
            try
            {
                Queue<AutomationElement> queue = new Queue<AutomationElement>();
                queue.Enqueue(root);
                TreeWalker walker = TreeWalker.ControlViewWalker;
                int visited = 0;

                while (queue.Count > 0 && sw.ElapsedMilliseconds < UiaTimeoutMs && visited < 600)
                {
                    AutomationElement el = queue.Dequeue();
                    visited++;

                    try
                    {
                        AutomationElement.AutomationElementInformation cur = el.Current;
                        if (cur.IsOffscreen) continue;

                        Rect bounds = cur.BoundingRectangle;
                        if (!bounds.IsEmpty &&
                            !Double.IsInfinity(bounds.Width) && !Double.IsInfinity(bounds.Height) &&
                            bounds.Width >= 8 && bounds.Height >= 8 &&
                            bounds.Width < monitorRect.Width * 0.92 &&
                            bounds.Height < monitorRect.Height * 0.92)
                        {
                            Rectangle r = new Rectangle(
                                (int)Math.Round(bounds.Left),
                                (int)Math.Round(bounds.Top),
                                (int)Math.Round(bounds.Width),
                                (int)Math.Round(bounds.Height));

                            Rectangle inter = Rectangle.Intersect(monitorRect, r);
                            if (inter.Width >= 8 && inter.Height >= 8 && !IntersectsAny(inter, redactedRects))
                            {
                                ControlType ct = cur.ControlType;
                                if (ct != null && InteractiveTypes.Contains(ct))
                                {
                                    double cx = inter.Left + inter.Width * 0.5;
                                    double cy = inter.Top + inter.Height * 0.5;
                                    double dist = Math.Sqrt((cx - cursorX) * (cx - cursorX) + (cy - cursorY) * (cy - cursorY));
                                    candidates.Add(new UiaMarkItem
                                    {
                                        Name = (cur.Name ?? "").Trim(),
                                        ControlType = ct.ProgrammaticName.Replace("ControlType.", ""),
                                        ScreenBounds = new ScreenRect(inter.Left, inter.Top, inter.Width, inter.Height),
                                        DistanceToCursor = Math.Round(dist, 1)
                                    });
                                }
                            }
                        }

                        AutomationElement child = walker.GetFirstChild(el);
                        int childCount = 0;
                        while (child != null && sw.ElapsedMilliseconds < UiaTimeoutMs && childCount < 60)
                        {
                            queue.Enqueue(child);
                            child = walker.GetNextSibling(child);
                            childCount++;
                        }
                    }
                    catch
                    {
                        // 某些动态关闭/跨权限控件会抛 ElementNotAvailableException，安全跳过
                    }
                }
            }
            catch
            {
            }
        }

        private static bool IntersectsAny(Rectangle r, List<Rectangle> list)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (r.IntersectsWith(list[i])) return true;
            }
            return false;
        }

        private static void DrawNormalizedGrid(Graphics g, int w, int h)
        {
            using (Pen gridPen = new Pen(Color.FromArgb(55, 255, 255, 255), 1f))
            using (Font tickFont = new Font("Consolas", 8f, System.Drawing.FontStyle.Bold))
            using (SolidBrush tickBg = new SolidBrush(Color.FromArgb(140, 12, 16, 20)))
            using (SolidBrush tickFg = new SolidBrush(Color.FromArgb(220, 230, 237, 242)))
            {
                gridPen.DashStyle = DashStyle.Dot;
                for (int norm = 100; norm < 1000; norm += 100)
                {
                    float x = w * (norm / 1000f);
                    float y = h * (norm / 1000f);
                    g.DrawLine(gridPen, x, 0, x, h);
                    g.DrawLine(gridPen, 0, y, w, y);

                    string txt = norm.ToString();
                    g.FillRectangle(tickBg, x + 2, 2, 26, 13);
                    g.DrawString(txt, tickFont, tickFg, x + 3, 2);
                    g.FillRectangle(tickBg, 2, y + 2, 26, 13);
                    g.DrawString(txt, tickFont, tickFg, 3, y + 2);
                }
            }
        }

        private static void DrawUiaMarks(Graphics g, List<UiaMarkItem> marks, Rectangle monRect, double scale)
        {
            using (Pen boxPen = new Pen(Color.FromArgb(220, 0, 224, 208), 1.6f))
            using (SolidBrush badgeBg = new SolidBrush(Color.FromArgb(225, 18, 22, 28)))
            using (SolidBrush badgeFg = new SolidBrush(Color.FromArgb(255, 120, 255, 240)))
            using (Font badgeFont = new Font("Consolas", 8.5f, System.Drawing.FontStyle.Bold))
            {
                foreach (UiaMarkItem item in marks)
                {
                    float x = (float)((item.ScreenBounds.Left - monRect.Left) * scale);
                    float y = (float)((item.ScreenBounds.Top - monRect.Top) * scale);
                    float w = (float)(item.ScreenBounds.Width * scale);
                    float h = (float)(item.ScreenBounds.Height * scale);
                    g.DrawRectangle(boxPen, x, y, w, h);

                    string tag = item.MarkId.ToString();
                    float bw = tag.Length == 1 ? 15f : 21f;
                    float bh = 14f;
                    float by = y >= bh ? (y - bh) : y;
                    g.FillRectangle(badgeBg, x, by, bw, bh);
                    g.DrawRectangle(boxPen, x, by, bw, bh);
                    g.DrawString(tag, badgeFont, badgeFg, x + 2f, by + 1f);
                }
            }
        }

        private static void DrawCursorCrosshair(Graphics g, int relX, int relY, double scale, int outW, int outH)
        {
            if (relX < 0 || relY < 0) return;
            float cx = (float)(relX * scale);
            float cy = (float)(relY * scale);
            if (cx < 0 || cy < 0 || cx > outW || cy > outH) return;

            using (Pen p = new Pen(Color.FromArgb(245, 255, 140, 0), 2f))
            {
                g.DrawEllipse(p, cx - 8, cy - 8, 16, 16);
                g.DrawLine(p, cx - 14, cy, cx + 14, cy);
                g.DrawLine(p, cx, cy - 14, cx, cy + 14);
            }
        }

        private static byte[] EncodeJpeg(Bitmap bmp, long quality)
        {
            ImageCodecInfo jpegCodec = null;
            ImageCodecInfo[] codecs = ImageCodecInfo.GetImageEncoders();
            for (int i = 0; i < codecs.Length; i++)
            {
                if (codecs[i].FormatID == ImageFormat.Jpeg.Guid)
                {
                    jpegCodec = codecs[i];
                    break;
                }
            }

            using (MemoryStream ms = new MemoryStream())
            {
                if (jpegCodec != null)
                {
                    EncoderParameters ep = new EncoderParameters(1);
                    ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
                    bmp.Save(ms, jpegCodec, ep);
                }
                else
                {
                    bmp.Save(ms, ImageFormat.Jpeg);
                }
                return ms.ToArray();
            }
        }

        private static string ReadWindowTitle(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero) return "";
            StringBuilder sb = new StringBuilder(256);
            GetWindowText(hWnd, sb, sb.Capacity);
            return sb.ToString();
        }

        private static string ReadProcessName(IntPtr hWnd)
        {
            try
            {
                uint pid;
                GetWindowThreadProcessId(hWnd, out pid);
                if (pid == 0) return "";
                using (Process p = Process.GetProcessById((int)pid))
                {
                    return p.ProcessName ?? "";
                }
            }
            catch
            {
                return "";
            }
        }

        private static double ReadDpiScale(IntPtr hWnd, POINT cursorPt)
        {
            try
            {
                if (hWnd != IntPtr.Zero)
                {
                    uint dpi = GetDpiForWindow(hWnd);
                    if (dpi >= 72) return dpi / 96.0;
                }
                IntPtr hMon = MonitorFromPoint(cursorPt, 2); // MONITOR_DEFAULTTONEAREST
                if (hMon != IntPtr.Zero)
                {
                    uint dx, dy;
                    if (GetDpiForMonitor(hMon, 0, out dx, out dy) == 0 && dx >= 72)
                        return dx / 96.0;
                }
            }
            catch
            {
            }
            return 1.0;
        }

        private static int Clamp(int v, int min, int max)
        {
            if (v < min) return min;
            if (v > max) return max;
            return v;
        }
    }
}
