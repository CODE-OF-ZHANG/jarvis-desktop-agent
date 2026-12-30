using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Automation;

namespace DesktopAssistant
{
    // 仅接受系统记事本的唯一空白未保存文档。写入和读回都绑定同一个编辑控件。
    internal sealed class FreefallNotepad
    {
        private delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc callback, IntPtr data);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int count);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder title, int count);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int pid);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, int flag);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SendMessageTimeout(IntPtr hwnd, int msg, IntPtr wParam, string data,
            int flags, int timeoutMs, out IntPtr result);

        private IntPtr window;
        private int pid;
        private long started;
        private AutomationElement editor;

        private static IntPtr FindWindow()
        {
            var windows = new List<IntPtr>();
            EnumWindows(delegate(IntPtr hwnd, IntPtr unused)
            {
                var name = new StringBuilder(64);
                if (IsWindowVisible(hwnd) && GetClassName(hwnd, name, name.Capacity) > 0 &&
                    name.ToString().Equals("Notepad", StringComparison.OrdinalIgnoreCase)) windows.Add(hwnd);
                return true;
            }, IntPtr.Zero);
            if (windows.Count != 1) throw new InvalidOperationException("请只保留一个空白、未保存的记事本窗口。");
            return windows[0];
        }

        private static long CheckProcess(IntPtr hwnd, out int processId)
        {
            GetWindowThreadProcessId(hwnd, out processId);
            using (Process proc = Process.GetProcessById(processId))
            {
                string file = proc.MainModule.FileName;
                if (!Path.GetFileName(file).Equals("notepad.exe", StringComparison.OrdinalIgnoreCase) ||
                    !(file.Equals(Path.Combine(Environment.SystemDirectory, "notepad.exe"), StringComparison.OrdinalIgnoreCase) ||
                    file.Equals(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "notepad.exe"), StringComparison.OrdinalIgnoreCase) ||
                    file.StartsWith(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                        @"WindowsApps\Microsoft.WindowsNotepad_"), StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("无法核对系统记事本进程。");
                return proc.StartTime.ToUniversalTime().Ticks;
            }
        }

        private static AutomationElement FindEditor(IntPtr hwnd)
        {
            var root = AutomationElement.FromHandle(hwnd);
            var tabs = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem));
            var editors = root.FindAll(TreeScope.Descendants,
                new OrCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit)));
            if (tabs.Count > 1 || editors.Count != 1 || !editors[0].Current.IsEnabled || editors[0].Current.IsPassword ||
                !Regex.IsMatch(editors[0].Current.ClassName, "^(Edit|RichEditD2DPT|RichEdit50W)$", RegexOptions.IgnoreCase))
                throw new InvalidOperationException("记事本编辑控件不唯一或无法核验，请关闭查找框和其他标签页。");
            return editors[0];
        }

        private static string Read(AutomationElement target)
        {
            object pattern;
            if (target.TryGetCurrentPattern(ValuePattern.Pattern, out pattern))
            {
                var value = (ValuePattern)pattern;
                if (!value.Current.IsReadOnly) return value.Current.Value;
            }
            if (target.TryGetCurrentPattern(TextPattern.Pattern, out pattern))
                return ((TextPattern)pattern).DocumentRange.GetText(1004);
            throw new InvalidOperationException("记事本不支持可核验的文本控件。");
        }

        private bool Recheck(bool empty)
        {
            int id;
            if (FindWindow() != window || CheckProcess(window, out id) != started || id != pid ||
                !Automation.Compare(FindEditor(window), editor)) return false;
            if (!empty) return true;
            var title = new StringBuilder(200);
            GetWindowText(window, title, title.Capacity);
            return Regex.IsMatch(title.ToString().Trim(), @"^(无标题|未命名|Untitled)(?:\s*[-–—]\s*(?:记事本|Notepad))?$",
                RegexOptions.IgnoreCase) && String.IsNullOrEmpty(Read(editor));
        }

        internal void Open()
        {
            window = FindWindow();
            started = CheckProcess(window, out pid);
            string expected = Environment.GetEnvironmentVariable("DESKTOPASSISTANT_TEST_NOTEPAD_PID");
            if (!String.IsNullOrEmpty(expected) && expected != pid.ToString())
                throw new InvalidOperationException("验收进程不匹配，已停止。");
            editor = FindEditor(window);
            if (!Recheck(true)) throw new InvalidOperationException("请新建空白未保存的记事本文档，已有内容不会被覆盖。");
        }

        internal bool WriteOnce(string line, Func<bool> active)
        {
            var foreground = GetForegroundWindow();
            var cursor = System.Windows.Forms.Cursor.Position;
            object pattern;
            if (editor.TryGetCurrentPattern(ValuePattern.Pattern, out pattern))
            {
                var value = (ValuePattern)pattern;
                if (value.Current.IsReadOnly || !Recheck(true) || !active()) return false;
                value.SetValue(line);
            }
            else
            {
                // 部分新版记事本只暴露 TextPattern，向已经核对的原生空白编辑框插入文本，
                // 不发送全局按键，超时也不重试。EM_REPLACESEL 的 wParam=1 允许用户撤销。
                IntPtr handle = new IntPtr(editor.Current.NativeWindowHandle);
                IntPtr result;
                int id;
                GetWindowThreadProcessId(handle, out id);
                if (handle == IntPtr.Zero || id != pid || GetAncestor(handle, 2) != window ||
                    !Recheck(true) || !active() ||
                    SendMessageTimeout(handle, 0x00C2, new IntPtr(1), line, 2, 1500, out result) == IntPtr.Zero)
                    return false;
            }
            return Recheck(false) && Read(editor).TrimEnd('\r', '\n') == line &&
                foreground == GetForegroundWindow() && cursor == System.Windows.Forms.Cursor.Position;
        }
    }
}
