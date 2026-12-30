using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;

namespace DesktopAssistant
{
    // All handles below must belong to the isolated instance started by standalone.ps1.
    public static class StandaloneProbe
    {
        private delegate bool Visitor(IntPtr hwnd, IntPtr data);
        [DllImport("user32.dll")] private static extern bool EnumWindows(Visitor visitor, IntPtr data);
        [DllImport("user32.dll")] private static extern int GetWindowThreadProcessId(IntPtr hwnd, out int pid);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hwnd, StringBuilder title, int count);
        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

        private static bool Owns(IntPtr hwnd, int pid)
        {
            int owner;
            return pid > 0 && GetWindowThreadProcessId(hwnd, out owner) != 0 && owner == pid;
        }

        private static IntPtr Find(int pid, string caption, bool visible)
        {
            IntPtr found = IntPtr.Zero;
            EnumWindows(delegate(IntPtr hwnd, IntPtr ignored)
            {
                if (!Owns(hwnd, pid) || IsWindowVisible(hwnd) != visible) return true;
                var title = new StringBuilder(256);
                GetWindowText(hwnd, title, title.Capacity);
                if (!title.ToString().Contains(caption)) return true;
                found = hwnd;
                return false;
            }, IntPtr.Zero);
            return found;
        }

        public static bool IsIdle(int pid) { return Find(pid, "", true) == IntPtr.Zero; }
        public static bool IsOpen(int pid) { return Find(pid, "文本指令", true) != IntPtr.Zero; }
        public static bool TriggerText(int pid)
        {
            var hwnd = Find(pid, "DesktopAssistant.Hotkey.32", false);
            return Owns(hwnd, pid) && PostMessage(hwnd, 0x0312, new IntPtr(1), new IntPtr(0x200003));
        }
        public static bool CloseText(int pid)
        {
            var hwnd = Find(pid, "文本指令", true);
            return Owns(hwnd, pid) && PostMessage(hwnd, 0x0010, IntPtr.Zero, IntPtr.Zero);
        }
        public static bool Exit(int pid)
        {
            var hwnd = Find(pid, "文本指令", true);
            if (!Owns(hwnd, pid)) return false;
            var dialog = AutomationElement.FromHandle(hwnd);
            var button = dialog.FindFirst(TreeScope.Descendants, new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                new PropertyCondition(AutomationElement.NameProperty, "退出助手")));
            if (button == null || button.Current.ProcessId != pid || !Owns(hwnd, pid)) return false;
            ((InvokePattern)button.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
            return true;
        }
        public static bool HasCompletion(int pid)
        {
            var hwnd = Find(pid, "", true);
            if (!Owns(hwnd, pid)) return false;
            return AutomationElement.FromHandle(hwnd).FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.NameProperty, "专注完成")) != null;
        }
    }
}
