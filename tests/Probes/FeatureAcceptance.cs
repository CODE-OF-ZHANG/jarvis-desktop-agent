using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace DesktopAssistant
{
    // 仅在单独指定 /main:DesktopAssistant.FeatureAcceptance 的验收程序中使用。
    // 临时窗由当前程序的两个子进程持有，所有移动都核对进程和句柄。
    internal static class FeatureAcceptance
    {
        private sealed class TestForm : Form
        {
            protected override bool ShowWithoutActivation { get { return true; } }
        }

        [STAThread]
        private static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            if (args.Length == 1 && (args[0] == "--left" || args[0] == "--right"))
            {
                using (var form = new TestForm { Text = "Assistant V12 " + args[0],
                    StartPosition = FormStartPosition.Manual, Bounds = new Rectangle(args[0] == "--left" ? 100 : 750, 140, 520, 420) })
                using (var timeout = new System.Windows.Forms.Timer { Interval = 15000 })
                {
                    timeout.Tick += delegate { form.Close(); };
                    timeout.Start();
                    Application.Run(form);
                }
                return 0;
            }
            if (args.Length == 2 && args[0] == "--verify")
            {
                string path = Path.GetFullPath(args[1]);
                if (!Path.GetFileName(path).StartsWith("feature-probe-")) return 1;
                var reader = new LocalFeatures(new SettingsStore(path), null, null, () => DateTime.Now, null);
                return reader.TryRoute("查看记忆").ReplyText.Contains("VS Code") ? 0 : 1;
            }
            int fail = 0;
            if (args.Length == 0 || args[0] == "--local")
            {
                try { LocalProbe(); }
                catch (Exception ex) { Console.WriteLine("[FAIL] " + ex); fail++; }
            }
            if (args.Length == 0 || args[0] == "--windows")
            {
                try { WindowProbe(); }
                catch (Exception ex) { Console.WriteLine("[FAIL] " + ex); fail++; }
            }
            return fail;
        }

        private static Process Child(string args)
        {
            return Process.Start(new ProcessStartInfo(typeof(FeatureAcceptance).Assembly.Location, args)
                { UseShellExecute = false, CreateNoWindow = true });
        }

        private static void LocalProbe()
        {
            var path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "feature-probe-" + Guid.NewGuid().ToString("N"));
            var scope = Directory.CreateDirectory(Path.Combine(path, "sample")).FullName;
            try
            {
                File.WriteAllText(Path.Combine(scope, "fictional.txt"), "synthetic");
                var f = new LocalFeatures(new SettingsStore(path), null, null, () => DateTime.Now, null);
                f.TryRoute("记住我常用的编辑器是 VS Code");
                using (var verify = Child("--verify \"" + path + "\""))
                {
                    if (!verify.WaitForExit(5000) || verify.ExitCode != 0) throw new Exception("V13 跨进程记忆读回失败");
                    Console.WriteLine("[PASS] V13 DPAPI independent reader");
                }
                var result = f.TryRoute("查找文件 \"" + scope + "\" fictional .txt").ReplyText;
                bool viaEverything = result.StartsWith("Everything 索引");
                bool found = result.Contains("fictional.txt");
                Console.WriteLine("[{0}] V10 existing Everything IPC {1}, synthetic match {2}",
                    viaEverything && found ? "PASS" : "UNAVAILABLE", viaEverything, found);
                f.Files.Query = q => null;
                result = f.TryRoute("查找文件 \"" + scope + "\" fictional .txt").ReplyText;
                if (!result.Contains("本地") || !result.Contains("fictional.txt")) throw new Exception("V10 fallback failed");
                Console.WriteLine("[PASS] V10 local fallback");
            }
            finally
            {
                if (Path.GetDirectoryName(path).TrimEnd('\\') == AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\') &&
                    Path.GetFileName(path).StartsWith("feature-probe-")) Directory.Delete(path, true);
            }
        }

        private static void WindowProbe()
        {
            using (var a = Child("--left"))
            using (var b = Child("--right"))
            {
                try
                {
                    string name = a.ProcessName;
                    var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { name };
                    List<SplitWindow> own = null;
                    for (int i = 0; i < 40; i++)
                    {
                        Thread.Sleep(100);
                        own = NativeSplit.Read(targets).Where(w => w.Pid == a.Id || w.Pid == b.Id).ToList();
                        if (own.Count == 2) break;
                    }
                    if (own.Count != 2) throw new Exception("V12 临时应用窗口数量 " + own.Count);
                    var left = own.Single(w => w.Pid == a.Id);
                    var right = own.Single(w => w.Pid == b.Id);
                    string leftId = name + "#" + left.Handle, rightId = name + "#" + right.Handle;
                    var split = new WindowSplit();
                    string error = split.Arrange(leftId, rightId, false) ?? split.Swap() ?? split.Undo();
                    if (error != null) throw new Exception("V12 " + error);
                    var end = NativeSplit.Read(targets);
                    if (!end.Any(w => left.Unchanged(w)) || !end.Any(w => right.Unchanged(w))) throw new Exception("V12 还原位置不匹配");
                    Console.WriteLine("[PASS] V12 two temporary windows, split/swap/undo, monitors {0}, DPI {1}",
                        Screen.AllScreens.Length, left.Dpi);
                }
                finally
                {
                    foreach (var child in new[] { a, b })
                    {
                        if (!child.HasExited) child.CloseMainWindow();
                        if (!child.WaitForExit(16000)) throw new Exception("临时测试窗退出超时");
                    }
                }
            }
        }
    }
}
