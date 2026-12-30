using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace DesktopAssistant
{
    /// <summary>
    /// 贾维斯右下角按需弹出微玻璃提示/确认浮卡：
    /// - 绝非桌面常驻美化组件：平时彻底隐藏（0 视觉存在感，不占任务栏，不抢打字焦点）；
    /// - 仅在语音唤醒 / 聆听声波 / 思考 / 回复 / 主动提醒 / L2-B 二次确认 / Freefall 执行提示时弹出；
    /// - 停靠主屏工作区右下角，天然避开 Lume 顶部灵动岛与底部 Dock，超时或点击关闭自动隐藏。
    /// </summary>
    public sealed class AssistantPopupCard : IAssistantPopupPresenter
    {
        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int WM_MOUSEACTIVATE = 0x0021;
        private const int MA_NOACTIVATE = 3;

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        private readonly object gate = new object();
        private Thread uiThread;
        private Dispatcher dispatcher;
        private ManualResetEventSlim readySignal;
        private bool disposed;

        // 仅在 STA UI 线程访问
        private Window window;
        private Border cardBorder;
        private Border accentBar;
        private TextBlock badgeText;
        private TextBlock titleText;
        private TextBlock bodyText;
        private TextBlock subText;
        private StackPanel meterPanel;
        private Rectangle[] meterBars;
        private WrapPanel actionPanel;
        private DispatcherTimer hideTimer;
        private ScrollViewer bodyScroll;
        private DateTime expires;
        private bool counting;
        private readonly LumeDataReader reader = new LumeDataReader();
        private DateTime lastLayout;
        private LumeSnapshot layout;

        private string activeConfirmId = "";
        private Action<string, string, string> activeActionCallback;

        public void ShowState(
            string state,
            string title,
            string text,
            string subtext,
            int level,
            int ttlMs,
            string confirmId,
            List<AssistantCardAction> actions,
            Action<string, string, string> onActionResolved)
        {
            if (disposed) throw new ObjectDisposedException("Popup");
            EnsureUiThread();
            Dispatcher d = dispatcher;
            if (d == null || d.HasShutdownStarted) throw new InvalidOperationException("浮卡未就绪");

            List<AssistantCardAction> clonedActions = null;
            if (actions != null && actions.Count > 0)
            {
                clonedActions = new List<AssistantCardAction>(actions.Count);
                for (int i = 0; i < actions.Count && i < 3; i++)
                {
                    if (actions[i] != null && !String.IsNullOrWhiteSpace(actions[i].Label))
                    {
                        clonedActions.Add(new AssistantCardAction
                        {
                            Id = actions[i].Id,
                            Label = actions[i].Label,
                            IsPrimary = actions[i].IsPrimary
                        });
                    }
                }
            }

            d.Invoke(DispatcherPriority.Normal, TimeSpan.FromSeconds(3), new Action(delegate
            {
                RenderOnUi(state, title, text, subtext, level, ttlMs, confirmId, clonedActions, onActionResolved);
                if ((state == "confirm" || state == "executing") && (!window.IsVisible ||
                    !actionPanel.IsVisible || actionPanel.ActualHeight <= 0))
                {
                    HideOnUi();
                    throw new InvalidOperationException("无法显示操作按钮");
                }
            }));
        }

        public void EndActionCard(string id)
        {
            Dispatcher d = dispatcher;
            if (d != null && !d.HasShutdownStarted) d.BeginInvoke(new Action(delegate
            {
                if (activeConfirmId == id) HideOnUi();
            }));
        }

        public void Clear()
        {
            if (disposed) return;
            Dispatcher d = dispatcher;
            if (d == null) return;
            try
            {
                d.BeginInvoke(new Action(HideOnUi));
            }
            catch
            {
            }
        }

        private void EnsureUiThread()
        {
            lock (gate)
            {
                if (disposed || uiThread != null) return;
                readySignal = new ManualResetEventSlim(false);
                uiThread = new Thread(UiThreadProc)
                {
                    IsBackground = true,
                    Name = "JarvisPopupCardUI"
                };
                uiThread.SetApartmentState(ApartmentState.STA);
                uiThread.Start();
            }
            try { readySignal.Wait(2500); } catch { }
        }

        private void UiThreadProc()
        {
            try
            {
                dispatcher = Dispatcher.CurrentDispatcher;
                if (readySignal != null) readySignal.Set();
                Dispatcher.Run();
            }
            catch
            {
                if (readySignal != null) try { readySignal.Set(); } catch { }
            }
            finally
            {
                try
                {
                    if (hideTimer != null) hideTimer.Stop();
                    if (window != null) window.Close();
                }
                catch { }
                window = null;
            }
        }

        private void EnsureWindowCreatedOnUi()
        {
            if (window != null) return;

            window = new Window
            {
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                Topmost = true,
                ShowInTaskbar = false,
                ShowActivated = false,
                ResizeMode = ResizeMode.NoResize,
                SizeToContent = SizeToContent.Height,
                Width = 344
            };

            window.SourceInitialized += delegate
            {
                IntPtr hwnd = new WindowInteropHelper(window).Handle;
                if (hwnd != IntPtr.Zero)
                {
                    int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
                    SetWindowLong(hwnd, GWL_EXSTYLE, ex | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
                    HwndSource src = HwndSource.FromHwnd(hwnd);
                    if (src != null) src.AddHook(WndProcNoActivate);
                }
            };

            cardBorder = new Border
            {
                Margin = new Thickness(10),
                CornerRadius = new CornerRadius(14),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(14, 11, 14, 12),
                Background = CreateGradient("#EE15131E", "#F60D0B14"),
                BorderBrush = new SolidColorBrush(ParseColor("#48E24B5E")),
                Effect = new DropShadowEffect
                {
                    Color = ParseColor("#05030A"),
                    BlurRadius = 18,
                    ShadowDepth = 4,
                    Opacity = 0.62
                }
            };

            Grid root = new Grid();
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            accentBar = new Border
            {
                CornerRadius = new CornerRadius(2),
                Background = new SolidColorBrush(ParseColor("#E24B5E")),
                VerticalAlignment = VerticalAlignment.Stretch
            };
            Grid.SetColumn(accentBar, 0);
            root.Children.Add(accentBar);

            StackPanel content = new StackPanel();
            Grid.SetColumn(content, 2);

            DockPanel header = new DockPanel { LastChildFill = true };

            Button closeBtn = new Button
            {
                Content = "×",
                Width = 22,
                Height = 20,
                Padding = new Thickness(0),
                FontSize = 13,
                Foreground = new SolidColorBrush(ParseColor("#A6A0B8")),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Cursor = System.Windows.Input.Cursors.Hand,
                Focusable = false,
                VerticalAlignment = VerticalAlignment.Top
            };
            closeBtn.Click += delegate
            {
                ResolveActiveConfirm("cancelled", "dismiss");
                HideOnUi();
            };
            DockPanel.SetDock(closeBtn, Dock.Right);
            header.Children.Add(closeBtn);

            StackPanel titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            Border badgePill = new Border
            {
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 1.5, 6, 1.5),
                Margin = new Thickness(0, 0, 7, 0),
                Background = new SolidColorBrush(ParseColor("#2AE24B5E")),
                VerticalAlignment = VerticalAlignment.Center
            };
            badgeText = new TextBlock
            {
                Text = "JARVIS",
                FontSize = 10,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(ParseColor("#F5B7C0"))
            };
            badgePill.Child = badgeText;
            titleRow.Children.Add(badgePill);

            titleText = new TextBlock
            {
                Text = "贾维斯",
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(ParseColor("#F3EFF8")),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 210,
                VerticalAlignment = VerticalAlignment.Center
            };
            titleRow.Children.Add(titleText);
            header.Children.Add(titleRow);
            content.Children.Add(header);

            bodyText = new TextBlock
            {
                Margin = new Thickness(0, 6, 0, 0),
                FontSize = 12.5,
                LineHeight = 18.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(ParseColor("#E4DFEE"))
            };
            bodyScroll = new ScrollViewer { Content = bodyText, Focusable = false,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            content.Children.Add(bodyScroll);

            meterPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 7, 0, 0),
                Height = 16,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed
            };
            meterBars = new Rectangle[9];
            for (int i = 0; i < meterBars.Length; i++)
            {
                Rectangle bar = new Rectangle
                {
                    Width = 3.5,
                    Height = 4,
                    RadiusX = 1.75,
                    RadiusY = 1.75,
                    Margin = new Thickness(0, 0, 4, 0),
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Fill = new SolidColorBrush(ParseColor("#E24B5E"))
                };
                meterBars[i] = bar;
                meterPanel.Children.Add(bar);
            }
            content.Children.Add(meterPanel);

            subText = new TextBlock
            {
                Margin = new Thickness(0, 5, 0, 0),
                FontSize = 11,
                Foreground = new SolidColorBrush(ParseColor("#9C94B0")),
                TextTrimming = TextTrimming.CharacterEllipsis,
                Visibility = Visibility.Collapsed
            };
            content.Children.Add(subText);

            actionPanel = new WrapPanel
            {
                Margin = new Thickness(0, 8, 0, 0),
                Visibility = Visibility.Collapsed
            };
            content.Children.Add(actionPanel);

            root.Children.Add(content);
            cardBorder.Child = root;
            window.Content = cardBorder;

            hideTimer = new DispatcherTimer();
            hideTimer.Tick += delegate
            {
                int left = (int)Math.Ceiling((expires - DateTime.UtcNow).TotalSeconds);
                if (left > 0)
                {
                    if (counting) badgeText.Text = "确认 " + left + "s";
                    return;
                }
                hideTimer.Stop();
                ResolveActiveConfirm("expired", "");
                HideOnUi();
            };
        }

        private void RenderOnUi(
            string state,
            string title,
            string text,
            string subtext,
            int level,
            int ttlMs,
            string confirmId,
            List<AssistantCardAction> actions,
            Action<string, string, string> onActionResolved)
        {
            string st = (state ?? "card").Trim().ToLowerInvariant();
            if (st == "idle" || st == "clear")
            {
                HideOnUi();
                return;
            }

            EnsureWindowCreatedOnUi();

            activeConfirmId = (confirmId ?? "").Trim();
            activeActionCallback = onActionResolved;

            Color accent = ParseColor("#E24B5E");
            string badge = "JARVIS";
            if (st == "confirm")
            {
                accent = ParseColor("#FFB86C");
                badge = "确认";
            }
            else if (st == "listening" || st == "waking")
            {
                accent = ParseColor("#E24B5E");
                badge = "聆听中";
            }
            else if (st == "thinking")
            {
                accent = ParseColor("#8B7BFF");
                badge = "处理中";
            }
            else if (st == "executing")
            {
                accent = ParseColor("#5CE1E6");
                badge = "FREEFALL";
            }

            accentBar.Background = new SolidColorBrush(accent);
            cardBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(110, accent.R, accent.G, accent.B));
            badgeText.Text = badge;
            badgeText.Foreground = new SolidColorBrush(Color.FromRgb(
                (byte)Math.Min(255, accent.R + 40),
                (byte)Math.Min(255, accent.G + 40),
                (byte)Math.Min(255, accent.B + 40)));

            titleText.Text = String.IsNullOrWhiteSpace(title) ? "贾维斯" : title.Trim();
            bodyScroll.MaxHeight = Math.Max(38, Math.Min(240, SystemParameters.WorkArea.Height - 180));
            bodyScroll.ScrollToTop();
            bodyText.Text = text ?? "";
            bodyText.Visibility = String.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;

            if (!String.IsNullOrWhiteSpace(subtext))
            {
                subText.Text = subtext.Trim();
                subText.Visibility = Visibility.Visible;
            }
            else
            {
                subText.Visibility = Visibility.Collapsed;
            }

            if (st == "listening")
            {
                meterPanel.Visibility = Visibility.Visible;
                int clamped = Math.Max(4, Math.Min(100, level));
                double[] weights = new[] { 0.35, 0.58, 0.82, 1.0, 0.9, 0.72, 0.95, 0.62, 0.40 };
                for (int i = 0; i < meterBars.Length; i++)
                {
                    meterBars[i].Height = Math.Max(3.0, Math.Min(15.0, 3.0 + (clamped / 100.0) * 12.0 * weights[i]));
                    meterBars[i].Fill = new SolidColorBrush(accent);
                }
            }
            else
            {
                meterPanel.Visibility = Visibility.Collapsed;
            }

            actionPanel.Children.Clear();
            if (actions != null && actions.Count > 0)
            {
                for (int i = 0; i < actions.Count; i++)
                {
                    AssistantCardAction act = actions[i];
                    Button btn = new Button
                    {
                        Content = act.Label,
                        Margin = new Thickness(0, 0, 7, 0),
                        Padding = new Thickness(10, 4, 10, 4),
                        FontSize = 11.5,
                        Focusable = false,
                        Cursor = System.Windows.Input.Cursors.Hand,
                        Foreground = new SolidColorBrush(act.IsPrimary ? ParseColor("#100D16") : ParseColor("#E8E2F4")),
                        Background = new SolidColorBrush(act.IsPrimary ? accent : ParseColor("#2A2638")),
                        BorderBrush = new SolidColorBrush(act.IsPrimary ? accent : ParseColor("#454058")),
                        BorderThickness = new Thickness(1)
                    };
                    string capturedId = act.Id;
                    string capturedConfirmId = activeConfirmId;
                    btn.Click += delegate
                    {
                        if (capturedConfirmId != activeConfirmId) return;
                        bool isCancelLike =
                            String.Equals(capturedId, "cancel", StringComparison.OrdinalIgnoreCase) ||
                            String.Equals(capturedId, "cancel_task", StringComparison.OrdinalIgnoreCase) ||
                            String.Equals(capturedId, "stop_speech", StringComparison.OrdinalIgnoreCase);
                        string statusVal = isCancelLike ? "cancelled" : "confirmed";
                        if (!String.IsNullOrEmpty(capturedConfirmId) && activeActionCallback != null)
                        {
                            try { activeActionCallback(capturedConfirmId, statusVal, capturedId); } catch { }
                            activeConfirmId = "";
                        }
                        if (String.Equals(capturedId, "stop_speech", StringComparison.OrdinalIgnoreCase))
                        {
                            actionPanel.Children.Clear();
                            actionPanel.Visibility = Visibility.Collapsed;
                            return;
                        }
                        HideOnUi();
                    };
                    actionPanel.Children.Add(btn);
                }
                actionPanel.Visibility = Visibility.Visible;
            }
            else
            {
                actionPanel.Visibility = Visibility.Collapsed;
            }

            window.UpdateLayout();
            PositionBottomRightOnUi();
            if (!window.IsVisible)
            {
                window.Show();
                window.UpdateLayout();
                PositionBottomRightOnUi();
            }

            hideTimer.Stop();
            if (st == "executing" && ttlMs == 0) return;
            counting = st == "confirm";
            expires = DateTime.UtcNow.AddMilliseconds(ttlMs > 0 ? ttlMs : 6000);
            if (counting) badgeText.Text = "确认 " + Math.Ceiling(ttlMs / 1000.0) + "s";
            hideTimer.Interval = TimeSpan.FromMilliseconds(200);
            hideTimer.Start();
        }

        internal static Rect Place(Rect work, double width, double height, double scale,
            IEnumerable<System.Drawing.Rectangle> obstacles)
        {
            var origin = new Rect(Math.Max(work.Left + 12, work.Right - width - 12),
                Math.Max(work.Top + 12, work.Bottom - height - 12), width, height);
            var avoid = new List<Rect>();
            var xs = new List<double> { origin.X };
            var ys = new List<double> { origin.Y };
            foreach (var o in obstacles)
            {
                var bounds = new Rect(o.X / scale, o.Y / scale, o.Width / scale, o.Height / scale);
                if (!work.IntersectsWith(bounds)) continue;
                avoid.Add(bounds);
                xs.Add(bounds.Left - width - 12);
                ys.Add(bounds.Top - height - 12);
            }
            xs.Sort((a,b) => b.CompareTo(a));
            ys.Sort((a,b) => b.CompareTo(a));
            foreach (double y in ys)
            foreach (double x in xs)
            {
                var r = new Rect(x, y, width, height);
                if (x >= work.Left + 12 && y >= work.Top + 12 && work.Contains(r) &&
                    !avoid.Exists(o => o.IntersectsWith(r))) return r;
            }
            return origin;
        }

        private void PositionBottomRightOnUi()
        {
            if (window == null) return;
            var source = PresentationSource.FromVisual(window);
            double scale = source == null ? 1 : source.CompositionTarget.TransformToDevice.M11;
            if (layout == null || (DateTime.UtcNow - lastLayout).TotalSeconds > 5)
            {
                layout = reader.ReadSnapshot(DateTime.Now, false);
                lastLayout = DateTime.UtcNow;
            }
            Rect r = Place(SystemParameters.WorkArea, window.ActualWidth > 10 ? window.ActualWidth : window.Width,
                window.ActualHeight > 10 ? window.ActualHeight : 116, scale, layout.WidgetBounds);
            window.Left = r.X;
            window.Top = r.Y;
        }

        private void ResolveActiveConfirm(string status, string actionId)
        {
            if (!String.IsNullOrEmpty(activeConfirmId) && activeActionCallback != null)
            {
                string cid = activeConfirmId;
                Action<string, string, string> cb = activeActionCallback;
                activeConfirmId = "";
                try { cb(cid, status, actionId); } catch { }
            }
        }

        private void HideOnUi()
        {
            if (hideTimer != null) hideTimer.Stop();
            activeConfirmId = "";
            activeActionCallback = null;
            if (bodyText != null) bodyText.Text = "";
            if (actionPanel != null) actionPanel.Children.Clear();
            if (window != null && window.IsVisible)
            {
                window.Hide();
            }
        }

        private static IntPtr WndProcNoActivate(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_MOUSEACTIVATE)
            {
                handled = true;
                return new IntPtr(MA_NOACTIVATE);
            }
            return IntPtr.Zero;
        }

        private static LinearGradientBrush CreateGradient(string topHex, string bottomHex)
        {
            return new LinearGradientBrush(ParseColor(topHex), ParseColor(bottomHex), 90.0);
        }

        private static Color ParseColor(string hex)
        {
            return (Color)ColorConverter.ConvertFromString(hex);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            Dispatcher d = dispatcher;
            dispatcher = null;
            if (d != null)
            {
                try { d.BeginInvokeShutdown(DispatcherPriority.Normal); } catch { }
            }
            if (readySignal != null)
            {
                try { readySignal.Dispose(); } catch { }
                readySignal = null;
            }
        }
    }
}
