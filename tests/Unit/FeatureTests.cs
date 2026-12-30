using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace DesktopAssistant
{
    internal static class FeatureTests
    {
        private static void Check(bool success, string description)
        {
            if (!success) throw new Exception(description);
        }

        private static void InTemp(Action<string> test)
        {
            string root = Path.Combine(Path.GetTempPath(), "Assistant-local-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try { test(root); }
            finally { Directory.Delete(root, true); }
        }

        private static string Reply(LocalFeatures f, string text)
        {
            RouteResult result = f.TryRoute(text);
            Check(result != null && result.IntentName.StartsWith("local."), "未保留在本地 " + text);
            return result.ReplyText;
        }

        internal static void T19()
        {
            InTemp(delegate(string root)
            {
                foreach (string app in new[] { "Visual Studio Code", "Google Chrome" })
                    File.WriteAllBytes(Path.Combine(root, app + ".lnk"), new byte[] { 1, 2, 3 });
                SettingsStore store = new SettingsStore(root);
                AppLauncher launcher = new AppLauncher(root, "", "", "");
                var log = new List<string>();
                string focusStatus = "idle";
                var bridge = new IslandControlClient(delegate(string json)
                {
                    if (json.Contains("focus.getState"))
                        return "{\"ok\":true,\"data\":{\"status\":\"" + focusStatus + "\"}}";
                    log.Add(json.Contains("focus.start") ? "focus" : "audio");
                    return @"{""ok"":true}";
                });
                LocalFeatures f = null;
                bool cancel = false;
                Action<ProcessStartInfo> start = delegate(ProcessStartInfo info)
                {
                    log.Add(Path.GetFileNameWithoutExtension(info.FileName));
                    if (cancel) f.Cancel();
                };
                Func<LocalFeatures> reopen = () => new LocalFeatures(store, launcher, bridge, () => DateTime.Now, start);
                f = reopen();
                foreach (string last in new[] { "打开 DesktopDock", "打开 Lume", "发微信给小明", "执行组合 上班", "运行 powershell", "打开浏览器然后发送", "分屏 Lume 和浏览器" })
                {
                    Check(Reply(f, "新建组合 开始工作：打开 VS Code；" + last).Contains("拒绝"), "非法组合未拦截 " + last);
                    Check(log.Count == 0, "校验失败不应启动");
                }
                Check(Reply(f, "新建组合 开始工作：打开 VS Code；打开浏览器；开始专注 25 分钟").Contains("已保存"), "保存组合");
                f = reopen();
                Check(Reply(f, "预览组合 开始工作").Contains("25") && log.Count == 0, "预览不执行");
                Check(Reply(f, "开始工作？").Contains("未执行") && log.Count == 0, "询问不能触发组合");
                Check(Reply(f, "开始工作").Contains("已完成"), "执行组合");
                Reply(reopen(), "开始工作");
                Check(String.Join(",", log) == "Visual Studio Code,Google Chrome,focus", "动作顺序与防重");
                Check(Reply(f, "重命名组合 开始工作 为 上班").Contains("上班"), "组合改名");
                Check(Reply(f, "编辑组合 上班：打开浏览器；音量调到30%；开始专注25分钟").Contains("已保存"), "编辑");
                log.Clear();
                cancel = true;
                Check(Reply(f, "上班").Contains("停止") && log.Count == 1, "停止后不得继续");
                cancel = false;
                focusStatus = "running";
                Reply(f, "新建组合 另一个：开始专注20分钟");
                Reply(f, "另一个");
                Check(log.Count == 1, "不得重置进行中的专注");
                focusStatus = "finished";
                Reply(f, "新建组合 新一轮：开始专注20分钟");
                Check(Reply(f, "新一轮").Contains("已完成") && log.Count == 2 && log[1] == "focus", "到期后组合应能开始新一轮");
                Check(Reply(f, "删除组合 上班").Contains("已删除") && reopen().TryRoute("上班") == null, "删除");
                Check(Reply(f, "记住应用别名 我的工具 是 VS Code").Contains("已记住"), "记住白名单别名");
                log.Clear();
                Reply(reopen(), "打开我的工具");
                Check(log.SequenceEqual(new[] { "Visual Studio Code" }), "准确应用别名");
                Reply(f, "把我的工具改成浏览器");
                Reply(reopen(), "打开我的工具");
                Check(log.Count == 2 && log[1] == "Google Chrome", "修改后仍是应用别名");
                Check(Reply(f, "记住应用别名 小绿 是 DesktopDock").Contains("拒绝"), "保护应用不得保存别名");
                Reply(f, "新建组合 还有工作：打开浏览器；打开 VS Code");
                File.Delete(Path.Combine(root, "Visual Studio Code.lnk"));
                log.Clear();
                Check(Reply(f, "还有工作").Contains("拒绝") && log.Count == 0, "重开后目标失效不得先打开浏览器");
                var router = new IntentRouter(store, new AssistantSettings(), launcher, bridge, null, null,
                    new BrainService(), () => DateTime.Now, start, new LumeDataReader(root));
                Check(router.Route("新建组合 好好工作：打开浏览器，音量调到30%，然后开始专注15分钟", false, true)
                    .ReplyText.Contains("已保存"), "文字入口新建组合");
                Check(router.Route("新建组合 试试看：打开浏览器；打开 DesktopDock", false, true)
                    .Channel == RouteChannel.SecurityBlocked && log.Count == 0, "统一入口整组拒绝");
                focusStatus = "idle";
                Check(router.Route("好好工作", false, true).IntentName == "local.combo" &&
                    log.SequenceEqual(new [] { "Google Chrome", "audio", "focus" }), "统一入口按序执行");
                var failing = new LocalFeatures(store, launcher, bridge, () => DateTime.Now,
                    delegate { throw new InvalidOperationException("模拟启动失败"); });
                log.Clear();
                Reply(failing, "新建组合 失败用例：音量调到40%；打开浏览器；下一首");
                string failure = Reply(failing, "失败用例");
                Check(log.Count == 1 && failure.Contains("40") && failure.Contains("停止"), "错误后立即停止并汇报已完成步骤");
            });
        }

        // 当前线程内的消息窗口回送合成 LIST2 响应，不连接用户 Everything 实例。
        private sealed class FakeIndex : NativeWindow, IDisposable
        {
            [StructLayout(LayoutKind.Sequential)]
            private struct Packet { internal IntPtr Id; internal int Count; internal IntPtr Data; }
            [DllImport("user32.dll")]
            private static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr sender, ref Packet packet);
            internal string Returned;
            internal string Received;
            internal FakeIndex() { CreateHandle(new CreateParams { Parent = new IntPtr(-3) }); }
            public void Dispose() { DestroyHandle(); }
            protected override void WndProc(ref Message m)
            {
                if (m.Msg != 0x4a) { base.WndProc(ref m); return; }
                var request = (Packet)Marshal.PtrToStructure(m.LParam, typeof(Packet));
                if (request.Id.ToInt32() != 18 || request.Count < 30 || Marshal.ReadInt32(request.Data, 20) != 4 ||
                    Marshal.ReadInt32(request.Data, 24) != 14 || Marshal.ReadInt32(request.Data, 16) > 1024) return;
                Received = Marshal.PtrToStringUni(IntPtr.Add(request.Data, 28));
                byte[] reply = new byte[34 + Returned.Length * 2];
                Buffer.BlockCopy(new int[] { 1, 1, 0, 4, 14, 0, 28, Returned.Length }, 0, reply, 0, 32);
                Buffer.BlockCopy(Encoding.Unicode.GetBytes(Returned), 0, reply, 32, Returned.Length * 2);
                var pin = GCHandle.Alloc(reply, GCHandleType.Pinned);
                try
                {
                    var response = new Packet { Id = new IntPtr(Marshal.ReadInt32(request.Data, 4)), Count = reply.Length, Data = pin.AddrOfPinnedObject() };
                    m.Result = SendMessage(m.WParam, 0x4a, Handle, ref response);
                }
                finally { pin.Free(); }
            }
        }

        internal static void T20()
        {
            InTemp(delegate(string root)
            {
                string scope = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
                string child = Directory.CreateDirectory(Path.Combine(scope, "sub")).FullName;
                DateTime now = new DateTime(2026, 12, 28, 12, 0, 0);
                Action<string,DateTime> make = delegate(string file, DateTime date)
                {
                    File.WriteAllText(file, "不得读取正文");
                    File.SetLastWriteTime(file, date);
                };
                string a = Path.Combine(scope, "笔记.txt"), b = Path.Combine(child, "笔记.txt");
                make(a, now.Date.AddDays(-1));
                make(b, now.Date.AddSeconds(-1));
                make(Path.Combine(scope, "太早.txt"), now.Date.AddDays(-1).AddSeconds(-1));
                make(Path.Combine(scope, "晚了.txt"), now.Date);
                make(Path.Combine(scope, "secret.txt"), now.AddDays(-1));
                string outside = Path.Combine(root, "确认发送.txt");
                make(outside, now.AddDays(-1));
                var f = new LocalFeatures(new SettingsStore(root), null, null, () => now, null);
                int count = 0;
                f.Files.Query = delegate(string query) { count++; return null; };
                Check(Reply(f, "找一下项目目录里昨天改过的文档").Contains("目录") && count == 0, "无范围禁止查询");
                Reply(f, "记住工作目录是 " + scope);
                string reply = Reply(f, "找一下项目目录里昨天改过的文档");
                Check(reply.Contains("本地") && reply.Contains(a) && reply.Contains(b) &&
                    reply.IndexOf(b) < reply.IndexOf(a) && !reply.Contains("太早") &&
                    !reply.Contains("晚了") && !reply.Contains("secret") && !reply.Contains("正文"), "有界检索与昨日半开区间 " + reply);
                f.Files.Query = delegate(string query)
                {
                    Check(query.Contains(scope) && query.Contains("file:"), "索引必须限定范围");
                    return new [] { a, b, outside, Path.Combine(scope, "..", "确认发送.txt"), a };
                };
                reply = Reply(f, "查找文件 昨天 笔记 .txt");
                Check(reply.Contains("Everything 索引") && reply.Contains(a) && reply.Contains(b) &&
                    !reply.Contains("确认发送") && reply.Split(new[] { a }, StringSplitOptions.None).Length == 2, "过滤越界和重复结果");
                Check(Reply(f, "查找文件 不存在.pdf").Contains("没有匹配"), "无匹配");
                f.Files.Query = q => null;
                for (int i=0; i<12; i++) make(Path.Combine(scope, "item" + i + ".md"), now);
                Check(Reply(f, "查找文件 " + scope + " .md").Contains("继续查看"), "十条一页");
                Check(Reply(f, "继续查看").Contains("11."), "下一页");
                Check(Reply(f, "定位第 99 项").Contains("编号"), "无效编号不打开文件");
                Check(!ScopedFileSearch.InScope(scope, Path.Combine(root, "project2", "x")) &&
                    !ScopedFileSearch.InScope(scope, Path.Combine(scope, ".ssh", "id_rsa")), "排除同前缀目录和凭证");
                Check(EverythingQuery.ParseReply(new byte[19]) == null, "拒绝短帧");
                using (var fake = new FakeIndex { Returned = a })
                {
                    f.Files.Query = q => new EverythingQuery().Send(fake.Handle, q);
                    string viaIpc = Reply(f, "查找文件 2026-12-27 至 2026-12-28 笔记.txt");
                    Check(viaIpc.StartsWith("Everything 索引") && viaIpc.Contains(a) &&
                        fake.Received.Contains("ext:txt") && fake.Received.Contains("dm:2026-12-27..2026-12-28") &&
                        fake.Received.Contains(scope), "合成 WM_COPYDATA 往返及日期范围 " + viaIpc);
                }
            });
        }

        internal static void T22()
        {
            Rectangle work = new Rectangle(-1920, -200, 1919, 1040);
            var left = new SplitWindow { Handle = new IntPtr(1), Process = "code", Pid = 1, Created = 1,
                Work = work, Bounds = new Rectangle(-1200, 0, 700, 500), Resizable = true, Maximized = true };
            var right = new SplitWindow { Handle = new IntPtr(2), Process = "chrome", Pid = 2, Created = 2,
                Work = new Rectangle(0, 30, 1800, 960), Bounds = new Rectangle(0, 30, 800, 600), Resizable = true };
            var windows = new List<SplitWindow> { left, right };
            int moves = 0;
            var split = new WindowSplit(delegate { return windows.Select(w => w.Copy()).ToList(); },
                delegate(SplitWindow initial, SplitWindow target) {
                    var current = windows.Find(w => w.Handle == initial.Handle);
                    if (current == null) return false;
                    moves++;
                    current.Bounds = target.Bounds;
                    current.Maximized = target.Maximized;
                    return true;
                });
            var initialA = left.Bounds;
            var initialB = right.Bounds;
            foreach (string protectedTarget in new[] { "Lume", "DesktopDock", "DesktopAssistant", "explorer", "DesktopSuite", "DesktopHud", "DesktopIsland", "DesktopDrawer" })
            {
                right.Process = protectedTarget;
                split.Arrange("VS Code", protectedTarget, false);
                Check(moves == 0, "禁止移动 " + protectedTarget);
            }
            right.Process = "chrome";
            right.Min = new Size(1400, 900);
            split.Arrange("VS Code", "浏览器", false);
            Check(moves == 0, "最小尺寸不符时禁止");
            right.Min = Size.Empty;
            windows.Add(right.Copy());
            Check(split.Arrange("VS Code", "浏览器", false).Contains("多个") && moves == 0, "同名需选择");
            windows.RemoveAt(2);
            split.Arrange("VS Code", "浏览器", false);
            Check(moves == 2 && left.Bounds.Left == work.Left && right.Bounds.Right == work.Right && left.Bounds.Right == right.Bounds.Left, "负坐标双屏分配");
            split.Swap();
            Check(right.Bounds.Left == work.Left && left.Bounds.Right == work.Right, "交换");
            split.Undo();
            Check(left.Bounds == initialA && right.Bounds == initialB && left.Maximized, "交换后撤销与最大化");
            split.Arrange("VS Code", "浏览器", false);
            int before = moves;
            left.Bounds = initialA;
            split.Undo();
            Check(moves == before, "不覆盖手工布局");
            split.Arrange("VS Code", "浏览器", false);
            before = moves;
            right.Created++;
            split.Undo();
            Check(moves == before, "句柄重用时阻止撤销");
            split.Arrange("VS Code", "浏览器", false);
            before = moves;
            right.Title = "另一个文档";
            split.Undo();
            Check(moves == before, "同一进程换文档后不覆盖");
            windows.Remove(right);
            split.Arrange("VS Code", "浏览器", false);
            Check(moves == before, "窗口关闭后停止");
        }

        internal static void T23()
        {
            InTemp(delegate(string root)
            {
                var store = new SettingsStore(root);
                DateTime now = DateTime.Now;
                Func<LocalFeatures> reopen = () => new LocalFeatures(store, null, null, () => now, null);
                LocalFeatures f = reopen();
                foreach (string blocked in new[] { "记住以后自动换 Lume 壁纸", "记住密码是abc", "记住剪贴板是明天", "记住一次性授权是发送", "记住偏好是sk-TEST-very-long-credential", "记住聊天正文是你好" })
                    Check(Reply(f, blocked).Contains("拒绝"), "禁止保存 " + blocked);
                Check(Reply(f, "记住我常用的编辑器是 VS Code").Contains("已记住"), "明确记忆");
                var path = Path.Combine(root, "preferences.bin");
                Check(!Encoding.UTF8.GetString(File.ReadAllBytes(path)).Contains("VS Code"), "受 DPAPI 保护");
                f = reopen();
                Check(Reply(f, "你记住了什么").Contains("VS Code"), "跨实例");
                Reply(f, "把编辑器改成 Visual Studio");
                Check(Reply(reopen(), "查看记忆").Contains("Visual Studio"), "改偏好");
                Reply(f, "忘记这条偏好");
                Check(!Reply(reopen(), "查看记忆").Contains("Visual Studio"), "忘记");
                Reply(f, "把工作目录改成 " + root);
                Reply(f, "清空记忆");
                now = now.AddMinutes(1);
                Reply(f, "确认清空记忆");
                Check(Reply(reopen(), "查看记忆").Contains(root), "超时不清空");
                Reply(f, "清空记忆");
                Reply(f, "确认清空记忆");
                Check(!Reply(reopen(), "查看记忆").Contains(root), "确认清空");
                File.WriteAllText(path, "damaged");
                Check(Reply(f, "记住编辑器是 VS Code").Contains("保留") && File.ReadAllText(path) == "damaged", "损坏文件保留");
            });
        }
    }
}
