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
        private static int CmdStatus(SettingsStore store, AssistantSettings settings)
        {
            string scriptPath = ListenerHost.DefaultScriptPath();
            string listenerDir = Path.GetDirectoryName(scriptPath) ?? "";
            string libDir = Path.Combine(listenerDir, "lib");
            string modelsDir = Path.Combine(listenerDir, "models");

            bool pyExists = File.Exists(settings.PythonPath);
            bool libSherpa = Directory.Exists(Path.Combine(libDir, "sherpa_onnx"));
            bool libSd = File.Exists(Path.Combine(libDir, "sounddevice.py")) || Directory.Exists(Path.Combine(libDir, "sounddevice"));
            bool hasVad = Directory.Exists(modelsDir) && Directory.GetFiles(modelsDir, "silero_vad.onnx", SearchOption.AllDirectories).Length > 0;
            bool hasTokens = Directory.Exists(modelsDir) && Directory.GetFiles(modelsDir, "tokens.txt", SearchOption.AllDirectories).Length > 0;

            string miniMaxKey = store.ResolveMiniMaxApiKey();
            string visionKey = store.ResolveVisionApiKey();
            string amapKey = store.ResolveAmapApiKey();
            AppLauncher launcher = AppLauncher.CreateDefault(store, settings, null);
            List<WhitelistAppEntry> apps = launcher.DiscoverWhitelist();

            WeatherMcpClient weather = new WeatherMcpClient(store.WeatherCachePath, null);
            WeatherCacheDocument wCache = weather.LoadSharedCache();
            ReminderStore remStore = new ReminderStore(store.RemindersPath);
            List<ReminderItem> activeRems = remStore.ListItems(false);

            Console.WriteLine("=== DesktopAssistant Stage A1 贾维斯管家状态 ===");
            Console.WriteLine("数据目录        : " + store.DataDirectory);
            Console.WriteLine("配置文件        : " + store.ConfigPath + (File.Exists(store.ConfigPath) ? " (已存在)" : " (使用默认)"));
            Console.WriteLine("Python 路径     : " + settings.PythonPath + (pyExists ? " [OK]" : " [缺失]"));
            Console.WriteLine("监听脚本        : " + scriptPath + (File.Exists(scriptPath) ? " [OK]" : " [缺失]"));
            Console.WriteLine("隔离依赖 lib/   : sherpa_onnx=" + (libSherpa ? "OK" : "缺失") + ", sounddevice=" + (libSd ? "OK" : "缺失"));
            Console.WriteLine("独立模型 models/: silero_vad=" + (hasVad ? "OK" : "缺失") + ", paraformer(tokens)=" + (hasTokens ? "OK" : "缺失"));
            Console.WriteLine("唤醒模式/热键   : " + settings.WakeMode + " / " + settings.Hotkey);
            Console.WriteLine("人设/对话模型   : " + settings.Persona + " / " + settings.ChatModel);
            Console.WriteLine("MiniMax API Key : " + SettingsStore.MaskKey(miniMaxKey));
            Console.WriteLine("Vision API Key  : " + SettingsStore.MaskKey(visionKey));
            Console.WriteLine("Music Vision Key: " + SettingsStore.MaskKey(store.ResolveMusicVisionApiKey()) + " | 模型=" + FreefallMusicSearchBackend.ResolveMusicProviderSpec(settings));
            Console.WriteLine("高德天气 Key    : " + SettingsStore.MaskKey(amapKey) + " | 默认城市=" + settings.DefaultCity);
            Console.WriteLine("本地天气缓存    : " + (wCache != null ? (wCache.City + " @ " + wCache.UpdatedAtLocal) : "(暂无)"));
            Console.WriteLine("TTS 模型/音色   : " + settings.TtsModel + " / " + (String.IsNullOrEmpty(settings.VoiceId) ? "(未配置)" : settings.VoiceId));
            using (L2ActionCoordinator l2Coord = new L2ActionCoordinator(
                settings,
                new FreefallMcpBackend(settings, null),
                new BuiltinSafeUiActionBackend(launcher, null),
                null))
            using (FreefallDesktopRunner ffRunner = new FreefallDesktopRunner(settings, store))
            {
                Console.WriteLine("L2-A 看屏讲解   : " + (settings.EnableL2ScreenExplain ? "已启用" : "已关闭") + " | 热键=" + settings.ScreenExplainHotkey + " | 模型=" + settings.VisionModel);
                Console.WriteLine("L2-B 跨软件操作 : " + (settings.EnableL2ActionAgent ? "已启用" : "已关闭") + " | " + l2Coord.DescribeBackendStatus());
                Console.WriteLine("Freefall 引擎   : " + ffRunner.DescribeStatus());
            }
            LumeDataReader lume = new LumeDataReader();
            LumeSnapshot lumeSnap = lume.ReadSnapshot(DateTime.Now);
            Console.WriteLine("Lume 只读对接   : " + (lumeSnap.Available ? (lume.BuildStatusSummary(lumeSnap)) : "(未检测到 Lume 数据目录)"));
            Console.WriteLine("独立模式 · 本地 CoreAudio、SMTC、专注、电脑运行状态(8.2)和按需浮卡。文字快捷键 " + settings.TextHotkey);
            Console.WriteLine("数据边界 · 离线识别与电脑状态在本机完成；联网搜索(8.3)仅在明确请求时访问公开网页并可选由对话模型整理；窗口隔离音乐搜播(8.8)仅上传目标播放器窗口帧。云端模型与语音合成可能计费。Lume 默认只读。");
            Console.WriteLine("未完成待办/提醒 : " + activeRems.Count + " 项");
            Console.WriteLine("白名单应用数    : " + apps.Count + " 个");
            return 0;
        }

        private static int CmdSetKey(SettingsStore store, List<string> args)
        {
            bool isVision = PopFlag(args, "--vision-key");
            bool isMusicVision = PopFlag(args, "--music-vision-key");
            bool isAmap = PopFlag(args, "--amap-key");
            string keyArg = PopOptionValue(args, "--key");
            if (String.IsNullOrWhiteSpace(keyArg))
            {
                string prompt = isAmap
                    ? "请输入高德天气 API Key（输入不回显）："
                    : (isMusicVision ? "请输入音乐搜播专用视觉模型 API Key（输入不回显）："
                    : (isVision ? "请输入 Vision API Key（输入不回显）：" : "请输入 MiniMax API Key (sk-cp-...)（输入不回显）："));
                Console.Write(prompt);
                keyArg = ReadSecretLine();
            }

            if (String.IsNullOrWhiteSpace(keyArg))
            {
                Console.WriteLine("输入为空，已取消保存。");
                return 1;
            }

            SecretPayload secrets = new SecretPayload();
            try { secrets = store.LoadSecrets(); } catch { }

            if (isAmap) secrets.AmapApiKey = keyArg.Trim();
            else if (isMusicVision) secrets.MusicVisionApiKey = keyArg.Trim();
            else if (isVision) secrets.VisionApiKey = keyArg.Trim();
            else secrets.MiniMaxApiKey = keyArg.Trim();

            store.SaveSecrets(secrets);
            Console.WriteLine("已通过 Windows DPAPI (CurrentUser) 加密保存至：" + store.SecretPath);
            Console.WriteLine("当前脱敏值：" + SettingsStore.MaskKey(keyArg));
            return 0;
        }

        private static int CmdSetMusicModel(SettingsStore store, AssistantSettings settings, List<string> args)
        {
            string apiBase = PopOptionValue(args, "--api-base");
            bool reset = PopFlag(args, "--reset");
            if (reset)
            {
                settings.FreefallMusicProviderSpec = "";
                settings.FreefallMusicApiBase = "";
                SettingsSaveResult r = store.Save(settings);
                if (!r.Saved) { Console.Error.WriteLine("[错误] " + r.ErrorMessage); return 1; }
                Console.WriteLine("已重置 8.8 音乐搜播视觉模型为跟随默认 FreefallProviderSpec（" + FreefallDesktopRunner.ResolveProviderSpec(settings) + "）。");
                return 0;
            }

            string spec = String.Join(" ", args).Trim();
            if (String.IsNullOrWhiteSpace(spec))
            {
                Console.WriteLine("当前 8.8 音乐搜播视觉模型：" + FreefallMusicSearchBackend.ResolveMusicProviderSpec(settings) +
                    " | ApiBase=" + FreefallMusicSearchBackend.ResolveMusicApiBase(settings));
                Console.WriteLine("用法：DesktopAssistant.exe set-music-model <provider:model> [--api-base <url>] | --reset");
                return 0;
            }

            settings.FreefallMusicProviderSpec = spec;
            if (!String.IsNullOrWhiteSpace(apiBase))
                settings.FreefallMusicApiBase = apiBase.Trim().TrimEnd('/');
            SettingsSaveResult res = store.Save(settings);
            if (!res.Saved) { Console.Error.WriteLine("[错误] " + res.ErrorMessage); return 1; }
            Console.WriteLine("已保存 8.8 音乐搜播专用视觉模型 = " + settings.FreefallMusicProviderSpec +
                (String.IsNullOrEmpty(settings.FreefallMusicApiBase) ? "" : (" | ApiBase=" + settings.FreefallMusicApiBase)));
            return 0;
        }

        private static int CmdHealth(List<string> args)
        {
            string q = String.Join(" ", args).Trim();
            string requestedDrive = "";
            PcStatusQueryKind kind = String.IsNullOrWhiteSpace(q)
                ? PcStatusQueryKind.Overview
                : SystemStatusService.ParseQuery(q, out requestedDrive);
            if (kind == PcStatusQueryKind.None) kind = PcStatusQueryKind.Overview;

            PcStatusSnapshot snap = NativeSystemStatusProbe.Instance.Capture(DateTime.Now, true);
            Console.WriteLine(SystemStatusService.FormatReply(snap, kind, requestedDrive));
            return 0;
        }

        private static int CmdSearch(SettingsStore store, AssistantSettings settings, List<string> args)
        {
            bool noLlm = PopFlag(args, "--no-llm");
            bool offline = PopFlag(args, "--offline");
            string query = String.Join(" ", args).Trim();
            if (String.IsNullOrWhiteSpace(query))
            {
                Console.WriteLine("用法：DesktopAssistant.exe search <公开搜索主题> [--no-llm] [--offline]");
                return 2;
            }
            string extracted;
            if (WebSearchService.TryParseWebSearchQuery(query, out extracted)) query = extracted;

            WebSearchService svc = new WebSearchService(HttpWebSearchTransport.Instance, new BrainService());
            string apiKey = !noLlm && !offline ? store.ResolveMiniMaxApiKey() : "";
            WebSearchOutcome outcome = svc.SearchAndSynthesize(query, settings, apiKey, !noLlm, offline, DateTime.Now);
            Console.WriteLine("[联网搜索 | " + outcome.Subtext + "]");
            Console.WriteLine(outcome.ReplyText);
            return outcome.Success ? 0 : 1;
        }

        private static int CmdSetCity(SettingsStore store, AssistantSettings settings, List<string> args)
        {
            if (args.Count == 0 || String.IsNullOrWhiteSpace(args[0]))
            {
                Console.WriteLine("用法：DesktopAssistant.exe set-city <默认城市名>");
                return 2;
            }
            settings.DefaultCity = args[0].Trim();
            SettingsSaveResult res = store.Save(settings);
            if (!res.Saved) { Console.Error.WriteLine("[错误] " + res.ErrorMessage); return 1; }
            Console.WriteLine("已保存默认城市 = " + settings.DefaultCity);
            return 0;
        }

        private static int CmdSetPersona(SettingsStore store, AssistantSettings settings, List<string> args)
        {
            if (args.Count == 0 || String.IsNullOrWhiteSpace(args[0]))
            {
                Console.WriteLine("用法：DesktopAssistant.exe set-persona <tomie|butler>");
                return 2;
            }
            string p = args[0].Trim().ToLowerInvariant();
            if (p != "tomie" && p != "butler")
            {
                Console.WriteLine("仅支持 tomie（川上富江冷艳管家）或 butler（标准干练管家）。");
                return 2;
            }
            settings.Persona = p;
            SettingsSaveResult res = store.Save(settings);
            if (!res.Saved) { Console.Error.WriteLine("[错误] " + res.ErrorMessage); return 1; }
            Console.WriteLine("已保存人设 = " + settings.Persona);
            return 0;
        }

        private static int CmdSetMode(SettingsStore store, AssistantSettings settings, List<string> args)
        {
            if (args.Count == 0 || String.IsNullOrWhiteSpace(args[0]))
            {
                Console.WriteLine("用法：DesktopAssistant.exe set-mode <voice|hotkey|off>");
                return 2;
            }
            string m = args[0].Trim().ToLowerInvariant();
            if (m != "voice" && m != "hotkey" && m != "off")
            {
                Console.WriteLine("仅支持 voice / hotkey / off。");
                return 2;
            }
            settings.WakeMode = m;
            SettingsSaveResult res = store.Save(settings);
            if (!res.Saved) { Console.Error.WriteLine("[错误] " + res.ErrorMessage); return 1; }
            Console.WriteLine("已保存默认唤醒模式 = " + settings.WakeMode);
            return 0;
        }


        private static int CmdSetVoice(SettingsStore store, AssistantSettings settings, List<string> args)
        {
            if (args.Count == 0 || String.IsNullOrWhiteSpace(args[0]))
            {
                Console.WriteLine("用法：DesktopAssistant.exe set-voice <voice_id>");
                return 2;
            }
            settings.VoiceId = args[0].Trim();
            SettingsSaveResult res = store.Save(settings);
            if (!res.Saved)
            {
                Console.Error.WriteLine("[错误] " + res.ErrorMessage);
                return 1;
            }
            Console.WriteLine("已保存 voice_id = " + settings.VoiceId);
            return 0;
        }

        private static int CmdApps(SettingsStore store, List<string> args)
        {
            string query = PopOptionValue(args, "--query");
            AppLauncher launcher = AppLauncher.CreateDefault(store);
            List<WhitelistAppEntry> apps = launcher.DiscoverWhitelist();

            if (!String.IsNullOrWhiteSpace(query))
            {
                WhitelistAppEntry match = launcher.FindBestMatch(query);
                if (match == null)
                {
                    Console.WriteLine("未匹配到白名单应用：" + query);
                    return 1;
                }
                Console.WriteLine("最佳匹配：" + match.Title + " [" + match.Key + "] -> " + match.Path);
                return 0;
            }

            Console.WriteLine("白名单应用列表（共 " + apps.Count + " 项，复用根目录 Catalog.cs 规则）：");
            for (int i = 0; i < apps.Count; i++)
            {
                WhitelistAppEntry a = apps[i];
                string aliasInfo = a.Aliases.Count > 0 ? (" | 别名: " + String.Join(",", a.Aliases)) : "";
                string catInfo = String.IsNullOrEmpty(a.CategoryId) ? "" : (" [" + a.CategoryId + "]");
                Console.WriteLine(String.Format("  {0,2}. {1}{2} -> {3}{4}", i + 1, a.Title, catInfo, a.Path, aliasInfo));
            }
            return 0;
        }

        private static int CmdLaunch(SettingsStore store, AssistantSettings settings, List<string> args)
        {
            bool dryRun = PopFlag(args, "--dry-run");
            string query = String.Join(" ", args).Trim();
            string reason;
            if (HighRiskActionGuard.IsForbiddenText(query, out reason) || L2ActionParser.IsNegated(query)
                || L2ActionParser.IsInquiry(query))
            {
                Console.WriteLine("未启动。请仅指定允许的软件名或别名。");
                return 2;
            }
            if (String.IsNullOrWhiteSpace(query))
            {
                Console.WriteLine("用法：DesktopAssistant.exe launch <软件名或别名> [--dry-run]");
                return 2;
            }

            AppLauncher launcher = AppLauncher.CreateDefault(store, settings, null);
            AppLaunchResult res = launcher.LaunchByQuery(query, dryRun, null);
            Console.WriteLine(res.Message);
            return res.Success ? 0 : 1;
        }


        private static int CmdLume()
        {
            LumeDataReader reader = new LumeDataReader();
            DateTime now = DateTime.Now;
            LumeSnapshot snap = reader.ReadSnapshot(now);
            Console.WriteLine("=== Lume v1.2.0 本地只读快照 ===");
            if (!snap.Available)
            {
                Console.WriteLine("未检测到 Lume 本地数据目录（%LOCALAPPDATA%\\LumeRemake\\data-location-v1.json）。");
                return 1;
            }
            Console.WriteLine("状态摘要  : " + reader.BuildStatusSummary(snap));
            Console.WriteLine("倒数日    : " + reader.BuildCountdownSummary(snap));
            Console.WriteLine("时钟样式  : " + snap.ClockStyle + (snap.ClockAvailableStyles.Count > 0 ? ("（可选：" + String.Join(", ", snap.ClockAvailableStyles.ToArray()) + "）") : ""));
            Console.WriteLine("Lume 未完成待办 " + snap.Pending.Count + " 项 " + snap.TodoStatus);
            foreach (var item in snap.Pending) Console.WriteLine("  - " + item.DueText + " " + item.Title);
            return 0;
        }

    }
}
