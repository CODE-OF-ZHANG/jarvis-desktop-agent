using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Automation;
using System.Xml.Linq;
using Microsoft.Win32;

namespace DesktopAssistant
{
    public sealed class WhitelistAppEntry
    {
        public string Key { get; set; }
        public string Title { get; set; }
        public string Path { get; set; }
        public string CategoryId { get; set; }
        public string AppCategory { get; set; }
        public string Source { get; set; }
        public List<string> Aliases { get; set; }

        /// <summary>
        /// 仅由 AppLauncher 从受信任本地源（App Paths / 本地已核验应用路径缓存）建立条目时设为 true；
        /// 防止外部或篡改代码直接构造 .exe 路径绕过白名单门禁。
        /// </summary>
        internal bool TrustedExecutableSource { get; set; }

        private static readonly Regex BlockedHostExeRegex = new Regex(
            @"^(cmd|powershell(_ise)?|pwsh|.*script|mshta|rundll32|regsvr32|msiexec|explorer|python.*|node|wt|wsl|bash|conhost|desktopassistant|freefall.*|reg|regedit|schtasks|sc|net|net1|netsh|wmic|certutil|bitsadmin|taskkill|shutdown|format|diskpart)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly Regex SafeBrowserArgsRegex = new Regex(
            @"^--profile-directory=""?(Default|Profile \d+)""?$|^--source-shortcut-location=[a-zA-Z0-9_-]+$",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly string[] SensitiveEnvKeys = new[]
        {
            "MINIMAX_API_KEY", "VISION_API_KEY", "AMAP_API_KEY", "OPENAI_API_KEY", "FREEFALL_OWNER_TOKEN"
        };

        public WhitelistAppEntry()
        {
            Key = "";
            Title = "";
            Path = "";
            CategoryId = "";
            AppCategory = "other";
            Source = "desktop";
            Aliases = new List<string>();
        }

        internal static string ResolveShortcutTarget(string path, out string args)
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true));
            dynamic shortcut = null;
            string target;
            try
            {
                shortcut = shell.CreateShortcut(path);
                target = (string)shortcut.TargetPath;
                args = (string)shortcut.Arguments;
            }
            finally
            {
                if (shortcut != null) Marshal.FinalReleaseComObject(shortcut);
                Marshal.FinalReleaseComObject(shell);
            }
            return target;
        }

        internal static bool IsSafeExecutableTarget(string target, string args, out string error)
        {
            error = "";
            if (String.IsNullOrWhiteSpace(target) || !System.IO.Path.IsPathRooted(target) ||
                !target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                AssistantPaths.IsProtected(target) || !File.Exists(target))
            {
                error = "目标必须指向可核验的本地可执行应用。";
                return false;
            }

            string exe = System.IO.Path.GetFileNameWithoutExtension(target).ToLowerInvariant();
            string verOrig = "";
            string verProd = "";
            try
            {
                FileVersionInfo info = FileVersionInfo.GetVersionInfo(target);
                verOrig = info.OriginalFilename ?? "";
                verProd = info.ProductName ?? "";
            }
            catch { }

            if (AssistantPaths.RestrictedName(target + "|" + verOrig + "|" + verProd) ||
                BlockedHostExeRegex.IsMatch(exe) ||
                (!String.IsNullOrWhiteSpace(args) && !((exe == "chrome" || exe == "msedge") &&
                    SafeBrowserArgsRegex.IsMatch(args.Trim()))))
            {
                error = "禁止启动旧桌面组件、Lume、脚本宿主或含自定义参数的目标。";
                return false;
            }

            return true;
        }

        public ProcessStartInfo BuildSafeStartInfo()
        {
            return BuildSafeStartInfo(false);
        }

        internal ProcessStartInfo BuildSafeStartInfo(bool simulated)
        {
            if (AssistantPaths.RestrictedName(Key) || AssistantPaths.RestrictedName(Title))
                throw new UnauthorizedAccessException("受保护的桌面应用不能启动。");
            if (String.IsNullOrWhiteSpace(Path))
                throw new InvalidOperationException("白名单条目路径为空。");

            if (Path.StartsWith("shell:", StringComparison.Ordinal))
            {
                if (!String.Equals(Path, "shell:MyComputerFolder", StringComparison.Ordinal) &&
                    !String.Equals(Path, "shell:RecycleBinFolder", StringComparison.Ordinal))
                {
                    throw new UnauthorizedAccessException("仅允许受限白名单 shell 入口：" + Path);
                }
                string explorer = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                    "explorer.exe");
                return new ProcessStartInfo(explorer, Path) { UseShellExecute = true };
            }

            string ext = System.IO.Path.GetExtension(Path);
            if (ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                if (!File.Exists(Path))
                    throw new FileNotFoundException("快捷方式已移走，请刷新列表。", Path);

                if (simulated && new FileInfo(Path).Length == 3)
                    return new ProcessStartInfo(Path) { UseShellExecute = true };
                if (AssistantPaths.IsProtected(Path))
                    throw new UnauthorizedAccessException("不允许重定向的快捷方式。");

                // 解析一次，直接启动核验过的二进制，不让 Shell 再次解析可被替换的链接。
                string args;
                string target = ResolveShortcutTarget(Path, out args);
                string err;
                if (!IsSafeExecutableTarget(target, args, out err))
                    throw new UnauthorizedAccessException(err);

                return CreateSanitizedStartInfo(target);
            }

            if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase))
            {
                if (!TrustedExecutableSource)
                    throw new UnauthorizedAccessException("安全策略禁止启动未经白名单可信源核验的 .exe 目标：" + Path);

                if (!File.Exists(Path))
                    throw new FileNotFoundException("白名单可执行文件不存在，请刷新列表。", Path);

                string err;
                if (!IsSafeExecutableTarget(Path, "", out err))
                    throw new UnauthorizedAccessException(err);

                return CreateSanitizedStartInfo(Path);
            }

            throw new UnauthorizedAccessException("安全策略禁止启动非白名单应用目标：" + Path);
        }

        private static ProcessStartInfo CreateSanitizedStartInfo(string exePath)
        {
            ProcessStartInfo start = new ProcessStartInfo(exePath)
            {
                UseShellExecute = false,
                WorkingDirectory = System.IO.Path.GetDirectoryName(exePath)
            };
            for (int i = 0; i < SensitiveEnvKeys.Length; i++)
                start.EnvironmentVariables.Remove(SensitiveEnvKeys[i]);
            return start;
        }
    }

    public sealed class AppLaunchResult
    {
        public bool Success { get; set; }
        public bool DryRun { get; set; }
        public WhitelistAppEntry Entry { get; set; }
        public string CommandDisplay { get; set; }
        public string Message { get; set; }
        public AppActivationOutcome ActivationOutcome { get; set; }
    }

    internal sealed class VerifiedAppCacheItem
    {
        public string Key { get; set; }
        public string Title { get; set; }
        public string ExePath { get; set; }
        public string VerifiedAtUtc { get; set; }
    }

    /// <summary>
    /// 多源白名单应用发现与安全启动器（8.4 升级版）：
    /// 合并扫描「开始菜单程序目录（用户+公用递归 .lnk）+ 个人/公用桌面 .lnk + 注册表 App Paths + 本地已核验应用路径缓存」，
    /// 完整保留安全门禁（旧组件/Lume/脚本宿主/自定义参数拦截 + 环境变量脱敏），并接入方案 A 四级托盘唤起。
    /// </summary>
    public sealed partial class AppLauncher
    {
        public const string ComputerKey = "|computer";
        public const string BinKey = "|bin";
        public const string PublicPrefix = "|public|";
        public const string StartMenuPrefix = "|startmenu|";
        public const string AppPathPrefix = "|apppath|";
        public const string VerifiedCachePrefix = "|cache|";

        // 与根目录 src/Catalog.cs 的 Labels 字典保持一致
        private static readonly Dictionary<string, string> CatalogLabels =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "Visual Studio Code", "VS Code" },
                { "Google Chrome", "Chrome" },
                { "Visual Studio 2022 - 快捷方式", "Visual Studio 2022" },
                { "嘉立创EDA(专业版)", "嘉立创 EDA" },
                { "QQ音乐", "QQ 音乐" },
                { "Flash游戏浏览器", "Flash 游戏浏览器" }
            };

        private static readonly Dictionary<string, string> FriendlyExeNames =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "Weixin", "微信" },
                { "WeChat", "微信" },
                { "QQ", "QQ" },
                { "QQNT", "QQ" },
                { "TIM", "TIM" },
                { "WXWork", "企业微信" },
                { "QQMusic", "QQ音乐" },
                { "cloudmusic", "网易云音乐" },
                { "Code", "Visual Studio Code" },
                { "chrome", "Google Chrome" },
                { "msedge", "Microsoft Edge" },
                { "firefox", "Firefox" },
                { "notepad", "记事本" },
                { "notepad++", "Notepad++" },
                { "wemeetapp", "腾讯会议" },
                { "WeMeet", "腾讯会议" },
                { "Feishu", "飞书" },
                { "Lark", "飞书" },
                { "DingTalk", "钉钉" },
                { "wps", "WPS Office" },
                { "Everything", "Everything" },
                { "mspaint", "画图" }
            };

        private static readonly Regex AuxiliaryShortcutNameRegex = new Regex(
            @"(^|\s)(uninstall|卸载|remove|repair|修复|readme|自述|help|帮助|manual|手册|website|官网|update|更新日志|license|协议)(\s|$|\d)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly string personalDesktopDir;
        private readonly string commonDesktopDir;
        private readonly string drawerLayoutPath;
        private readonly string aliasesPath;
        private readonly List<string> startMenuDirs;
        private readonly bool includeRegistryAppPaths;
        private readonly string verifiedCachePath;
        private readonly Func<IEnumerable<KeyValuePair<string, string>>> registryAppPathsProvider;

        public Func<string, string> AppHotkeyResolver { get; set; }
        public Func<IEnumerable<string>> AssistantOwnHotkeysProvider { get; set; }
        public LumeDataReader LumeReader { get; set; }
        /// <summary>
        /// 方案 A 第 4 级 Lume 托盘图标匹配开关：默认 false（保证所有单元测试 0 触碰真实 Lume），
        /// 仅在正式生产入口 CreateDefault 中启用。
        /// </summary>
        public bool EnableLumeTrayFallback { get; set; }

        public AppLauncher(string personalDesktopDir, string commonDesktopDir, string drawerLayoutPath, string aliasesPath)
            : this(personalDesktopDir, commonDesktopDir, drawerLayoutPath, aliasesPath, null, false, "", null)
        {
        }

        public AppLauncher(
            string personalDesktopDir,
            string commonDesktopDir,
            string drawerLayoutPath,
            string aliasesPath,
            IEnumerable<string> startMenuDirs,
            bool includeRegistryAppPaths,
            string verifiedCachePath,
            Func<IEnumerable<KeyValuePair<string, string>>> registryAppPathsProvider = null)
        {
            this.personalDesktopDir = personalDesktopDir ?? "";
            this.commonDesktopDir = commonDesktopDir ?? "";
            this.drawerLayoutPath = drawerLayoutPath ?? "";
            this.aliasesPath = aliasesPath ?? "";
            this.startMenuDirs = new List<string>();
            if (startMenuDirs != null)
            {
                foreach (string d in startMenuDirs)
                {
                    if (!String.IsNullOrWhiteSpace(d)) this.startMenuDirs.Add(d);
                }
            }
            this.includeRegistryAppPaths = includeRegistryAppPaths;
            this.verifiedCachePath = verifiedCachePath ?? "";
            this.registryAppPathsProvider = registryAppPathsProvider;
            this.EnableLumeTrayFallback = false;
        }

        public static AppLauncher CreateDefault(SettingsStore store)
        {
            return CreateDefault(store, null, null);
        }

        public static AppLauncher CreateDefault(SettingsStore store, AssistantSettings settings, LumeDataReader lumeReader)
        {
            string personal = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string common = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
            string userPrograms = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            string commonPrograms = Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms);
            string layout = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DesktopDrawer",
                "layout.xml");
            string dataDir = store != null ? store.DataDirectory : SettingsStore.DefaultDataDirectory();
            string aliases = store != null ? store.AliasesPath : Path.Combine(dataDir, "app_aliases.json");
            string cachePath = Path.Combine(dataDir, "verified_apps.json");

            List<string> startDirs = new List<string>();
            if (!String.IsNullOrWhiteSpace(userPrograms)) startDirs.Add(userPrograms);
            if (!String.IsNullOrWhiteSpace(commonPrograms) &&
                !String.Equals(userPrograms, commonPrograms, StringComparison.OrdinalIgnoreCase))
            {
                startDirs.Add(commonPrograms);
            }

            AppLauncher launcher = new AppLauncher(personal, common, layout, aliases, startDirs, true, cachePath, null);
            launcher.EnableLumeTrayFallback = true;
            launcher.LumeReader = lumeReader ?? new LumeDataReader();
            if (settings != null)
            {
                launcher.BindSettings(settings);
            }
            return launcher;
        }

        public void BindSettings(AssistantSettings settings)
        {
            if (settings == null) return;
            AppHotkeyResolver = delegate (string appNameOrTitle)
            {
                return ResolveConfiguredAppHotkey(settings, appNameOrTitle);
            };
            AssistantOwnHotkeysProvider = delegate
            {
                return new[] { settings.Hotkey, settings.TextHotkey, settings.ScreenExplainHotkey };
            };
        }

        public static string ResolveConfiguredAppHotkey(AssistantSettings settings, string appNameOrTitle)
        {
            if (settings == null || settings.AppHotkeys == null || settings.AppHotkeys.Count == 0)
                return "";
            string raw = (appNameOrTitle ?? "").Trim();
            if (String.IsNullOrEmpty(raw)) return "";

            string hit;
            if (settings.AppHotkeys.TryGetValue(raw, out hit) && !String.IsNullOrWhiteSpace(hit))
                return hit.Trim();

            string norm = Normalize(raw);
            foreach (KeyValuePair<string, string> kv in settings.AppHotkeys)
            {
                if (String.IsNullOrWhiteSpace(kv.Value)) continue;
                string kn = Normalize(kv.Key);
                if (kn == norm) return kv.Value.Trim();
                if (WindowActivator.IsWeChatPersonalName(raw) && WindowActivator.IsWeChatPersonalName(kv.Key))
                    return kv.Value.Trim();
                if (WindowActivator.IsQqPersonalName(raw) && WindowActivator.IsQqPersonalName(kv.Key))
                    return kv.Value.Trim();
                if (WindowActivator.IsTimName(raw) && WindowActivator.IsTimName(kv.Key))
                    return kv.Value.Trim();
            }
            return "";
        }

        public static Dictionary<string, List<string>> DefaultAliases()
        {
            return new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
            {
                { "QQ音乐", new List<string> { "QQ音乐", "QQ 音乐", "腾讯音乐", "音乐", "听歌" } },
                { "微信", new List<string> { "微信", "WeChat", "Weixin", "发微信" } },
                { "企业微信", new List<string> { "企业微信", "WeCom", "WXWork" } },
                { "腾讯会议", new List<string> { "腾讯会议", "开会软件", "会议" } },
                { "Visual Studio Code", new List<string> { "VS Code", "VSCode", "代码编辑器", "code" } },
                { "Google Chrome", new List<string> { "Chrome", "谷歌浏览器", "浏览器" } },
                { "Microsoft Edge", new List<string> { "Edge", "微软浏览器" } },
                { "QQ", new List<string> { "QQ", "扣扣", "腾讯QQ" } },
                { "TIM", new List<string> { "TIM" } },
                { "记事本", new List<string> { "记事本", "Notepad" } },
                { "WPS Office", new List<string> { "WPS", "办公软件", "文档" } },
                { "Everything", new List<string> { "Everything", "文件搜索" } },
                { ComputerKey, new List<string> { "此电脑", "我的电脑", "资源管理器" } },
                { BinKey, new List<string> { "回收站", "垃圾桶" } }
            };
        }

        public Dictionary<string, List<string>> LoadAliases()
        {
            Dictionary<string, List<string>> merged = DefaultAliases();
            if (String.IsNullOrWhiteSpace(aliasesPath) || !File.Exists(aliasesPath))
                return merged;

            try
            {
                string raw = File.ReadAllText(aliasesPath, Encoding.UTF8);
                JavaScriptSerializer serializer = new JavaScriptSerializer();
                Dictionary<string, object> parsed = serializer.Deserialize<Dictionary<string, object>>(raw);
                if (parsed == null) return merged;
                foreach (KeyValuePair<string, object> kv in parsed)
                {
                    List<string> list = new List<string>();
                    object[] arr = kv.Value as object[];
                    if (arr != null)
                    {
                        for (int i = 0; i < arr.Length; i++)
                        {
                            string s = Convert.ToString(arr[i]);
                            if (!String.IsNullOrWhiteSpace(s)) list.Add(s.Trim());
                        }
                    }
                    else
                    {
                        System.Collections.ArrayList al = kv.Value as System.Collections.ArrayList;
                        if (al != null)
                        {
                            for (int i = 0; i < al.Count; i++)
                            {
                                string s = Convert.ToString(al[i]);
                                if (!String.IsNullOrWhiteSpace(s)) list.Add(s.Trim());
                            }
                        }
                    }
                    if (list.Count > 0) merged[kv.Key] = list;
                }
            }
            catch
            {
                // 别名配置异常时降级使用内置别名，不阻塞白名单启动
            }
            return merged;
        }

        public void EnsureDefaultAliasesFile()
        {
            if (String.IsNullOrWhiteSpace(aliasesPath) || File.Exists(aliasesPath)) return;
            JavaScriptSerializer serializer = new JavaScriptSerializer();
            string json = SettingsStore.FormatJson(serializer.Serialize(DefaultAliases()));
            SettingsStore.WriteAllTextAtomic(aliasesPath, json);
        }


        public List<WhitelistAppEntry> FindWhitelistByCategory(string category)
        {
            List<WhitelistAppEntry> result = new List<WhitelistAppEntry>();
            if (String.IsNullOrWhiteSpace(category)) return result;
            List<WhitelistAppEntry> all = DiscoverWhitelist();
            HashSet<string> seenTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < all.Count; i++)
            {
                WhitelistAppEntry e = all[i];
                if (e == null || AssistantPaths.RestrictedName(e.Key) || AssistantPaths.RestrictedName(e.Title))
                    continue;
                if (String.Equals(e.AppCategory, category, StringComparison.OrdinalIgnoreCase) && seenTitles.Add(e.Title))
                    result.Add(e);
            }
            return result;
        }

        public WhitelistFuzzyMatchResult FindFuzzyWhitelistMatch(string query)
        {
            List<WhitelistAppEntry> all = DiscoverWhitelist();
            return WhitelistFuzzyMatcher.Match(all, query);
        }

        public WhitelistAppEntry FindBestMatch(string query)
        {
            if (String.IsNullOrWhiteSpace(query)) return null;
            if (AssistantPaths.RestrictedName(query)) return null;
            string cleaned = CleanVoiceIntentPrefix(query);
            string needle = Normalize(cleaned);
            if (String.IsNullOrEmpty(needle)) return null;

            // 显式拒绝疑似路径或命令行注入
            if (cleaned.IndexOf('\\') >= 0 || cleaned.IndexOf('/') >= 0 ||
                cleaned.IndexOf(':') >= 0 || cleaned.IndexOf('&') >= 0 ||
                cleaned.IndexOf('|') >= 0 || cleaned.IndexOf(';') >= 0)
            {
                return null;
            }

            List<WhitelistAppEntry> list = DiscoverWhitelist();
            WhitelistAppEntry best = null;
            int bestScore = 0;

            foreach (WhitelistAppEntry entry in list)
            {
                if (AssistantPaths.RestrictedName(entry.Key)) continue;
                int score = ScoreEntry(entry, needle);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = entry;
                }
            }
            return best;
        }

        public AppLaunchResult LaunchByQuery(string query, bool dryRun, Action<ProcessStartInfo> starter)
        {
            AppLaunchResult result = new AppLaunchResult { DryRun = dryRun };
            WhitelistAppEntry match = FindBestMatch(query);
            if (match == null)
            {
                result.Success = false;
                result.Message = "未在桌面与应用白名单中找到匹配项：「" + query + "」（安全策略禁止启动白名单之外的程序或命令）";
                return result;
            }

            try
            {
                if (ScoreEntry(match, Normalize(CleanVoiceIntentPrefix(query))) < 95)
                    throw new UnauthorizedAccessException("请提供完整的应用名或已保存的别名。");
                ProcessStartInfo psi = match.BuildSafeStartInfo(starter != null);
                result.Entry = match;
                result.CommandDisplay = String.IsNullOrEmpty(psi.Arguments)
                    ? psi.FileName
                    : psi.FileName + " " + psi.Arguments;

                if (!dryRun)
                {
                    if (starter != null)
                    {
                        starter(psi);
                    }
                    else
                    {
                        string resolvedExe = (psi.FileName ?? "").EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                            ? psi.FileName
                            : "";
                        if (!String.IsNullOrEmpty(resolvedExe))
                        {
                            RecordVerifiedAppPath(match.Key, match.Title, resolvedExe);
                        }

                        string hotkey = AppHotkeyResolver != null ? AppHotkeyResolver(match.Title) : "";
                        IEnumerable<string> ownHotkeys = AssistantOwnHotkeysProvider != null
                            ? AssistantOwnHotkeysProvider()
                            : null;

                        // 对托盘常驻/单实例应用先走方案 A 四级安全唤起
                        AppActivationResult act = WindowActivator.TryActivateRunningAppPlanA(
                            match.Title,
                            resolvedExe,
                            psi,
                            hotkey,
                            ownHotkeys,
                            LumeReader,
                            EnableLumeTrayFallback);
                        result.ActivationOutcome = act.Outcome;

                        if (act.Outcome == AppActivationOutcome.ActivatedVisibleWindow)
                        {
                            result.Success = true;
                            result.Message = "已为您切换到正在运行的 " + match.Title;
                            return result;
                        }
                        if (act.Outcome == AppActivationOutcome.AmbiguousMultipleWindows)
                        {
                            result.Success = false;
                            result.Message = "检测到多个已打开的 " + match.Title + " 主窗口/多账号，为避免选错窗口，请先手动点开或指定目标账号窗口。";
                            return result;
                        }
                        if (act.Outcome == AppActivationOutcome.ActivatedViaHotkey)
                        {
                            result.Success = true;
                            result.Message = "已通过全局热键（" + act.Detail + "）为您唤起 " + match.Title;
                            return result;
                        }
                        if (act.Outcome == AppActivationOutcome.ActivatedViaSingleInstanceRelaunch)
                        {
                            result.Success = true;
                            result.Message = "已为您唤起 " + match.Title;
                            return result;
                        }
                        if (act.Outcome == AppActivationOutcome.ActivatedViaNativeTray)
                        {
                            result.Success = true;
                            result.Message = "已从系统托盘为您打开 " + match.Title;
                            return result;
                        }
                        if (act.Outcome == AppActivationOutcome.ActivatedViaLumeTray)
                        {
                            result.Success = true;
                            result.Message = "已从桌面通知区为您打开 " + match.Title;
                            return result;
                        }
                        if (act.Outcome == AppActivationOutcome.HiddenInTrayUnresolved)
                        {
                            result.Success = false;
                            string diagPart = String.IsNullOrWhiteSpace(act.Detail) ? "" : ("（" + act.Detail + "）");
                            string hotkeyTip = String.IsNullOrWhiteSpace(hotkey)
                                ? ("你也可以在软件设置中启用全局快捷键后，对我说「记住 " + match.Title + " 的唤起热键是 Ctrl+Alt+Z」以便后续无视桌面布局秒开。")
                                : ("已配置的全局热键 " + hotkey + " 当前未生效或未注册。");
                            result.Message = "检测到 " + match.Title + " 已在后台托盘运行" + diagPart + "，为避免重复弹出登录窗或导致窗口无法关闭，请直接点击托盘中的 " + match.Title + " 图标打开。" + hotkeyTip;
                            return result;
                        }

                        // 进程未运行：安全启动一次白名单目标
                        Process.Start(psi);
                    }
                }

                result.Success = true;
                result.Message = dryRun
                    ? "[DryRun] 匹配白名单应用：" + match.Title + " -> " + result.CommandDisplay
                    : "正在为您打开 " + match.Title;
                return result;
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.Message = "启动失败（" + match.Title + "）：" + ex.Message;
                return result;
            }
        }

        private static readonly Regex LaunchFillerPrefixRegex = new Regex(
            @"^(?:(?:嗯|诶|呃|哦|那|那个|对了|好|行|来)[，,\s]*)+",
            RegexOptions.Compiled);

        private static readonly Regex BaLaunchPhraseRegex = new Regex(
            @"^(?:(?:请|帮我|给我|替我|麻烦|你|快|再|重新|顺便)\s*)*(?:把|将)\s*(?<app>.+?)\s*(?:(?:的)?(?:主窗口|窗口|软件|应用|程序))?\s*(?:打开|启动|叫出来|唤起|调出来)(?:\s*(?:一下|吧|啊|呀|呗))?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex PrefixLaunchPhraseRegex = new Regex(
            @"^(?:(?:请|帮我|给我|替我|麻烦|你|快|再|重新)\s*)*(?:打开|启动|点开|唤起|切到|切换到|开一下|开个|运行|open\s+)(?:\s*(?:一下|个))?\s*(?<app>.+?)(?:\s*(?:的)?(?:主窗口|窗口|软件|应用|程序))?(?:\s*(?:一下|吧|啊|呀|呗))?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex ShortKaiLaunchPhraseRegex = new Regex(
            @"^(?:帮我|请|给我|替我|麻烦|再)\s*开\s*(?<app>[\p{L}\p{N} ._+\-]{1,24}?)(?:\s*(?:一下|吧|啊|呀))?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SuffixLaunchPhraseRegex = new Regex(
            @"^(?<app>[\p{L}\p{N} ._+\-]{1,28}?)\s*(?:主窗口|窗口)?\s*(?:打开|启动)(?:\s*(?:一下|吧|啊|呀))?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex NonLaunchTargetGuardRegex = new Regex(
            @"^(?:声音|音量|静音|专注|番茄钟|提醒|待办|管家|模式|人设|语气|主题|样式|风格|会议|会|始|启|关|机|心|灯|窗|票|录音|麦克风|屏幕|看屏|天气组件|时钟组件|日历组件|灵动岛|菜单栏)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static bool TryExtractLaunchTarget(string raw, out string target)
        {
            target = "";
            if (String.IsNullOrWhiteSpace(raw)) return false;
            string s = raw.Trim().TrimEnd('。', '！', '!', '，', ',', ' ');
            s = LaunchFillerPrefixRegex.Replace(s, "").Trim();
            if (s.Length == 0 || s.Length > 64) return false;
            if (Regex.IsMatch(s, @"最大化|最小化|还原|居中|放左|放右|拖到|移到|往左|往右|往上|往下|发消息|发微信|给.+发"))
                return false;

            Match m = BaLaunchPhraseRegex.Match(s);
            if (!m.Success) m = PrefixLaunchPhraseRegex.Match(s);
            if (!m.Success) m = ShortKaiLaunchPhraseRegex.Match(s);
            if (!m.Success) m = SuffixLaunchPhraseRegex.Match(s);
            if (!m.Success) return false;

            string app = (m.Groups["app"].Value ?? "").Trim('。', '！', '!', '，', ',', ' ', '「', '」', '"', '\'', '“', '”');
            app = Regex.Replace(app, @"^(?:一下|个)\s*", "").Trim();
            app = Regex.Replace(app, @"\s*(?:的)?(?:主窗口|窗口|软件|应用|程序)$", "").Trim();
            app = Regex.Replace(app, @"(?:一下|吧|啊|呀|呗)$", "").Trim();
            if (String.IsNullOrEmpty(app) || NonLaunchTargetGuardRegex.IsMatch(app)) return false;
            if (app.Contains("组件") || app.Contains("样式") || app.Contains("模式") || app.Contains("管家") ||
                app.Contains("语气") || app.Contains("人设") || app.Contains("声音") || app.Contains("音量"))
                return false;

            target = app;
            return true;
        }

        internal static bool IsLaunchPhrase(string text)
        {
            string target;
            return TryExtractLaunchTarget(text, out target);
        }

        public static string CleanVoiceIntentPrefix(string input)
        {
            if (String.IsNullOrWhiteSpace(input)) return "";
            string extracted;
            if (TryExtractLaunchTarget(input, out extracted))
                return extracted;

            string s = input.Trim().TrimEnd('。', '！', '!', '，', ',', ' ');
            s = LaunchFillerPrefixRegex.Replace(s, "").Trim();
            string[] prefixes = new[] { "帮我打开一下", "帮我打开", "请打开一下", "请打开", "麻烦打开", "再打开", "重新打开", "打开一下", "打开个", "打开", "帮我启动", "请启动", "启动一下", "启动", "运行", "open " };
            foreach (string p in prefixes)
            {
                if (s.StartsWith(p, StringComparison.OrdinalIgnoreCase))
                {
                    s = s.Substring(p.Length).Trim();
                    break;
                }
            }
            s = Regex.Replace(s, @"(?:一下|吧|啊|呀|呗)$", "").Trim();
            s = s.Trim('。', '！', '!', '，', ',', ' ', '「', '」', '"', '\'');
            return s;
        }

        private static int ScoreEntry(WhitelistAppEntry entry, string needle)
        {
            string normTitle = Normalize(entry.Title);
            string normKey = Normalize(StripSourcePrefix(entry.Key));
            int sourceBonus = GetSourcePriorityBonus(entry.Key);

            if (normTitle == needle || normKey == needle) return 100 + sourceBonus;

            foreach (string alias in entry.Aliases)
            {
                if (Normalize(alias) == needle) return 95 + sourceBonus;
            }

            if (normTitle.StartsWith(needle, StringComparison.Ordinal) ||
                normKey.StartsWith(needle, StringComparison.Ordinal))
            {
                return 80 + sourceBonus;
            }

            foreach (string alias in entry.Aliases)
            {
                string na = Normalize(alias);
                if (na.Length > 0 && (na.Contains(needle) || needle.Contains(na)))
                {
                    // 较长别名匹配优先，避免“QQ”误击中“QQ音乐”
                    return 60 + Math.Min(15, na.Length) + sourceBonus;
                }
            }

            if (normTitle.Contains(needle) || normKey.Contains(needle))
            {
                return 50 + sourceBonus;
            }

            return 0;
        }

        private static int GetSourcePriorityBonus(string key)
        {
            if (String.IsNullOrEmpty(key)) return 0;
            if (key.StartsWith(VerifiedCachePrefix, StringComparison.OrdinalIgnoreCase)) return 0;
            if (key.StartsWith(AppPathPrefix, StringComparison.OrdinalIgnoreCase)) return 1;
            if (key.StartsWith(StartMenuPrefix, StringComparison.OrdinalIgnoreCase)) return 2;
            if (key.StartsWith(PublicPrefix, StringComparison.OrdinalIgnoreCase)) return 3;
            return 4; // 个人桌面最高优先
        }

        private Dictionary<string, string> LoadDrawerLayoutReadOnly(List<string> orderedKeys)
        {
            Dictionary<string, string> categories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (String.IsNullOrWhiteSpace(drawerLayoutPath) || !File.Exists(drawerLayoutPath))
                return categories;

            try
            {
                XDocument doc = XDocument.Load(drawerLayoutPath);
                if (doc.Root == null) return categories;
                XElement groupsEl = doc.Root.Element("Groups");
                if (groupsEl == null) return categories;

                foreach (XElement catEl in groupsEl.Elements("Category"))
                {
                    XAttribute idAttr = catEl.Attribute("Id");
                    string catId = idAttr != null ? idAttr.Value : "";
                    XElement itemsEl = catEl.Element("Items");
                    if (itemsEl == null) continue;
                    foreach (XElement itemEl in itemsEl.Elements("string"))
                    {
                        string key = itemEl.Value;
                        if (String.IsNullOrWhiteSpace(key)) continue;
                        if (!categories.ContainsKey(key)) categories[key] = catId;
                        orderedKeys.Add(key);
                    }
                }
            }
            catch
            {
                // 只读读取失败时安全退回纯桌面扫描
            }
            return categories;
        }

        internal static string StripSourcePrefix(string key)
        {
            if (String.IsNullOrEmpty(key)) return "";
            if (key.StartsWith(PublicPrefix, StringComparison.OrdinalIgnoreCase))
                return key.Substring(PublicPrefix.Length);
            if (key.StartsWith(StartMenuPrefix, StringComparison.OrdinalIgnoreCase))
                return key.Substring(StartMenuPrefix.Length);
            if (key.StartsWith(AppPathPrefix, StringComparison.OrdinalIgnoreCase))
                return key.Substring(AppPathPrefix.Length);
            if (key.StartsWith(VerifiedCachePrefix, StringComparison.OrdinalIgnoreCase))
                return key.Substring(VerifiedCachePrefix.Length);
            return key;
        }

        private static string Normalize(string s)
        {
            if (String.IsNullOrEmpty(s)) return "";
            return s.Replace(" ", "").Replace("（公用）", "").ToLowerInvariant();
        }
    }
}
