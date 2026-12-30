using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace DesktopAssistant
{
    internal static partial class Program
    {
        private const int SW_HIDE = 0;

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetConsoleWindow();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint GetConsoleProcessList(uint[] lpdwProcessList, uint dwProcessCount);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FreeConsole();

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [STAThread]
        private static int Main(string[] args)
        {
            try
            {
                Encoding utf8NoBom = new UTF8Encoding(false);
                Console.OutputEncoding = utf8NoBom;
                Console.InputEncoding = utf8NoBom;
            }
            catch
            {
            }

            List<string> argList = new List<string>(args ?? new string[0]);
            bool explicitData = argList.Exists(a => a.Equals("--data-dir", StringComparison.OrdinalIgnoreCase));
            string dataDir = PopOptionValue(argList, "--data-dir");
            if (explicitData && (String.IsNullOrWhiteSpace(dataDir) || dataDir.StartsWith("--") ||
                argList.Exists(a => a.Equals("--data-dir", StringComparison.OrdinalIgnoreCase))))
            { Console.Error.WriteLine("请指定一个有效的助手数据目录。"); return 2; }
            bool offlineRequest = PopFlag(argList, "--offline");
            try { AssistantPaths.RequireWritable(explicitData ? dataDir : SettingsStore.DefaultDataDirectory()); }
            catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 2; }
            bool isAutoStart = PopFlag(argList, "--autostart");
            bool explicitTray = PopFlag(argList, "--tray");
            if ((explicitTray || isAutoStart) && argList.Count != 0)
            { Console.Error.WriteLine("托盘模式不能混用操作参数。"); return 2; }

            // 无参或 --tray / --autostart 启动托盘单实例常驻模式
            if (argList.Count == 0 || explicitTray || isAutoStart ||
                argList[0].Equals("tray", StringComparison.OrdinalIgnoreCase) ||
                argList[0].Equals("run", StringComparison.OrdinalIgnoreCase))
            {
                SettingsStore trayStore = new SettingsStore(dataDir);
                SettingsLoadResult trayLoad = trayStore.Load();
                DetachStandaloneConsole();
                return AssistantDaemon.Run(trayStore, trayLoad.Settings, isAutoStart, offlineRequest);
            }

            if (argList[0].Equals("-h", StringComparison.OrdinalIgnoreCase) ||
                argList[0].Equals("--help", StringComparison.OrdinalIgnoreCase) ||
                argList[0].Equals("help", StringComparison.OrdinalIgnoreCase))
            {
                PrintHelp();
                return 0;
            }

            // 兼容 `DesktopAssistant.exe probe <cmd>` 与 `DesktopAssistant.exe <cmd>`
            if (argList[0].Equals("probe", StringComparison.OrdinalIgnoreCase))
            {
                argList.RemoveAt(0);
                if (argList.Count == 0)
                {
                    PrintHelp();
                    return 0;
                }
            }

            string cmd = argList[0].Trim().ToLowerInvariant();
            argList.RemoveAt(0);

            if (offlineRequest && (cmd == "tts" || cmd == "voice-design" || cmd == "loop" ||
                cmd == "explain" && !argList.Contains("--demo") || cmd == "vision" && !argList.Contains("--dry-run")))
            {
                Console.Error.WriteLine("离线请求禁止云端模型和语音合成。");
                return 2;
            }
            if (offlineRequest && (cmd == "ask" || cmd == "weather" || cmd == "freefall" || cmd == "search")) argList.Add("--offline");
            if (argList.Exists(a => a.Equals("--dry-run", StringComparison.OrdinalIgnoreCase)) &&
                cmd != "act" && cmd != "freefall" && cmd != "vision" && cmd != "launch")
            { Console.Error.WriteLine("此命令不支持 --dry-run，未执行。"); return 2; }
            SettingsStore store = new SettingsStore(dataDir);
            SettingsLoadResult load = store.Load();
            if (load.LoadedWithCorruption)
            {
                Console.WriteLine("[警告] " + load.Message);
            }
            AssistantSettings settings = load.Settings;

            try
            {
                switch (cmd)
                {
                    case "status":
                        return CmdStatus(store, settings);
                    case "set-key":
                        return CmdSetKey(store, argList);
                    case "set-voice":
                        return CmdSetVoice(store, settings, argList);
                    case "set-city":
                        return CmdSetCity(store, settings, argList);
                    case "set-persona":
                        return CmdSetPersona(store, settings, argList);
                    case "set-mode":
                        return CmdSetMode(store, settings, argList);
                    case "set-music-model":
                        return CmdSetMusicModel(store, settings, argList);
                    case "health":
                        return CmdHealth(argList);
                    case "search":
                        return CmdSearch(store, settings, argList);
                    case "apps":
                        return CmdApps(store, argList);
                    case "launch":
                        return CmdLaunch(store, settings, argList);
                    case "ask":
                        return CmdAsk(store, settings, argList);
                    case "weather":
                        return CmdWeather(store, settings, argList);
                    case "reminder":
                        return CmdReminder(store, argList);
                    case "island":
                        return CmdIsland(store, argList);
                    case "wake":
                        return CmdWake(settings, argList);
                    case "voice-design":
                        return CmdVoiceDesign(store, settings, argList);
                    case "tts":
                        return CmdTts(store, settings, argList);
                    case "vision":
                        return CmdVision(store, settings, argList);
                    case "explain":
                        return CmdExplain(store, settings, argList);
                    case "act":
                        return CmdAct(store, settings, argList);
                    case "freefall":
                        return CmdFreefall(store, settings, argList);
                    case "lume":
                        return CmdLume();
                    case "loop":
                        return CmdLoop(store, settings, argList);
                    default:
                        Console.WriteLine("未知子命令：" + cmd);
                        PrintHelp();
                        return 2;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[错误] " + ex.Message);
                return 1;
            }
        }

        private static void DetachStandaloneConsole()
        {
            try
            {
                IntPtr hwnd = GetConsoleWindow();
                if (hwnd == IntPtr.Zero) return;
                uint[] pids = new uint[4];
                uint count = GetConsoleProcessList(pids, (uint)pids.Length);
                // 仅当本进程独占控制台窗口时隐藏并释放，绝不隐藏用户交互的 PowerShell 窗口
                if (count == 1)
                {
                    ShowWindow(hwnd, SW_HIDE);
                    FreeConsole();
                }
            }
            catch
            {
            }
        }


        private static int RunPythonOneShot(string pythonPath, string scriptPath, string extraArgs)
        {
            ProcessStartInfo psi = new ProcessStartInfo(pythonPath, "-u \"" + scriptPath + "\" " + extraArgs)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetDirectoryName(scriptPath)
            };
            AssistantPaths.PrepareListener(psi, scriptPath);
            using (Process p = Process.Start(psi))
            {
                string stdout = p.StandardOutput.ReadToEnd();
                string stderr = p.StandardError.ReadToEnd();
                p.WaitForExit();
                if (!String.IsNullOrWhiteSpace(stdout)) Console.WriteLine(stdout.TrimEnd());
                if (!String.IsNullOrWhiteSpace(stderr)) Console.Error.WriteLine(stderr.TrimEnd());
                return p.ExitCode;
            }
        }

        private static string ReadSecretLine()
        {
            StringBuilder sb = new StringBuilder();
            while (true)
            {
                ConsoleKeyInfo key = Console.ReadKey(true);
                if (key.Key == ConsoleKey.Enter)
                {
                    Console.WriteLine();
                    break;
                }
                if (key.Key == ConsoleKey.Backspace)
                {
                    if (sb.Length > 0) sb.Length--;
                }
                else if (!Char.IsControl(key.KeyChar))
                {
                    sb.Append(key.KeyChar);
                }
            }
            return sb.ToString();
        }

        private static string PopOptionValue(List<string> args, string optionName)
        {
            for (int i = 0; i < args.Count; i++)
            {
                if (args[i].Equals(optionName, StringComparison.OrdinalIgnoreCase))
                {
                    string val = (i + 1 < args.Count) ? args[i + 1] : "";
                    args.RemoveAt(i);
                    if (i < args.Count) args.RemoveAt(i);
                    return val;
                }
            }
            return "";
        }

        private static bool PopFlag(List<string> args, string flagName)
        {
            for (int i = 0; i < args.Count; i++)
            {
                if (args[i].Equals(flagName, StringComparison.OrdinalIgnoreCase))
                {
                    args.RemoveAt(i);
                    return true;
                }
            }
            return false;
        }

        private static void PrintHelp()
        {
            Console.WriteLine("DesktopAssistant 贾维斯独立版");
            Console.WriteLine("用法：DesktopAssistant.exe [--tray|--autostart] | [--data-dir <目录>] <子命令> [参数]");
            Console.WriteLine("  (无参数) / tray [--offline]          启动单实例托盘，再次启动或按 Ctrl+Alt+Space 输入文字");
            Console.WriteLine("  status                               检查语音、天气缓存、本地待办、Lume 只读数据与操作后端");
            Console.WriteLine("  set-key [--vision-key|--music-vision-key|--amap-key]  DPAPI 加密保存 API Key");
            Console.WriteLine("  set-voice <voice_id>                 设置并保存默认 MiniMax voice_id");
            Console.WriteLine("  set-city <城市名>                    设置默认天气城市");
            Console.WriteLine("  set-persona <tomie|butler>           切换富江冷艳 / 标准干练管家语气");
            Console.WriteLine("  set-mode <voice|hotkey|off>          设置默认语音模式（唤醒/热键/彻底关闭释麦）");
            Console.WriteLine("  set-music-model <spec> [--api-base u] 配置 8.8 窗口隔离音乐搜播专用视觉模型");
            Console.WriteLine("  health [问题]                        8.2 按需查询本机 CPU/内存/磁盘/网络/应用/显卡温度");
            Console.WriteLine("  search <主题> [--no-llm] [--offline] 8.3 显式公开网页检索与资料整理（带原文链接和日期）");
            Console.WriteLine("  ask <文本> [--no-tts] [--no-llm] [--offline] [--push-island]  运行双通道路由单次问答");
            Console.WriteLine("  weather [城市] [--day today|tomorrow] [--refresh] [--offline] 查询高德天气与本地缓存");
            Console.WriteLine("  reminder <list|add|done|delete>      管理本地待办与会议定时提醒");
            Console.WriteLine("  island <ping|media|audio|focus|clear> 本地音频和媒体控制，专注计时需要同目录常驻助手");
            Console.WriteLine("  apps [--query <关键字>]              列出或匹配白名单桌面应用（复用 Catalog.cs 逻辑）");
            Console.WriteLine("  launch <名称/别名> [--dry-run]        安全启动白名单应用");
            Console.WriteLine("  wake [--mode voice|hotkey] [--wav f] 实测离线唤醒 / Ctrl+Alt+J 快捷键 / WAV 重放");
            Console.WriteLine("  voice-design [--prompt p] [--confirm-cost] [--save]  设计音色并试听");
            Console.WriteLine("  tts <文本> [--voice-id id] [--no-play]               测试 speech-2.8-hd 合成与 WAV 缓存");
            Console.WriteLine("  vision [--prompt q] [--delay s] [--save-debug dir] [--dry-run]  多模态看图与 UIA 坐标抽测");
            Console.WriteLine("  explain [--prompt q] [--delay s] [--theme id] [--demo] [--no-tts] L2-A 屏幕画圈 + 箭头 + 讲解气泡");
            Console.WriteLine("  act <发消息指令> [--dry-run] [--timeout s] [--no-tts] 微信或 QQ 草稿，15 秒内二次确认");
            Console.WriteLine("  lume                                                 查看本机 Lume v1.2.0 明文数据只读快照");
            Console.WriteLine("  freefall [status | test --dry-run|--live \"<任务>\"]   查看或演练本机 Freefall 0.3.2 双模式引擎");
            Console.WriteLine("  loop [--mode voice|hotkey] [--no-tts]                控制台交互闭环");
        }
    }
}
