using System;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace DesktopAssistant
{
    // Explicit -Measure only. Real local read-only queries, no model or client writes.
    internal static class RouteTiming
    {
        private static int Main()
        {
            Console.OutputEncoding = Encoding.UTF8;
            string root = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".."));
            var store = new SettingsStore(Path.Combine(root, "obj", "timing-" + Guid.NewGuid().ToString("N")));
            using (var bridge = LocalDesktopBridge.ForCli(store, null))
            {
                var router = new IntentRouter(store, new AssistantSettings(), AppLauncher.CreateDefault(store), bridge,
                    new WeatherMcpClient(store.WeatherCachePath, null), null, new BrainService(), null);
                foreach (string query in new[] { "今天星期几", "当前音量多少", "Lume 开启了哪些组件？", "Lume 时钟可以换成哪些样式？", "Lume 倒数日还有几天" })
                {
                    double first = 0;
                    var warm = new double[20];
                    for (int i = -1; i < warm.Length; i++)
                    {
                        var sw = Stopwatch.StartNew();
                        var r = router.Route(query, false, true);
                        sw.Stop();
                        if (r.Channel != RouteChannel.LocalFastPath || r.ActionRequest != null ||
                            r.ReplyText.Contains("不可用") || r.ReplyText.Contains("未成功")) return 1;
                        if (i == -1) first = sw.Elapsed.TotalMilliseconds;
                        else warm[i] = sw.Elapsed.TotalMilliseconds;
                    }
                    Array.Sort(warm);
                    var psi = new ProcessStartInfo(Path.Combine(root, "bin", "DesktopAssistant.exe"),
                        "--data-dir \"" + store.DataDirectory + "\" ask \"" + query + "\" --offline --no-llm --no-tts")
                        { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
                    var elapsed = Stopwatch.StartNew();
                    using (var child = Process.Start(psi))
                    {
                        child.StandardOutput.ReadToEnd();
                        child.WaitForExit();
                        elapsed.Stop();
                        if (child.ExitCode != 0) return 1;
                    }
                    Console.WriteLine("{0} first={1:F2} median={2:F2} p95={3:F2} CLI={4:F2} ms",
                        query, first, (warm[9] + warm[10]) / 2, warm[18], elapsed.Elapsed.TotalMilliseconds);
                }
            }
            return 0;
        }
    }
}
