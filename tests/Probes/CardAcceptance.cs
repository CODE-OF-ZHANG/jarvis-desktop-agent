using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace DesktopAssistant
{
    // 单独用 /main:DesktopAssistant.CardAcceptance 编译。只检查同一进程创建的临时输入框和浮卡。
    internal static class CardAcceptance
    {
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hwnd, int index);
        [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(System.Drawing.Point pt);
        private static T Field<T>(AssistantPopupCard card, string name)
        {
            return (T)typeof(AssistantPopupCard).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(card);
        }

        private static void Check(bool valid, string label)
        {
            if (!valid) throw new InvalidOperationException(label);
        }

        private static void OnCard(AssistantPopupCard card, Action inspect)
        {
            Exception failure = null;
            Field<Dispatcher>(card, "dispatcher").Invoke(DispatcherPriority.ApplicationIdle, TimeSpan.FromSeconds(3),
                new Action(delegate { try { inspect(); } catch (Exception ex) { failure = ex; } }));
            if (failure != null) throw failure;
        }

        private static Button Inspect(AssistantPopupCard card, string id, string primary)
        {
            Button button = null;
            OnCard(card, delegate
            {
                Window w = Field<Window>(card, "window");
                w.UpdateLayout();
                IntPtr hwnd = new WindowInteropHelper(w).Handle;
                var scroll = Field<ScrollViewer>(card, "bodyScroll");
                var panel = Field<WrapPanel>(card, "actionPanel");
                Check(Field<string>(card, "activeConfirmId") == id, "active card id mismatch");
                Check(w.IsVisible && !w.IsActive && (GetWindowLong(hwnd, -20) & 0x08000000) != 0, "unexpected activation");
                var rect = new Rect(w.Left, w.Top, w.ActualWidth, w.ActualHeight);
                Check(SystemParameters.WorkArea.Contains(rect), "card outside work area " + rect);
                Check(scroll.ScrollableHeight > 0 && scroll.ViewportHeight >= 36, "long content not scrollable");
                if (primary != null)
                {
                    Check(panel.IsVisible && panel.Children.Count == 2, "buttons missing");
                    foreach (Button b in panel.Children)
                    {
                        var bounds = b.TransformToAncestor(w).TransformBounds(new Rect(b.RenderSize));
                        Check(b.IsEnabled && b.IsVisible && bounds.Width > 20 && bounds.Height > 10 &&
                            new Rect(w.RenderSize).Contains(bounds), "clipped button " + b.Content);
                        var center = b.PointToScreen(new Point(b.ActualWidth / 2, b.ActualHeight / 2));
                        Check(WindowFromPoint(new System.Drawing.Point((int)center.X, (int)center.Y)) == hwnd,
                            "occluded button " + b.Content);
                        if (String.Equals(primary, b.Content)) button = b;
                    }
                    Check(button != null, "incorrect task button");
                }
                Console.WriteLine("[PASS] V4 {0} bounds {1} scroll {2:0} buttons {3}", primary ?? "long text", rect,
                    scroll.ScrollableHeight, panel.Children.Count);
            });
            return button;
        }

        [STAThread]
        private static int Main()
        {
            Console.OutputEncoding = Encoding.UTF8;
            try
            {
                using (var editor = new Forms.Form { Text = "Assistant V4 · 临时输入框", Width = 420, Height = 110,
                    StartPosition = Forms.FormStartPosition.Manual, Left = 96, Top = 160 })
                using (var input = new Forms.TextBox { Dock = Forms.DockStyle.Fill, Multiline = true, Text = "V4 合成文字" })
                using (var card = new AssistantPopupCard())
                using (var bridge = new LocalDesktopBridge(card))
                {
                    editor.Controls.Add(input);
                    editor.Show();
                    Forms.Application.DoEvents();
                    editor.Activate();
                    if (GetForegroundWindow() != editor.Handle)
                        WindowActivator.ForceActivateWindow(editor.Handle);
                    input.Focus();
                    input.Select(1, 2);
                    Forms.Application.DoEvents();
                    bool ownsFocus = GetForegroundWindow() == editor.Handle;
                    IntPtr before = GetForegroundWindow();
                    Action verifyFocus = delegate
                    {
                        Forms.Application.DoEvents();
                        Check(GetForegroundWindow() == before, "foreground changed (editor initially foreground: " + ownsFocus + ")");
                        Check(!ownsFocus || input.Focused, "editor lost text box focus");
                        Check(input.SelectionStart == 1 && input.SelectionLength == 2, "editor selection changed");
                    };
                    string longText = String.Concat(Enumerable.Repeat("本地模拟内容，检查长正文和停止按钮是否都可见。\r\n", 80));
                    Check(bridge.SetAssistantState("card", "验收 · 长文本", longText, "", 0, 10000, false, "", null, false).Ok,
                        "long card unavailable");
                    Inspect(card, "", null);
                    verifyFocus();
                    Button old = null;
                    foreach (string id in new[] { "confirm", "executing" })
                    {
                        string action = id == "confirm" ? "模拟确认" : "停止";
                        var choices = new List<AssistantCardAction> { new AssistantCardAction { Id = "test", Label = action, IsPrimary = true },
                            new AssistantCardAction { Id = "cancel", Label = "取消模拟" } };
                        Check(bridge.SetAssistantState(id, "验收 · 无真实操作", longText, "模拟数据", 0, id == "confirm" ? 15000 : 0,
                            false, id, choices, false).Ok, "exclusive card unavailable");
                        Check(!bridge.SetAssistantState("card", "专注完成", "模拟提醒", "", 0, 500, false, "", null, false).Ok &&
                            !bridge.ClearAssistantState(null, false).Ok, "normal notification replaced task");
                        if (old != null)
                        {
                            bridge.EndActionCard("confirm");
                            card.EndActionCard("confirm");
                            OnCard(card, delegate { old.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); });
                        }
                        Thread.Sleep(250);
                        Button current = Inspect(card, id, action);
                        ConfirmResultInfo result;
                        Check(bridge.GetConfirmResult(id, out result).Ok && result.Status == "pending", "stale callback accepted");
                        verifyFocus();
                        old = current;
                        if (id == "executing")
                        {
                            OnCard(card, delegate { current.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); });
                            Check(bridge.GetConfirmResult(id, out result).Ok && result.ActionId == "test", "synthetic stop ignored");
                        }
                        bridge.EndActionCard(id);
                        OnCard(card, delegate
                        {
                            Check(!Field<Window>(card, "window").IsVisible && Field<TextBlock>(card, "bodyText").Text == "",
                                "card not cleared");
                        });
                    }
                    verifyFocus();
                    Console.WriteLine("[PASS] V4 stale callbacks, ordinary reminder suppression, hide and erase, foreground preserved");
                    Check(ownsFocus, "test editor was not initially foreground, typing focus not verified");
                    Console.WriteLine("[PASS] V4 temporary editor kept focus and text selection");
                }
                return 0;
            }
            catch (Exception ex) { Console.WriteLine("[FAIL] V4 " + ex.Message); return 1; }
        }
    }
}
