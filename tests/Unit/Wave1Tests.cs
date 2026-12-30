using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DesktopAssistant
{
    internal static class Wave1Tests
    {
        private static void Check(bool cond, string msg)
        {
            if (!cond) throw new Exception(msg);
        }

        private static string CreateTempDir(string tag)
        {
            string dir = Path.Combine(Path.GetTempPath(), "DesktopAssistant_W1_" + tag + "_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void TryDeleteDir(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }

        // ============================================================
        // T27: 8.4 多源白名单发现 + 热键探测与自然语言登记 + 动态 Lume 几何与抗红点图标匹配
        // ============================================================
        internal static void T27_PlanAAndMultiSource()
        {
            VerifyMultiSourceDiscoveryAndSecurity();
            VerifyGlobalHotkeyLevel2AndConfig();
            VerifyDynamicLumeGeometryAndBadgeResistantMatching();
        }

        private static void VerifyMultiSourceDiscoveryAndSecurity()
        {
            string dir = CreateTempDir("multisrc");
            try
            {
                string desktopDir = Path.Combine(dir, "desktop");
                string startMenuDir = Path.Combine(dir, "startmenu");
                string startMenuSub = Path.Combine(startMenuDir, "Tencent", "WeChat");
                Directory.CreateDirectory(desktopDir);
                Directory.CreateDirectory(startMenuSub);

                // 1. 桌面快捷方式全部隐藏或被删，但开始菜单子目录保留 .lnk（含应跳过的卸载快捷方式和受保护旧组件）
                string hiddenDesk = Path.Combine(desktopDir, "微信.lnk");
                File.WriteAllBytes(hiddenDesk, new byte[] { 1, 2, 3 });
                File.SetAttributes(hiddenDesk, FileAttributes.Hidden);

                File.WriteAllBytes(Path.Combine(startMenuSub, "微信.lnk"), new byte[] { 1, 2, 3 });
                File.WriteAllBytes(Path.Combine(startMenuSub, "卸载 微信.lnk"), new byte[] { 1, 2, 3 });
                File.WriteAllBytes(Path.Combine(startMenuDir, "DesktopDock.lnk"), new byte[] { 1, 2, 3 });

                // 2. 使用系统真实无害 notepad.exe + 危险 cmd.exe/powershell.exe 测试 App Paths 与本地缓存安全门禁
                string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                string sys32 = Environment.SystemDirectory;
                string notepadExe = Path.Combine(winDir, "notepad.exe");
                if (!File.Exists(notepadExe)) notepadExe = Path.Combine(sys32, "notepad.exe");
                string cmdExe = Path.Combine(sys32, "cmd.exe");
                string psExe = Path.Combine(sys32, @"WindowsPowerShell\v1.0\powershell.exe");

                string fakeLumeDir = Path.Combine(dir, "LumeRemake");
                Directory.CreateDirectory(fakeLumeDir);
                string fakeLumeExe = Path.Combine(fakeLumeDir, "Lume.exe");
                File.WriteAllBytes(fakeLumeExe, new byte[] { 0x4D, 0x5A, 0x90, 0x00 });

                string cachePath = Path.Combine(dir, "verified_apps.json");

                Func<IEnumerable<KeyValuePair<string, string>>> fakeAppPaths = delegate
                {
                    return new[]
                    {
                        new KeyValuePair<string, string>("notepad.exe", "\"" + notepadExe + "\""),
                        new KeyValuePair<string, string>("cmd.exe", cmdExe),
                        new KeyValuePair<string, string>("powershell.exe", psExe),
                        new KeyValuePair<string, string>("Lume.exe", fakeLumeExe)
                    };
                };

                AppLauncher launcher = new AppLauncher(
                    desktopDir, "", "", Path.Combine(dir, "aliases.json"),
                    new[] { startMenuDir }, true, cachePath, fakeAppPaths);

                List<WhitelistAppEntry> entries = launcher.DiscoverWhitelist();
                Check(entries.Exists(e => e.Title == "微信" && e.Source == "start_menu"),
                    "桌面快捷方式隐藏时必须从开始菜单递归发现微信.lnk");
                Check(!entries.Exists(e => e.Title.Contains("卸载")), "必须过滤开始菜单中的卸载快捷方式");
                Check(!entries.Exists(e => e.Title.Contains("DesktopDock")), "旧组件绝不得进入开始菜单白名单");
                Check(entries.Exists(e => e.Title == "记事本" && e.Source == "app_paths"),
                    "必须从 App Paths 发现合法本地应用 notepad.exe");
                Check(!entries.Exists(e => e.Path.Equals(cmdExe, StringComparison.OrdinalIgnoreCase)),
                    "App Paths 中的 cmd.exe 脚本宿主必须被拦截");
                Check(!entries.Exists(e => e.Path.Equals(psExe, StringComparison.OrdinalIgnoreCase)),
                    "App Paths 中的 powershell.exe 必须被拦截");
                Check(!entries.Exists(e => e.Path.Equals(fakeLumeExe, StringComparison.OrdinalIgnoreCase)),
                    "App Paths 中的 Lume.exe 必须被拦截");

                // 3. 受信任来源的 .exe 可通过 BuildSafeStartInfo 安全启动，且剥离敏感环境变量
                Environment.SetEnvironmentVariable("MINIMAX_API_KEY", "sk-temp-leak-test");
                try
                {
                    ProcessStartInfo captured = null;
                    AppLaunchResult rNote = launcher.LaunchByQuery("打开记事本", false, delegate (ProcessStartInfo psi) { captured = psi; });
                    Check(rNote.Success && captured != null && !captured.UseShellExecute &&
                          captured.FileName.Equals(notepadExe, StringComparison.OrdinalIgnoreCase),
                        "来自 App Paths 的受信任 .exe 应能安全启动");
                    Check(!captured.EnvironmentVariables.ContainsKey("MINIMAX_API_KEY"),
                        "启动白名单 .exe 时必须脱敏剥离 MINIMAX_API_KEY");
                }
                finally
                {
                    Environment.SetEnvironmentVariable("MINIMAX_API_KEY", null);
                }

                // 4. 本地已核验应用路径缓存：桌面、开始菜单和 App Paths 全部为空时，仍可从 verified_apps.json 发现并启动
                Check(launcher.RecordVerifiedAppPath("记事本", "记事本", notepadExe), "应能记录合法已核验应用路径缓存");
                Check(!launcher.RecordVerifiedAppPath("cmd", "cmd", cmdExe), "脚本宿主 cmd.exe 绝不得写入缓存");
                Check(!launcher.RecordVerifiedAppPath("Lume", "Lume", fakeLumeExe), "Lume 绝不得写入缓存");

                AppLauncher cacheOnlyLauncher = new AppLauncher(
                    Path.Combine(dir, "empty_desktop"), "", "", Path.Combine(dir, "aliases.json"),
                    null, false, cachePath, null);
                List<WhitelistAppEntry> cachedList = cacheOnlyLauncher.DiscoverWhitelist();
                Check(cachedList.Exists(e => e.Title == "记事本" && e.Source == "verified_cache"),
                    "无桌面/开始菜单/App Paths 时应从 verified_apps.json 缓存恢复发现");
                ProcessStartInfo cachePsi = null;
                Check(cacheOnlyLauncher.LaunchByQuery("打开记事本", false, delegate (ProcessStartInfo psi) { cachePsi = psi; }).Success &&
                      cachePsi != null && cachePsi.FileName.Equals(notepadExe, StringComparison.OrdinalIgnoreCase),
                    "来自 verified_apps.json 缓存的已核验 .exe 应能正常启动");

                // 5. 未经可信源直接构造 .exe 条目必须继续被 BuildSafeStartInfo 拒绝
                bool blockedUntrusted = false;
                try
                {
                    new WhitelistAppEntry { Key = "note", Title = "记事本", Path = notepadExe }.BuildSafeStartInfo();
                }
                catch (UnauthorizedAccessException)
                {
                    blockedUntrusted = true;
                }
                Check(blockedUntrusted, "未经可信源发现的任意 .exe 条目必须被 BuildSafeStartInfo 拒绝");
            }
            finally
            {
                TryDeleteDir(dir);
            }
        }

        private static void VerifyGlobalHotkeyLevel2AndConfig()
        {
            string dir = CreateTempDir("hotkeys");
            try
            {
                SettingsStore store = new SettingsStore(dir);
                AssistantSettings cfg = new AssistantSettings();
                Check(AppLauncher.ResolveConfiguredAppHotkey(cfg, "微信") == "Ctrl+Alt+W", "默认配置应含微信 Ctrl+Alt+W");
                Check(AppLauncher.ResolveConfiguredAppHotkey(cfg, "WeChat") == "Ctrl+Alt+W", "WeChat 别名应解析到微信热键");

                // 1. 方案 A 第 2 级热键探测与触发（0 真实按键，通过委托模拟）
                int sendCalls = 0;
                uint sentMods = 0, sentVk = 0;
                IntPtr hwnd;
                bool ambig;
                string[] ownHotkeys = new[] { "Ctrl+Alt+J", "Ctrl+Alt+Space", "Ctrl+Alt+K" };

                // 1a. 未注册热键：不得发按键
                bool unregOk = WindowActivator.TryActivateViaGlobalHotkey(
                    "QQ", new[] { "QQ" }, "Ctrl+Alt+Z", ownHotkeys, out hwnd, out ambig,
                    spec => false,
                    (m, k) => { sendCalls++; },
                    (p, ms) => Tuple.Create(true, new IntPtr(99), false));
                Check(!unregOk && sendCalls == 0, "热键未注册时不得盲发按键");

                // 1b. 与助手自身热键冲突：直接跳过不发按键
                bool conflictOk = WindowActivator.TryActivateViaGlobalHotkey(
                    "QQ", new[] { "QQ" }, "Ctrl+Alt+J", ownHotkeys, out hwnd, out ambig,
                    spec => true,
                    (m, k) => { sendCalls++; },
                    (p, ms) => Tuple.Create(true, new IntPtr(99), false));
                Check(!conflictOk && sendCalls == 0, "与助手自身热键冲突时必须跳过");

                // 1c. 已注册热键：触发一次并校验主窗弹出
                bool hitOk = WindowActivator.TryActivateViaGlobalHotkey(
                    "微信", new[] { "Weixin", "WeChat" }, "Ctrl+Alt+W", ownHotkeys, out hwnd, out ambig,
                    spec => spec == "Ctrl+Alt+W",
                    (m, k) => { sendCalls++; sentMods = m; sentVk = k; },
                    (p, ms) => Tuple.Create(true, new IntPtr(777), false));
                Check(hitOk && sendCalls == 1 && sentVk == (uint)'W' && hwnd == new IntPtr(777) && !ambig,
                    "已注册热键应准确发送一次组合键并返回校验后的主窗句柄");

                // 1d. 触发后出现多账号歧义：不得返回成功且透传 isAmbiguous
                bool ambigOk = WindowActivator.TryActivateViaGlobalHotkey(
                    "QQ", new[] { "QQ" }, "Ctrl+Alt+Z", ownHotkeys, out hwnd, out ambig,
                    spec => true,
                    (m, k) => { sendCalls++; },
                    (p, ms) => Tuple.Create(false, IntPtr.Zero, true));
                Check(!ambigOk && ambig, "热键触发后出现多主窗必须回报歧义");

                // 2. 自然语言热键登记、查询、冲突拦截、禁区拦截与持久化
                IntentRouter router = new IntentRouter(store, cfg, new AppLauncher(dir, "", "", ""), null, null, null, new BrainService(), null);
                RouteResult rSet = router.Route("记住 QQ 的唤起热键是 Ctrl+Alt+Z", false, true);
                Check(rSet.Channel == RouteChannel.LocalFastPath && cfg.AppHotkeys["QQ"] == "Ctrl+Alt+Z",
                    "自然语言登记 QQ 热键失败：" + rSet.ReplyText);

                SettingsLoadResult reloaded = store.Load();
                Check(reloaded.Settings.AppHotkeys.ContainsKey("QQ") && reloaded.Settings.AppHotkeys["QQ"] == "Ctrl+Alt+Z",
                    "登记的热键必须原子持久化到 settings.json");

                RouteResult rQuery = router.Route("QQ 的唤起热键是什么", false, true);
                Check(rQuery.ReplyText.Contains("Ctrl+Alt+Z"), "查询热键应返回已登记的组合键");

                RouteResult rSelfConflict = router.Route("记住 QQ 的唤起热键是 Ctrl+Alt+J", false, true);
                Check(rSelfConflict.IntentName == "app.hotkey_conflict" && cfg.AppHotkeys["QQ"] == "Ctrl+Alt+Z",
                    "登记与助手冲突的热键必须拒绝且不覆盖原值");

                RouteResult rBlockOld = router.Route("记住 DesktopDock 的唤起热键是 Ctrl+Alt+D", false, true);
                Check(rBlockOld.Channel == RouteChannel.SecurityBlocked, "禁止为旧桌面组件登记热键");

                RouteResult rClear = router.Route("忘记 QQ 的唤起热键", false, true);
                Check(rClear.IntentName == "app.hotkey_clear" && !cfg.AppHotkeys.ContainsKey("QQ"),
                    "忘记热键应正确清除并保存");
            }
            finally
            {
                TryDeleteDir(dir);
            }
        }

        private static void VerifyDynamicLumeGeometryAndBadgeResistantMatching()
        {
            // 1. 动态 Lume Dock/MenuBar 实时矩形定位测试（纯模拟几何，0 真实 Lume 操作）
            Rectangle mainMon200 = new Rectangle(0, 0, 2880, 1800);
            Rectangle leftMon150 = new Rectangle(-1920, 0, 1920, 1080);

            LumeBarWindowInfo bottomDock = new LumeBarWindowInfo
            {
                Hwnd = new IntPtr(10), ProcessName = "Lume", Title = "Lume Dock",
                WindowRectPx = new Rectangle(440, 1660, 2000, 120), MonitorBoundsPx = mainMon200, DpiScale = 2.0
            };
            LumeBarWindowInfo topMenu = new LumeBarWindowInfo
            {
                Hwnd = new IntPtr(11), ProcessName = "Lume", Title = "Lume MenuBar",
                WindowRectPx = new Rectangle(0, 0, 2880, 60), MonitorBoundsPx = mainMon200, DpiScale = 2.0
            };
            LumeBarWindowInfo leftDock = new LumeBarWindowInfo
            {
                Hwnd = new IntPtr(12), ProcessName = "Lume", Title = "Lume Dock Left",
                WindowRectPx = new Rectangle(-1912, 120, 90, 840), MonitorBoundsPx = leftMon150, DpiScale = 1.5
            };
            LumeBarWindowInfo rightDock = new LumeBarWindowInfo
            {
                Hwnd = new IntPtr(13), ProcessName = "Lume", Title = "Lume Dock Right",
                WindowRectPx = new Rectangle(2760, 200, 104, 1400), MonitorBoundsPx = mainMon200, DpiScale = 2.0
            };
            LumeBarWindowInfo topDock = new LumeBarWindowInfo
            {
                Hwnd = new IntPtr(14), ProcessName = "Lume", Title = "Lume Dock Top",
                WindowRectPx = new Rectangle(600, 12, 1680, 110), MonitorBoundsPx = mainMon200, DpiScale = 2.0
            };
            // 干扰窗口：灵动岛、倒数日组件、Lume 设置壳层、毛玻璃共享底板与外层 Dock 容器，必须全部排除
            LumeBarWindowInfo dynamicIsland = new LumeBarWindowInfo
            {
                Hwnd = new IntPtr(20), ProcessName = "Lume", Title = "Island",
                WindowRectPx = new Rectangle(1140, 12, 600, 72), MonitorBoundsPx = mainMon200, DpiScale = 2.0
            };
            LumeBarWindowInfo countdownWidget = new LumeBarWindowInfo
            {
                Hwnd = new IntPtr(21), ProcessName = "Lume", Title = "Countdown",
                WindowRectPx = new Rectangle(2080, 1312, 400, 190), MonitorBoundsPx = mainMon200, DpiScale = 2.0
            };
            LumeBarWindowInfo settingsShell = new LumeBarWindowInfo
            {
                Hwnd = new IntPtr(22), ProcessName = "Lume", ClassName = "Lume.Remake.SettingsShell", Title = "Lume 设置",
                WindowRectPx = new Rectangle(200, 0, 2400, 80), MonitorBoundsPx = mainMon200, DpiScale = 2.0
            };
            LumeBarWindowInfo topGlassBackdrop = new LumeBarWindowInfo
            {
                Hwnd = new IntPtr(23), ProcessName = "LumeShell", ClassName = "LumeSharedMaterialSurfaceV1", Title = "Lume Liquid Glass",
                WindowRectPx = new Rectangle(0, 0, 2880, 124), MonitorBoundsPx = mainMon200, DpiScale = 2.0
            };
            LumeBarWindowInfo dockOuterOverlay = new LumeBarWindowInfo
            {
                Hwnd = new IntPtr(24), ProcessName = "LumeShell", ClassName = "LumeNativeDesktopDock", Title = "Lume Dock",
                WindowRectPx = new Rectangle(109, 1544, 2661, 140), MonitorBoundsPx = mainMon200, DpiScale = 2.0
            };

            string role;
            LumeBarEdge edge;
            Check(LumeTrayIconMatcher.ClassifyBarWindow(bottomDock, out role, out edge) && role == "dock" && edge == LumeBarEdge.Bottom, "应识别底部 Dock");
            Check(LumeTrayIconMatcher.ClassifyBarWindow(topMenu, out role, out edge) && role == "menubar" && edge == LumeBarEdge.Top, "应识别顶部 MenuBar");
            Check(LumeTrayIconMatcher.ClassifyBarWindow(leftDock, out role, out edge) && role == "dock" && edge == LumeBarEdge.Left, "应识别负坐标副屏左侧 Dock");
            Check(LumeTrayIconMatcher.ClassifyBarWindow(rightDock, out role, out edge) && role == "dock" && edge == LumeBarEdge.Right, "应识别右侧 Dock");
            Check(LumeTrayIconMatcher.ClassifyBarWindow(topDock, out role, out edge) && role == "dock" && edge == LumeBarEdge.Top, "应识别顶部 Dock");
            Check(!LumeTrayIconMatcher.ClassifyBarWindow(dynamicIsland, out role, out edge), "居中灵动岛不得误判为通知区栏");
            Check(!LumeTrayIconMatcher.ClassifyBarWindow(countdownWidget, out role, out edge), "桌面倒数日组件不得误判为通知区栏");
            Check(!LumeTrayIconMatcher.ClassifyBarWindow(settingsShell, out role, out edge), "Lume 设置窗不得误判为通知区栏");
            Check(!LumeTrayIconMatcher.ClassifyBarWindow(topGlassBackdrop, out role, out edge), "LumeSharedMaterialSurfaceV1 毛玻璃底板不得误判为通知区栏");
            Check(!LumeTrayIconMatcher.ClassifyBarWindow(dockOuterOverlay, out role, out edge), "LumeNativeDesktopDock 外层容器不得误判为通知区栏");

            // 防误点 Dock 固定启动图标：最大候选尺度限制在托盘小图标范围（<=56px @200%DPI），且 Dock 禁止回退整条全扫
            List<int> scales200 = LumeTrayIconMatcher.BuildCandidateScales(2.0, 2284, 141);
            Check(scales200.Count > 0 && scales200.Max() <= 56, "200% DPI 托盘候选尺度不得扩大到 72px 固定 Dock 启动图标尺寸");
            Check(!LumeTrayIconMatcher.AllowsFullBarFallback(new NotificationSearchRegion { Role = "dock", Edge = LumeBarEdge.Bottom }),
                "Dock 禁止第二轮整条全扫，防止误点左侧固定 .lnk 启动图标");
            Check(LumeTrayIconMatcher.AllowsFullBarFallback(new NotificationSearchRegion { Role = "menubar", Edge = LumeBarEdge.Top }),
                "MenuBar 仍允许整条回退扫描");

            // 1b. Win11 隐藏任务栏 DesktopWindowContentBridge + 溢出托盘按钮选择与多账号歧义防护（0 真实 UIA 点击）
            VerifyNativeTrayBridgeSelection();

            // 当 Dock 通知区开启时 Dock 优先，且搜索条带位于右侧/底端
            List<NotificationSearchRegion> regsDockFirst = LumeTrayIconMatcher.ComputeNotificationRegions(
                new[] { topMenu, bottomDock, dynamicIsland, countdownWidget, settingsShell },
                new LumeBarLayoutConfig { DockEnabled = true, DockNotificationArea = true, DockPositionHint = "bottom", MenuBarEnabled = true });
            Check(regsDockFirst.Count == 2 && regsDockFirst[0].Role == "dock" && regsDockFirst[0].Edge == LumeBarEdge.Bottom,
                "Dock 通知区开启时应优先底部 Dock");
            Check(regsDockFirst[0].PrimaryStripPx.Right == bottomDock.WindowRectPx.Right &&
                  regsDockFirst[0].PrimaryStripPx.Width < bottomDock.WindowRectPx.Width,
                "水平 Dock 优先搜索条带应定位在右端通知区");

            // 当 dock.json showNotificationArea=false 时自动跳过 Dock 回退到 MenuBar
            List<NotificationSearchRegion> regsMenuOnly = LumeTrayIconMatcher.ComputeNotificationRegions(
                new[] { topMenu, bottomDock },
                new LumeBarLayoutConfig { DockEnabled = true, DockNotificationArea = false, MenuBarEnabled = true, MenuBarNotificationArea = true });
            Check(regsMenuOnly.Count == 1 && regsMenuOnly[0].Role == "menubar",
                "Dock 通知区关闭时必须只读适配切到 MenuBar");

            // 垂直左侧 Dock（150% 负坐标副屏）通知区条带应位于底端且不越出副屏
            List<NotificationSearchRegion> regsLeft = LumeTrayIconMatcher.ComputeNotificationRegions(
                new[] { leftDock },
                new LumeBarLayoutConfig { DockEnabled = true, DockNotificationArea = true, DockPositionHint = "left" });
            Check(regsLeft.Count == 1 && regsLeft[0].Edge == LumeBarEdge.Left &&
                  regsLeft[0].PrimaryStripPx.Bottom == leftDock.WindowRectPx.Bottom &&
                  leftMon150.Contains(regsLeft[0].PrimaryStripPx),
                "左侧垂直 Dock 应动态定位到底端通知区且处于负坐标副屏内");

            // 2. 纯本地多尺度模板匹配 + 抗未读红点角标合成图像测试（0 截屏、0 真实 Lume）
            using (Bitmap wechatTemplate = CreateSyntheticWeChatIcon(48))
            using (Bitmap distractorA = CreateSyntheticBlueGearIcon(48))
            using (Bitmap distractorB = CreateSyntheticOrangeNoteIcon(48))
            {
                // 2a. 200% DPI 暗色通知区条带（含 40px 缩放目标图标 + 干扰图标，无红点）
                using (Bitmap sceneClean = CreateSyntheticTrayStrip(360, 76, Color.FromArgb(24, 26, 32),
                    new[] {
                        Tuple.Create(distractorA, new Rectangle(30, 18, 40, 40), false),
                        Tuple.Create(wechatTemplate, new Rectangle(150, 18, 40, 40), false),
                        Tuple.Create(distractorB, new Rectangle(250, 18, 40, 40), false)
                    }))
                {
                    IconMatchResult hitClean = LumeTrayIconMatcher.MatchIconInImage(sceneClean, wechatTemplate, 2.0);
                    Check(hitClean.Matched && Math.Abs(hitClean.CenterX - 170) <= 3 && Math.Abs(hitClean.CenterY - 38) <= 3,
                        String.Format("无红点 200% DPI 模板匹配偏差过大：matched={0}, center=({1},{2}), score={3:0.00}",
                            hitClean.Matched, hitClean.CenterX, hitClean.CenterY, hitClean.Score));
                }

                // 2b. 叠加右上角醒目未读红点角标 + 浅色半透明背景 + 150% DPI (30px 尺寸)
                using (Bitmap sceneBadge = CreateSyntheticTrayStrip(300, 64, Color.FromArgb(232, 236, 242),
                    new[] {
                        Tuple.Create(distractorA, new Rectangle(24, 17, 30, 30), false),
                        Tuple.Create(distractorB, new Rectangle(96, 17, 30, 30), true),
                        Tuple.Create(wechatTemplate, new Rectangle(190, 17, 30, 30), true)
                    }))
                {
                    IconMatchResult hitBadge = LumeTrayIconMatcher.MatchIconInImage(sceneBadge, wechatTemplate, 1.5);
                    Check(hitBadge.Matched && Math.Abs(hitBadge.CenterX - 205) <= 3 && Math.Abs(hitBadge.CenterY - 32) <= 3,
                        String.Format("叠加未读红点后应仍精准命中微信图标：matched={0}, center=({1},{2}), score={3:0.00}, zncc={4:0.00}",
                            hitBadge.Matched, hitBadge.CenterX, hitBadge.CenterY, hitBadge.Score, hitBadge.Zncc));
                }

                // 2c. 条带中没有目标图标（只有干扰图标）必须返回未命中，绝不乱点
                using (Bitmap sceneMissing = CreateSyntheticTrayStrip(300, 64, Color.FromArgb(28, 30, 36),
                    new[] {
                        Tuple.Create(distractorA, new Rectangle(40, 16, 32, 32), false),
                        Tuple.Create(distractorB, new Rectangle(140, 16, 32, 32), true)
                    }))
                {
                    IconMatchResult miss = LumeTrayIconMatcher.MatchIconInImage(sceneMissing, wechatTemplate, 1.5);
                    Check(!miss.Matched,
                        String.Format("目标图标不存在时绝不得误命中：score={0:0.00}, zncc={1:0.00}", miss.Score, miss.Zncc));
                }
            }
        }

        private static void VerifyNativeTrayBridgeSelection()
        {
            string[] qqKw = WindowActivator.ResolveTrayIconKeywords("QQ");
            string[] wxKw = WindowActivator.ResolveTrayIconKeywords("微信");

            // 模拟本机实测 Win11 隐藏任务栏 DesktopWindowContentBridge 暴露的按钮序列
            List<WindowActivator.TrayButtonSnapshot> bridgeButtons = new List<WindowActivator.TrayButtonSnapshot>
            {
                new WindowActivator.TrayButtonSnapshot { Name = "开始", AutomationId = "StartButton", ClassName = "ToggleButton", IsEnabled = true, CanInvoke = false, IsTrayIconButton = false },
                new WindowActivator.TrayButtonSnapshot { Name = "QQ 已固定", AutomationId = "Appid: Tencent.QQ", ClassName = "Taskbar.TaskListButtonAutomationPeer", IsEnabled = true, CanInvoke = false, IsTrayIconButton = false },
                new WindowActivator.TrayButtonSnapshot { Name = "显示隐藏的图标", AutomationId = "SystemTrayIcon", ClassName = "SystemTray.NormalButton", IsEnabled = true, CanInvoke = true, IsTrayIconButton = true },
                new WindowActivator.TrayButtonSnapshot { Name = "音量 扬声器: 25%", AutomationId = "SystemTrayIcon", ClassName = "SystemTray.OmniButtonCenter", IsEnabled = true, CanInvoke = true, IsTrayIconButton = true }
            };

            int matchedIdx, chevronIdx;
            WindowActivator.TrayButtonSelectionOutcome mainSel = WindowActivator.SelectTrayTargetFromButtons(
                bridgeButtons, qqKw, false, out matchedIdx, out chevronIdx);
            Check(mainSel == WindowActivator.TrayButtonSelectionOutcome.None && matchedIdx == -1 && chevronIdx == 2,
                "主任务栏桥接按钮不得把已固定 Appid 按钮当托盘图标，且必须准确识别 Win11「显示隐藏的图标」展开按钮");

            // 模拟 Win11 溢出托盘面板（含不可见双向控制符、QQ、QQ音乐、微信、企业微信）
            List<WindowActivator.TrayButtonSnapshot> overflowSingleQq = new List<WindowActivator.TrayButtonSnapshot>
            {
                new WindowActivator.TrayButtonSnapshot { Name = "QQ音乐", AutomationId = "NotifyItemIcon", ClassName = "SystemTray.NormalButton", IsEnabled = true, CanInvoke = true, IsTrayIconButton = true },
                new WindowActivator.TrayButtonSnapshot { Name = "\u200EQQ: 测试账号(12345)", AutomationId = "NotifyItemIcon", ClassName = "SystemTray.NormalButton", IsEnabled = true, CanInvoke = true, IsTrayIconButton = true },
                new WindowActivator.TrayButtonSnapshot { Name = "企业微信", AutomationId = "NotifyItemIcon", ClassName = "SystemTray.NormalButton", IsEnabled = true, CanInvoke = true, IsTrayIconButton = true },
                new WindowActivator.TrayButtonSnapshot { Name = "微信", AutomationId = "NotifyItemIcon", ClassName = "SystemTray.NormalButton", IsEnabled = true, CanInvoke = true, IsTrayIconButton = true }
            };

            WindowActivator.TrayButtonSelectionOutcome ovQq = WindowActivator.SelectTrayTargetFromButtons(
                overflowSingleQq, qqKw, true, out matchedIdx, out chevronIdx);
            Check(ovQq == WindowActivator.TrayButtonSelectionOutcome.MatchedSingle && matchedIdx == 1,
                "溢出托盘必须精准命中带双向控制符的 QQ 图标，绝不误中 QQ音乐");

            WindowActivator.TrayButtonSelectionOutcome ovWx = WindowActivator.SelectTrayTargetFromButtons(
                overflowSingleQq, wxKw, true, out matchedIdx, out chevronIdx);
            Check(ovWx == WindowActivator.TrayButtonSelectionOutcome.MatchedSingle && matchedIdx == 3,
                "溢出托盘必须精准命中微信图标，绝不误中企业微信");

            // 多账号 QQ 同在溢出托盘时，必须回报歧义，严禁盲选其一
            List<WindowActivator.TrayButtonSnapshot> overflowMultiQq = new List<WindowActivator.TrayButtonSnapshot>
            {
                new WindowActivator.TrayButtonSnapshot { Name = "QQ: 账号A(111)", AutomationId = "NotifyItemIcon", ClassName = "SystemTray.NormalButton", IsEnabled = true, CanInvoke = true, IsTrayIconButton = true },
                new WindowActivator.TrayButtonSnapshot { Name = "QQ: 账号B(222)", AutomationId = "NotifyItemIcon", ClassName = "SystemTray.NormalButton", IsEnabled = true, CanInvoke = true, IsTrayIconButton = true }
            };
            WindowActivator.TrayButtonSelectionOutcome ovAmbig = WindowActivator.SelectTrayTargetFromButtons(
                overflowMultiQq, qqKw, true, out matchedIdx, out chevronIdx);
            Check(ovAmbig == WindowActivator.TrayButtonSelectionOutcome.AmbiguousMultiple && matchedIdx == -1,
                "溢出托盘存在多个已登录 QQ 账号图标时必须回报歧义，严禁盲选");

            Check(WindowActivator.IsTrayOverflowChevron("显示隐藏的图标", "SystemTrayIcon", "SystemTray.NormalButton"),
                "应识别 Win11 中文托盘展开按钮");
            Check(WindowActivator.IsTrayOverflowChevron("", "SystemTrayChevron", "SystemTray.NormalButton"),
                "应识别 SystemTrayChevron AutomationId");
        }

        private static Bitmap CreateSyntheticWeChatIcon(int size)
        {
            Bitmap bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                // 绿色圆角底 + 双白气泡特征
                using (SolidBrush bg = new SolidBrush(Color.FromArgb(255, 7, 193, 96)))
                {
                    g.FillEllipse(bg, 3, 3, size - 6, size - 6);
                }
                using (SolidBrush white = new SolidBrush(Color.White))
                {
                    g.FillEllipse(white, size * 0.18f, size * 0.22f, size * 0.44f, size * 0.36f);
                    g.FillEllipse(white, size * 0.42f, size * 0.44f, size * 0.38f, size * 0.32f);
                }
                using (SolidBrush eye = new SolidBrush(Color.FromArgb(255, 7, 193, 96)))
                {
                    g.FillEllipse(eye, size * 0.30f, size * 0.35f, size * 0.08f, size * 0.08f);
                    g.FillEllipse(eye, size * 0.45f, size * 0.35f, size * 0.08f, size * 0.08f);
                }
            }
            return bmp;
        }

        private static Bitmap CreateSyntheticBlueGearIcon(int size)
        {
            Bitmap bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (SolidBrush blue = new SolidBrush(Color.FromArgb(255, 36, 128, 224)))
                {
                    g.FillRectangle(blue, 6, 6, size - 12, size - 12);
                }
                using (Pen p = new Pen(Color.White, 3f))
                {
                    g.DrawLine(p, 10, 10, size - 10, size - 10);
                    g.DrawLine(p, size - 10, 10, 10, size - 10);
                }
            }
            return bmp;
        }

        private static Bitmap CreateSyntheticOrangeNoteIcon(int size)
        {
            Bitmap bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (SolidBrush orange = new SolidBrush(Color.FromArgb(255, 240, 140, 32)))
                {
                    g.FillPolygon(orange, new[] { new Point(size / 2, 4), new Point(size - 4, size - 6), new Point(4, size - 6) });
                }
                using (SolidBrush dark = new SolidBrush(Color.FromArgb(255, 60, 40, 20)))
                {
                    g.FillRectangle(dark, size * 0.42f, size * 0.45f, size * 0.16f, size * 0.35f);
                }
            }
            return bmp;
        }

        private static Bitmap CreateSyntheticTrayStrip(int width, int height, Color bgColor, Tuple<Bitmap, Rectangle, bool>[] icons)
        {
            Bitmap bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.Clear(bgColor);
                for (int i = 0; i < icons.Length; i++)
                {
                    Rectangle r = icons[i].Item2;
                    g.DrawImage(icons[i].Item1, r);
                    if (icons[i].Item3)
                    {
                        // 叠加右上角醒目未读红点角标（含白点模拟数字）
                        int d = Math.Max(8, r.Width / 3);
                        using (SolidBrush red = new SolidBrush(Color.FromArgb(255, 245, 42, 42)))
                        {
                            g.FillEllipse(red, r.Right - d + 1, r.Top - 1, d, d);
                        }
                        using (SolidBrush dot = new SolidBrush(Color.White))
                        {
                            g.FillEllipse(dot, r.Right - d / 2 - 1, r.Top + d / 2 - 2, 3, 3);
                        }
                    }
                }
            }
            return bmp;
        }

        // ============================================================
        // T28: 8.6 两档白名单应用关闭、安全禁区与 15 秒确认卡（0 真实杀进程）
        // ============================================================
        private sealed class FakeCloseBackend : IAppCloseBackend
        {
            public List<CloseProcessInfo> Processes = new List<CloseProcessInfo>();
            public List<CloseWindowCandidate> Windows = new List<CloseWindowCandidate>();
            public List<IntPtr> ClosedHwnds = new List<IntPtr>();
            public List<uint> TerminatedPids = new List<uint>();

            public List<CloseProcessInfo> FindProcesses(string[] processNames)
            {
                HashSet<string> set = new HashSet<string>(processNames ?? new string[0], StringComparer.OrdinalIgnoreCase);
                return Processes.Where(p => set.Contains(p.ProcessName)).ToList();
            }

            public List<CloseWindowCandidate> FindVisibleMainWindows(string[] processNames)
            {
                HashSet<string> set = new HashSet<string>(processNames ?? new string[0], StringComparer.OrdinalIgnoreCase);
                return Windows.Where(w => w.IsVisible && set.Contains(w.ProcessName)).ToList();
            }

            public bool SendWmClose(IntPtr hwnd)
            {
                ClosedHwnds.Add(hwnd);
                return true;
            }

            public bool WaitProcessExit(uint pid, int timeoutMs)
            {
                return false;
            }

            public bool TerminateProcess(uint pid)
            {
                TerminatedPids.Add(pid);
                Processes.RemoveAll(p => p.ProcessId == pid);
                return true;
            }
        }

        private sealed class FakeConfirmCardClient : IIslandControlClient
        {
            public string NextStatus = "pending";
            public string NextActionId = "";
            public List<string> Calls = new List<string>();
            public string PipeName { get { return "fake-quit-card"; } }
            public IslandPipeResponse Ping() { return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse GetStatus() { return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse MediaGetState(out MediaStateInfo state) { state = new MediaStateInfo(); return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse MediaPlayPause() { return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse MediaPlay() { return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse MediaPause() { return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse MediaNext() { return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse MediaPrev() { return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse AudioGetState(out AudioStateInfo state) { state = new AudioStateInfo { Available = true, Percent = 50 }; return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse AudioVolumeDelta(int d) { return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse AudioSetVolume(int p) { return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse AudioSetMute(bool? m) { Calls.Add("audio.mute:" + m); return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse FocusGetState(out FocusStateInfo state) { state = new FocusStateInfo { Status = "idle" }; return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse FocusStart(int m) { return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse FocusPause() { return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse FocusResume() { return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse FocusReset() { Calls.Add("focus.reset"); return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse SetAssistantState(string state, string title, string text, string subtext, int level, int ttlMs, bool? micOwned, string confirmId, List<AssistantCardAction> actions, bool passive)
            {
                Calls.Add("card:" + state);
                return new IslandPipeResponse { Ok = true };
            }
            public IslandPipeResponse ClearAssistantState(bool? micOwned, bool passive) { return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse GetConfirmResult(string confirmId, out ConfirmResultInfo result)
            {
                result = new ConfirmResultInfo { ConfirmId = confirmId, Status = NextStatus, ActionId = NextActionId };
                return new IslandPipeResponse { Ok = true };
            }
            public IslandPipeResponse SetTheme(string themeId) { return new IslandPipeResponse { Ok = true }; }
        }

        internal static void T28_TwoTierAppClose()
        {
            string dir = CreateTempDir("appclose");
            try
            {
                SettingsStore store = new SettingsStore(dir);
                AssistantSettings cfg = new AssistantSettings { EnableL2ActionAgent = true };
                FakeCloseBackend fakeClose = new FakeCloseBackend();
                FakeConfirmCardClient fakeIsland = new FakeConfirmCardClient();
                IntentRouter router = new IntentRouter(
                    store, cfg, new AppLauncher(dir, "", "", ""), fakeIsland,
                    null, null, new BrainService(), null, null, new LumeDataReader(dir));
                router.AppCloseBackend = fakeClose;

                // 1. 路由防冲突与受保护禁区全负例（0 WM_CLOSE, 0 TerminateProcess）
                RouteResult qAsk = router.Route("怎么关闭微信", false, true);
                Check(qAsk.IntentName == "local.guide", "「怎么关闭微信」应走询问说明：" + qAsk.IntentName);

                RouteResult qNeg = router.Route("别关 QQ", false, true);
                Check(qNeg.IntentName == "local.cancel", "「别关 QQ」应走取消：" + qNeg.IntentName);

                RouteResult qMute = router.Route("关闭声音", false, true);
                Check(qMute.IntentName == "audio.mute" && fakeIsland.Calls.Contains("audio.mute:True"),
                    "「关闭声音」应走音量静音而非应用关闭：" + qMute.IntentName);

                RouteResult qFocus = router.Route("结束专注", false, true);
                Check(qFocus.IntentName == "focus.reset" && fakeIsland.Calls.Contains("focus.reset"),
                    "「结束专注」应走专注控制：" + qFocus.IntentName);

                RouteResult qWidget = router.Route("关闭天气组件", false, true);
                Check(qWidget.Channel == RouteChannel.L2ActionRequest && qWidget.ActionRequest != null &&
                      qWidget.ActionRequest.ActionType == "lume_control",
                    "「关闭天气组件」应走 Lume 组件分支而非应用关闭");

                foreach (string forbiddenClose in new[]
                {
                    "关闭 Lume", "彻底退出 Lume", "关闭系统资源管理器", "结束 explorer 进程",
                    "关闭 DesktopDock", "彻底退出 DesktopSuite", "关闭 DesktopAssistant",
                    "关闭贾维斯", "结束 listen.py 进程", "关闭 dwm", "彻底退出 csrss"
                })
                {
                    RouteResult blk = router.Route(forbiddenClose, false, true);
                    Check(blk.Channel == RouteChannel.SecurityBlocked,
                        "受保护进程关闭必须硬拦截：" + forbiddenClose + " -> " + blk.Channel + "/" + blk.IntentName);
                }
                Check(fakeClose.ClosedHwnds.Count == 0 && fakeClose.TerminatedPids.Count == 0,
                    "所有负例与受保护禁区必须保持 0 WM_CLOSE、0 进程终止");

                // 2. 档位 1 温和关窗 + 严格身份匹配（关 QQ 绝不误关 QQ音乐，关微信绝不误关企业微信）
                fakeClose.Processes.AddRange(new[]
                {
                    new CloseProcessInfo { ProcessId = 101, ProcessName = "QQ", ExecutablePath = @"C:\Apps\QQ\QQ.exe" },
                    new CloseProcessInfo { ProcessId = 102, ProcessName = "QQMusic", ExecutablePath = @"C:\Apps\QQMusic\QQMusic.exe" },
                    new CloseProcessInfo { ProcessId = 103, ProcessName = "Weixin", ExecutablePath = @"C:\Apps\Weixin\Weixin.exe" },
                    new CloseProcessInfo { ProcessId = 104, ProcessName = "WXWork", ExecutablePath = @"C:\Apps\WXWork\WXWork.exe" },
                    new CloseProcessInfo { ProcessId = 105, ProcessName = "notepad", ExecutablePath = @"C:\Windows\notepad.exe" }
                });
                fakeClose.Windows.AddRange(new[]
                {
                    new CloseWindowCandidate { Hwnd = new IntPtr(1001), ProcessId = 101, ProcessName = "QQ", Title = "QQ", IsVisible = true, Width = 960, Height = 700 },
                    new CloseWindowCandidate { Hwnd = new IntPtr(1002), ProcessId = 102, ProcessName = "QQMusic", Title = "QQ音乐", IsVisible = true, Width = 1000, Height = 680 },
                    new CloseWindowCandidate { Hwnd = new IntPtr(1004), ProcessId = 104, ProcessName = "WXWork", Title = "企业微信", IsVisible = true, Width = 900, Height = 650 },
                    new CloseWindowCandidate { Hwnd = new IntPtr(1005), ProcessId = 105, ProcessName = "notepad", Title = "未命名 - 记事本", IsVisible = true, Width = 700, Height = 500 }
                });

                // 2a. 「关闭 QQ」（含空格）只给 QQ 句柄 1001 发 WM_CLOSE，绝不影响 QQMusic (1002)
                RouteResult closeQq = router.Route("关闭 QQ", false, true);
                Check(closeQq.Channel == RouteChannel.LocalFastPath && closeQq.IntentName == "app.close" &&
                      fakeClose.ClosedHwnds.Count == 1 && fakeClose.ClosedHwnds[0] == new IntPtr(1001) &&
                      fakeClose.TerminatedPids.Count == 0,
                    "「关闭 QQ」应仅向 QQ 主窗发一次 WM_CLOSE，不影响 QQ音乐：" + closeQq.ReplyText);

                // 2b. 微信在托盘运行（0 可见主窗），即使企业微信有可见窗，「关闭微信」绝不误关企业微信且明确提示托盘状态
                RouteResult closeWxTray = router.Route("关闭微信", false, true);
                Check(closeWxTray.IntentName == "app.close" && fakeClose.ClosedHwnds.Count == 1 &&
                      closeWxTray.ReplyText.Contains("托盘") && closeWxTray.ReplyText.Contains("彻底退出"),
                    "微信在托盘无可见窗时应明确提示托盘运行且绝不误关企业微信：" + closeWxTray.ReplyText);

                // 2c. 温和关闭记事本：只发 WM_CLOSE 保留未保存提示，0 强杀
                RouteResult closeNote = router.Route("关掉记事本", false, true);
                Check(closeNote.IntentName == "app.close" && fakeClose.ClosedHwnds.Contains(new IntPtr(1005)) &&
                      fakeClose.TerminatedPids.Count == 0 && closeNote.ReplyText.Contains("保存提示"),
                    "温和关闭记事本应发 WM_CLOSE 并提示保留未保存对话框：" + closeNote.ReplyText);

                // 2d. 多主窗歧义不盲关（新增第二个记事本可见窗）
                fakeClose.Windows.Add(new CloseWindowCandidate { Hwnd = new IntPtr(1006), ProcessId = 106, ProcessName = "notepad", Title = "草稿2 - 记事本", IsVisible = true, Width = 700, Height = 500 });
                int closedBeforeMulti = fakeClose.ClosedHwnds.Count;
                RouteResult closeNoteMulti = router.Route("关闭记事本", false, true);
                Check(fakeClose.ClosedHwnds.Count == closedBeforeMulti && closeNoteMulti.ReplyText.Contains("2 个"),
                    "多可见主窗时必须拒绝盲关并提示用户：" + closeNoteMulti.ReplyText);

                // 3. 档位 2：编辑器/办公文档拒绝静默强杀
                foreach (string editorCmd in new[] { "彻底退出 VS Code", "彻底退出记事本", "结束 WPS 进程" })
                {
                    RouteResult edBlk = router.Route(editorCmd, false, true);
                    Check(edBlk.Channel == RouteChannel.SecurityBlocked && edBlk.IntentName == "app.force_quit_blocked_editor",
                        "编辑器/办公软件必须拒绝彻底强杀：" + editorCmd);
                }

                // 4. 档位 2 路由 + 15 秒二次确认卡协调器（取消 / 模糊词+超时 / 锁屏 / 按钮确认 / 语音确认）
                RouteResult quitQqRoute = router.Route("彻底退出 QQ", false, true);
                Check(quitQqRoute.Channel == RouteChannel.AppCloseConfirm && quitQqRoute.CloseRequest != null &&
                      quitQqRoute.CloseRequest.DisplayName == "QQ" && fakeClose.TerminatedPids.Count == 0,
                    "「彻底退出 QQ」路由阶段必须返回 AppCloseConfirm 且 0 终止");

                RouteResult quitEndProc = router.Route("结束 QQ 进程", false, true);
                Check(quitEndProc.Channel == RouteChannel.AppCloseConfirm && quitEndProc.CloseRequest.DisplayName == "QQ",
                    "「结束 QQ 进程」含空格应正确解析为档位 2");

                DateTime fakeUtc = new DateTime(2026, 12, 29, 12, 0, 0, DateTimeKind.Utc);
                using (AppCloseCoordinator coord = new AppCloseCoordinator(fakeClose, delegate { return fakeUtc; }))
                {
                    // 4a. 点击取消按钮 -> 0 终止
                    fakeIsland.NextStatus = "cancelled";
                    fakeIsland.NextActionId = "cancel";
                    AppCloseResult rCancelBtn = coord.ExecuteForceQuit(quitQqRoute.CloseRequest, fakeIsland, true, null, 2000, 30);
                    Check(!rCancelBtn.Success && rCancelBtn.Decision == ConfirmationDecision.Cancel && fakeClose.TerminatedPids.Count == 0,
                        "点击取消按钮不得终止进程");

                    // 4b. 模糊附和「嗯好的」+ 超时 -> 0 终止
                    fakeIsland.NextStatus = "pending";
                    bool fuzzyAccepted = true;
                    Task.Factory.StartNew(delegate
                    {
                        Thread.Sleep(80);
                        ConfirmationDecision dec;
                        fuzzyAccepted = coord.SubmitVoiceDecision("嗯好的", out dec);
                    });
                    AppCloseResult rTimeout = coord.ExecuteForceQuit(quitQqRoute.CloseRequest, fakeIsland, true, null, 550, 30);
                    Check(!fuzzyAccepted && !rTimeout.Success && rTimeout.Decision == ConfirmationDecision.Expired && fakeClose.TerminatedPids.Count == 0,
                        "模糊词与超时绝不得终止进程");

                    // 4c. 锁屏拦截 -> 0 终止
                    AppCloseResult rLocked = coord.ExecuteForceQuit(quitQqRoute.CloseRequest, fakeIsland, true, null, 1000, 30, () => true);
                    Check(!rLocked.Success && fakeClose.TerminatedPids.Count == 0, "锁屏期间不得终止进程");

                    // 4d. 语音明确说「确认退出」-> 精准终止 QQ (PID 101)，绝不波及 QQMusic (102)
                    fakeIsland.NextStatus = "pending";
                    Task.Factory.StartNew(delegate
                    {
                        Thread.Sleep(90);
                        ConfirmationDecision dec;
                        coord.SubmitVoiceDecision("确认退出", out dec);
                    });
                    AppCloseResult rVoiceOk = coord.ExecuteForceQuit(quitQqRoute.CloseRequest, fakeIsland, true, null, 2000, 30);
                    Check(rVoiceOk.Success && rVoiceOk.Decision == ConfirmationDecision.Confirm &&
                          rVoiceOk.TerminatedProcessCount == 1 && fakeClose.TerminatedPids.Contains(101u) &&
                          !fakeClose.TerminatedPids.Contains(102u),
                        "明确说「确认退出」应精准终止 QQ 进程且不影响 QQ音乐：" + rVoiceOk.Message);

                    // 4e. 点击确认卡「确认退出」按钮 -> 精准终止微信 (PID 103)，绝不波及企业微信 (104)
                    RouteResult quitWxRoute = router.Route("彻底退出微信", false, true);
                    fakeIsland.NextStatus = "confirmed";
                    fakeIsland.NextActionId = "confirm";
                    AppCloseResult rBtnOk = coord.ExecuteForceQuit(quitWxRoute.CloseRequest, fakeIsland, false, null, 2000, 30);
                    Check(rBtnOk.Success && rBtnOk.TerminatedProcessCount == 1 &&
                          fakeClose.TerminatedPids.Contains(103u) && !fakeClose.TerminatedPids.Contains(104u),
                        "点击「确认退出」按钮应精准终止微信进程且不影响企业微信：" + rBtnOk.Message);
                }
            }
            finally
            {
                TryDeleteDir(dir);
            }
        }

        // ============================================================
        // T29: 方案 A 单窗最大化/最小化/还原/贴边/缩放/精确尺寸、撤销、防冲突与「把<应用>打开/关掉」口语容错
        // ============================================================
        internal static void T29_WindowControlAndTrayHardening()
        {
            // 1. 各类自然口语启动与关闭解析与防误抢测试
            foreach (string wxLaunch in new[]
            {
                "打开微信", "打开一下微信", "打开个微信", "打开微信吧", "再打开微信", "重新打开微信",
                "给我打开微信", "帮我把微信打开", "把微信打开吧", "把微信窗口打开", "把微信叫出来",
                "微信打开", "微信打开一下", "帮我开一下微信", "帮我开微信", "切到微信", "点开微信", "嗯，打开微信"
            })
            {
                Check(AppLauncher.IsLaunchPhrase(wxLaunch) && AppLauncher.CleanVoiceIntentPrefix(wxLaunch) == "微信",
                    "自然口语应解析为打开微信：" + wxLaunch + " -> " + AppLauncher.CleanVoiceIntentPrefix(wxLaunch));
            }
            Check(AppLauncher.IsLaunchPhrase("打开 QQ") && AppLauncher.CleanVoiceIntentPrefix("打开 QQ") == "QQ", "标准打开 QQ");
            Check(AppLauncher.IsLaunchPhrase("把 QQ 打开一下") && AppLauncher.CleanVoiceIntentPrefix("把 QQ 打开一下") == "QQ", "把 QQ 打开一下");
            foreach (string nonLaunch in new[] { "把微信最大化", "把微信关掉", "把微信拖到左边", "把声音打开", "打开声音", "切换到标准管家模式" })
            {
                Check(!AppLauncher.IsLaunchPhrase(nonLaunch), "非启动语句不应误判为启动应用：" + nonLaunch);
            }

            AppCloseTier closeTier;
            string closeTarget;
            Check(AppCloseParser.TryParse("把 QQ 关掉", out closeTier, out closeTarget) &&
                  closeTier == AppCloseTier.GentleCloseWindow && closeTarget == "QQ", "应解析「把 QQ 关掉」为档位 1");
            Check(AppCloseParser.TryParse("帮我把微信窗口关闭一下", out closeTier, out closeTarget) &&
                  closeTier == AppCloseTier.GentleCloseWindow && closeTarget == "微信", "应解析「帮我把微信窗口关闭一下」");
            Check(AppCloseParser.TryParse("把 QQ 彻底退出", out closeTier, out closeTarget) &&
                  closeTier == AppCloseTier.ForceQuitProcess && closeTarget == "QQ", "应解析「把 QQ 彻底退出」为档位 2");
            Check(!AppCloseParser.TryParse("把声音关掉", out closeTier, out closeTarget), "「把声音关掉」必须留给音量静音");
            Check(!AppCloseParser.TryParse("把天气组件关掉", out closeTier, out closeTarget), "「把天气组件关掉」必须留给 Lume 只读说明");

            // 2. 单窗口管理（微信、QQ、QQ 音乐、任意白名单应用）全流程模拟（0 真实 Win32 操作）
            Rectangle work = new Rectangle(0, 60, 2880, 1740);
            Rectangle work2 = new Rectangle(2880, 0, 1920, 1040);
            SplitWindow wxWin = new SplitWindow
            {
                Handle = new IntPtr(301), Process = "Weixin", Pid = 301, Created = 1,
                ClassName = "Qt51514QWindowIcon", Title = "微信",
                Work = work, Bounds = new Rectangle(400, 200, 1046, 659),
                Min = new Size(700, 500), Resizable = true, CanMaximize = true, CanMinimize = true
            };
            SplitWindow qqWin = new SplitWindow
            {
                Handle = new IntPtr(302), Process = "QQ", Pid = 302, Created = 2,
                ClassName = "Chrome_WidgetWin_1", Title = "QQ",
                Work = work, Bounds = new Rectangle(600, 240, 960, 706),
                Min = new Size(640, 480), Resizable = true, CanMaximize = true, CanMinimize = true
            };
            SplitWindow musicWin = new SplitWindow
            {
                Handle = new IntPtr(303), Process = "QQMusic", Pid = 303, Created = 3,
                ClassName = "TXGuiFoundation", Title = "QQ音乐",
                Work = work, Bounds = new Rectangle(300, 180, 1100, 720),
                Min = new Size(800, 560), Resizable = true, CanMaximize = true, CanMinimize = true
            };

            List<SplitWindow> fakeWindows = new List<SplitWindow> { wxWin, qqWin, musicWin };
            int moveCount = 0;

            WindowSplit mgr = new WindowSplit(
                delegate (HashSet<string> apps, bool includeMin)
                {
                    return fakeWindows
                        .Where(w => apps.Contains(w.Process) && (includeMin || !w.Minimized))
                        .Select(w => w.Copy())
                        .ToList();
                },
                delegate (SplitWindow initial, SplitWindow target)
                {
                    SplitWindow cur = fakeWindows.Find(w => w.Handle == initial.Handle);
                    if (cur == null) return false;
                    moveCount++;
                    if (target.Minimized)
                    {
                        cur.Minimized = true;
                        cur.Maximized = false;
                    }
                    else if (target.Maximized)
                    {
                        cur.Maximized = true;
                        cur.Minimized = false;
                        cur.Bounds = cur.Work;
                    }
                    else if (target.RestoreOnly)
                    {
                        cur.Maximized = false;
                        cur.Minimized = false;
                    }
                    else
                    {
                        cur.Maximized = false;
                        cur.Minimized = false;
                        cur.Bounds = target.Bounds;
                        if (target.Work != Rectangle.Empty) cur.Work = target.Work;
                    }
                    return true;
                },
                null,
                delegate { return new List<Rectangle> { work, work2 }; });

            // 2a. 最大化微信 + 幂等提示 + 撤销还原 + 多样还原口语覆盖
            Rectangle wxInitial = wxWin.Bounds;
            string rMaxWx = mgr.Route("把微信最大化");
            Check(rMaxWx.Contains("已将 微信 最大化") && wxWin.Maximized && !wxWin.Minimized && moveCount == 1,
                "应能将微信最大化：" + rMaxWx);
            string rMaxAgain = mgr.Route("微信最大化");
            Check(rMaxAgain.Contains("已经是最大化") && moveCount == 1, "重复最大化不应重复调用 Win32");
            string rUndoMax = mgr.Route("撤销窗口调整");
            Check(rUndoMax.Contains("已还原") && !wxWin.Maximized && wxWin.Bounds == wxInitial && moveCount == 2,
                "撤销最大化应还原回原始尺寸：" + rUndoMax);

            // 验证各类自然中文还原句式均可精准解析为 Restore("微信")，绝不误判为 Maximize 或掉进 LLM
            foreach (string restorePhrase in new[]
            {
                "把微信窗口大小还原", "把微信的窗口大小还原", "把微信窗口还原", "把微信还原大小",
                "把微信还原成原来的大小", "把微信恢复原来大小", "把微信恢复原来的大小", "把微信恢复原样",
                "把微信变回原来的大小", "把微信取消最大化", "把微信退出全屏", "取消微信最大化",
                "退出微信全屏", "微信还原", "微信窗口还原", "微信窗口大小还原",
                "微信恢复原来大小", "微信恢复正常大小", "微信取消最大化", "微信退出全屏",
                "还原微信的窗口大小", "恢复微信原来的大小", "把微信还原回去"
            })
            {
                SingleWindowCommand parsedRestore;
                Check(WindowSplit.TryParseSingleCommand(restorePhrase, out parsedRestore) &&
                      parsedRestore.Action == SingleWindowAction.Restore && parsedRestore.TargetApp == "微信",
                    "还原口语必须解析为 Restore(微信)：" + restorePhrase + " -> " +
                    (parsedRestore == null ? "null" : parsedRestore.Action + "/" + parsedRestore.TargetApp));
            }

            SingleWindowCommand parsedMaxSize;
            Check(WindowSplit.TryParseSingleCommand("把微信窗口大小最大化", out parsedMaxSize) &&
                  parsedMaxSize.Action == SingleWindowAction.Maximize && parsedMaxSize.TargetApp == "微信",
                "「把微信窗口大小最大化」应解析为 Maximize(微信)");
            Check(WindowSplit.IsCommand("还原窗口") && WindowSplit.IsCommand("把窗口还原") &&
                  WindowSplit.IsCommand("恢复原来大小") && WindowSplit.IsCommand("取消最大化"),
                "无应用名窗口撤销/还原短语应命中 WindowSplit.IsCommand");

            // 模拟微信最大化后用口语「把微信窗口大小还原」直接还原，以及贴边后「把微信还原」回到原矩形
            wxWin.Maximized = true;
            wxWin.Bounds = work;
            string rRestoreNatural = mgr.Route("把微信窗口大小还原");
            Check(rRestoreNatural.Contains("已还原 微信") && !wxWin.Maximized,
                "「把微信窗口大小还原」应还原已最大化的微信：" + rRestoreNatural);
            wxWin.Bounds = wxInitial;
            mgr.Route("把微信放右边");
            string rRestoreAfterSnap = mgr.Route("把微信还原");
            Check(rRestoreAfterSnap.Contains("已还原 微信") && wxWin.Bounds == wxInitial,
                "贴边后说「把微信还原」应回到贴边前的原始位置与大小：" + rRestoreAfterSnap);
            int movesBeforeQqMin = moveCount;

            // 2b. 最小化 QQ + 还原 QQ
            string rMinQq = mgr.Route("把 QQ 最小化");
            Check(rMinQq.Contains("最小化") && qqWin.Minimized && moveCount == movesBeforeQqMin + 1, "应能最小化 QQ：" + rMinQq);
            string rRestoreQq = mgr.Route("还原 QQ");
            Check(rRestoreQq.Contains("已还原") && !qqWin.Minimized && !qqWin.Maximized && moveCount == movesBeforeQqMin + 2,
                "应能从最小化态还原 QQ：" + rRestoreQq);

            // 2c. 单窗贴边（左/右/上/下）与居中（且对 QQ音乐 精准生效，不误动 QQ）
            string rSnapLeft = mgr.Route("把微信放左边");
            Check(rSnapLeft.Contains("左半屏") && wxWin.Bounds == new Rectangle(0, 60, 1440, 1740), "微信放左半屏失败：" + rSnapLeft);
            string rSnapRight = mgr.Route("把 QQ 放右边");
            Check(rSnapRight.Contains("右半屏") && qqWin.Bounds == new Rectangle(1440, 60, 1440, 1740), "QQ 放右半屏失败：" + rSnapRight);
            string rSnapTop = mgr.Route("把 QQ音乐 放上半屏");
            Check(rSnapTop.Contains("上半屏") && musicWin.Bounds == new Rectangle(0, 60, 2880, 870), "QQ音乐放上半屏失败：" + rSnapTop);
            string rCenterQq = mgr.Route("把 QQ 居中");
            Check(rCenterQq.Contains("居中") && qqWin.Bounds.Left == (work.Width - qqWin.Bounds.Width) / 2,
                "QQ 居中计算有误：" + rCenterQq);

            // 2c-extra. 自由拖动窗口（相对平移、四角贴边、精确坐标、跨副屏/主屏）
            wxWin.Bounds = new Rectangle(600, 300, 1000, 680);
            wxWin.Work = work;
            string rNudgeLeft = mgr.Route("把微信往左移 200 像素");
            Check(rNudgeLeft.Contains("向左移动 200 像素") && wxWin.Bounds.Left == 400 && wxWin.Bounds.Top == 300,
                "把微信往左移 200 像素失败：" + rNudgeLeft);
            string rNudgeDown = mgr.Route("把微信往下拖一点");
            Check(rNudgeDown.Contains("向下移动 120 像素") && wxWin.Bounds.Top == 420,
                "把微信往下拖一点失败：" + rNudgeDown);
            string rCornerTL = mgr.Route("把微信拖到左上角");
            Check(rCornerTL.Contains("左上角") && wxWin.Bounds.Left == work.Left && wxWin.Bounds.Top == work.Top,
                "把微信拖到左上角失败：" + rCornerTL);
            string rCornerBR = mgr.Route("把微信放到右下角");
            Check(rCornerBR.Contains("右下角") && wxWin.Bounds.Right == work.Right && wxWin.Bounds.Bottom == work.Bottom,
                "把微信放到右下角失败：" + rCornerBR);
            string rExactPos = mgr.Route("把微信移到坐标 500 260");
            Check(rExactPos.Contains("(500, 260)") && wxWin.Bounds.Left == 500 && wxWin.Bounds.Top == 260,
                "把微信移到坐标失败：" + rExactPos);
            string rNextScr = mgr.Route("把微信移到副屏");
            Check(rNextScr.Contains("另一个屏幕") && wxWin.Bounds.Left >= work2.Left && wxWin.Bounds.Right <= work2.Right,
                "把微信移到副屏失败：" + rNextScr);
            string rMainScr = mgr.Route("把微信移到主屏");
            Check(rMainScr.Contains("主屏幕") && wxWin.Bounds.Left >= work.Left && wxWin.Bounds.Right <= work.Right,
                "把微信移到主屏失败：" + rMainScr);

            // 2d. 相对放大 / 缩小 + 精确尺寸调整 + 最小尺寸/超屏拦截
            Rectangle qqBeforeExact = qqWin.Bounds;
            string rExactQq = mgr.Route("把 QQ 窗口大小调成 1000×700");
            Check(rExactQq.Contains("1000×700") && qqWin.Bounds.Width == 1000 && qqWin.Bounds.Height == 700,
                "精确调整 QQ 尺寸失败：" + rExactQq);

            string rGrowQq = mgr.Route("把 QQ 放大一点");
            Check(rGrowQq.Contains("放大至 1200×840") && qqWin.Bounds.Width == 1200 && qqWin.Bounds.Height == 840,
                "放大 QQ 尺寸失败：" + rGrowQq);

            string rShrinkQq = mgr.Route("把 QQ 缩小一点");
            Check(rShrinkQq.Contains("缩小至 960×672") && qqWin.Bounds.Width == 960 && qqWin.Bounds.Height == 672,
                "缩小 QQ 尺寸失败：" + rShrinkQq);

            int movesBeforeClamp = moveCount;
            string rTooSmall = mgr.Route("把 QQ 调成 400x300");
            Check(rTooSmall.Contains("小于该窗口的最小尺寸") && moveCount == movesBeforeClamp,
                "小于窗口最小尺寸时必须拒绝并 0 移动：" + rTooSmall);
            string rTooBig = mgr.Route("把 QQ 调成 4000x2500");
            Check(rTooBig.Contains("超出当前显示器工作区") && moveCount == movesBeforeClamp,
                "超出工作区尺寸时必须拒绝并 0 移动：" + rTooBig);

            // 2e. 手动改过窗口位置后，撤销绝不覆盖用户手动布局
            qqWin.Bounds = new Rectangle(123, 234, 900, 650);
            string rUndoManual = mgr.Route("撤销窗口调整");
            Check(rUndoManual.Contains("停止") && moveCount == movesBeforeClamp,
                "用户手动调整位置后撤销必须停止，不得覆盖手动布局");

            // 2f. 多账号 QQ 同在屏幕上时，拒绝盲选最大化
            SplitWindow qqWin2 = qqWin.Copy();
            qqWin2.Handle = new IntPtr(399);
            qqWin2.Pid = 399;
            qqWin2.Title = "QQ - 小号";
            fakeWindows.Add(qqWin2);
            string rAmbig = mgr.Route("把 QQ 最大化");
            Check(rAmbig.Contains("找到多个窗口") && moveCount == movesBeforeClamp,
                "多账号 QQ 同屏时不得盲选最大化：" + rAmbig);
            fakeWindows.Remove(qqWin2);

            // 2g. 安全禁区：Lume / 旧组件 / 任务栏 / 贾维斯一律拒绝且 0 移动
            foreach (string blockedCmd in new[]
            {
                "把 Lume 最大化", "把 Lume 往左移一点", "把 DesktopDock 放大一点", "把任务栏最小化", "把任务栏拖到左上角", "把资源管理器放左边", "把贾维斯调成 800x600"
            })
            {
                string rb = mgr.Route(blockedCmd);
                Check(rb.StartsWith("拒绝") && moveCount == movesBeforeClamp, "受保护目标必须硬拦截：" + blockedCmd + " -> " + rb);
            }

            // 3. 路由防误抢检查（音量/声音/专注/人设/否定/询问绝不被 WindowSplit 截走）
            string dir = CreateTempDir("planA_route");
            try
            {
                SettingsStore store = new SettingsStore(dir);
                AssistantSettings cfg = new AssistantSettings();
                FakeConfirmCardClient fakeIsland = new FakeConfirmCardClient();
                IntentRouter router = new IntentRouter(store, cfg, new AppLauncher(dir, "", "", ""), fakeIsland, null, null, new BrainService(), null);

                foreach (string nonWindow in new[]
                {
                    "把声音调大一点", "把音量调小一点", "把声音放大一点", "把声音恢复", "把音量恢复正常",
                    "恢复专注", "恢复干练管家", "把声音关掉", "数据恢复", "系统恢复", "恢复播放"
                })
                {
                    Check(!WindowSplit.IsCommand(nonWindow), "非窗口语义绝不得命中 WindowSplit.IsCommand：" + nonWindow);
                }
                RouteResult rVolUp = router.Route("把声音调大一点", false, true);
                Check(rVolUp.IntentName != "local.windows", "「把声音调大一点」不得误走窗口管理：" + rVolUp.IntentName);

                RouteResult rVolMute = router.Route("把声音关掉", false, true);
                Check(rVolMute.IntentName.StartsWith("audio."), "「把声音关掉」必须走音量静音而非关应用：" + rVolMute.IntentName);

                RouteResult rNeg = router.Route("不要把微信最大化", false, true);
                Check(rNeg.IntentName == "local.cancel", "否定句必须取消不执行：" + rNeg.IntentName);

                RouteResult rAsk = router.Route("怎么把微信最大化？", false, true);
                Check(rAsk.IntentName == "local.guide", "询问句必须说明不执行：" + rAsk.IntentName);

                RouteResult rBlockLume = router.Route("把 Lume 最大化", false, true);
                Check(rBlockLume.Channel == RouteChannel.SecurityBlocked, "「把 Lume 最大化」必须报 SecurityBlocked");
            }
            finally
            {
                TryDeleteDir(dir);
            }
        }
    }
}
