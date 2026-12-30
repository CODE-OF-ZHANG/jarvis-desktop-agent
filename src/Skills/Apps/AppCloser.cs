using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace DesktopAssistant
{
    public enum AppCloseTier
    {
        None = 0,
        GentleCloseWindow = 1,
        ForceQuitProcess = 2
    }

    public sealed class CloseWindowCandidate
    {
        public IntPtr Hwnd { get; set; }
        public uint ProcessId { get; set; }
        public string ProcessName { get; set; }
        public string ExecutablePath { get; set; }
        public string ClassName { get; set; }
        public string Title { get; set; }
        public bool IsVisible { get; set; }
        public bool IsIconic { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }

        public CloseWindowCandidate()
        {
            ProcessName = "";
            ExecutablePath = "";
            ClassName = "";
            Title = "";
        }
    }

    public sealed class CloseProcessInfo
    {
        public uint ProcessId { get; set; }
        public string ProcessName { get; set; }
        public string ExecutablePath { get; set; }

        public CloseProcessInfo()
        {
            ProcessName = "";
            ExecutablePath = "";
        }
    }

    public interface IAppCloseBackend
    {
        List<CloseProcessInfo> FindProcesses(string[] processNames);
        List<CloseWindowCandidate> FindVisibleMainWindows(string[] processNames);
        bool SendWmClose(IntPtr hwnd);
        bool WaitProcessExit(uint pid, int timeoutMs);
        bool TerminateProcess(uint pid);
    }

    public sealed class AppCloseRequest
    {
        public string RawCommand { get; set; }
        public AppCloseTier Tier { get; set; }
        public string TargetQuery { get; set; }
        public string DisplayName { get; set; }
        public string[] ProcessNames { get; set; }
        public bool IsEditorOrOffice { get; set; }
        public bool IsTrayResident { get; set; }
        public bool IsProtected { get; set; }
        public string ProtectedReason { get; set; }
        public bool WhitelistMatched { get; set; }

        public AppCloseRequest()
        {
            RawCommand = "";
            TargetQuery = "";
            DisplayName = "";
            ProcessNames = new string[0];
            ProtectedReason = "";
        }
    }

    public sealed class AppCloseResult
    {
        public bool Success { get; set; }
        public bool Blocked { get; set; }
        public bool NeedsConfirmation { get; set; }
        public int ClosedWindowCount { get; set; }
        public int TerminatedProcessCount { get; set; }
        public int AmbiguousWindowCount { get; set; }
        public ConfirmationDecision Decision { get; set; }
        public string Message { get; set; }

        public AppCloseResult()
        {
            Message = "";
        }
    }

    /// <summary>
    /// 8.6 两档白名单应用关闭自然语言解析器：
    /// - 档位 1：「关闭/关掉/关了 <应用>」→ 温和关窗（WM_CLOSE）
    /// - 档位 2：「彻底退出/完全关闭/结束进程 <应用>」→ 15 秒确认卡后退出
    /// 自动排除停止/否定/询问/音量/专注/Lume 组件等已有语义。
    /// </summary>
    public static class AppCloseParser
    {
        private static readonly Regex Tier2PrefixRegex = new Regex(
            @"^(?:请|帮我|麻烦)?\s*(?:彻底退出|完全退出|彻底关闭|完全关闭|强制退出|强制关闭|强退|强杀|结束进程|杀掉进程|杀死进程|终止进程|关闭进程)\s*(?:一下)?\s*(?<app>.+?)\s*(?:的)?(?:进程|程序|软件|应用)?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex Tier2SuffixRegex = new Regex(
            @"^(?:请|帮我|麻烦)?\s*(?:结束|杀掉|杀死|干掉|终止|强行关闭|强制结束)\s*(?<app>.+?)\s*(?:的)?(?:进程|程序)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex Tier2BaRegex = new Regex(
            @"^(?:请|帮我|麻烦)?\s*(?:把|将)\s*(?<app>.+?)\s*(?:的)?(?:进程|程序|软件|应用)?\s*(?:彻底退出|完全退出|彻底关闭|完全关闭|强制退出|强制关闭|强退|强杀|结束进程|杀掉进程|杀死进程|终止进程)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex Tier1Regex = new Regex(
            @"^(?:请|帮我|麻烦)?\s*(?:关闭|关掉|关了|关一下|收起)\s*(?:一下)?\s*(?<app>.+?)(?:\s*(?:主窗口|窗口|软件|应用))?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex Tier1BaRegex = new Regex(
            @"^(?:请|帮我|麻烦)?\s*(?:把|将)\s*(?<app>.+?)\s*(?:主窗口|窗口|软件|应用)?\s*(?:关闭|关掉|关了|关一下|收起)(?:一下)?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex NonAppFeatureNounRegex = new Regex(
            @"^(?:声音|音量|静音|外放|扬声器|麦克风|语音|语音唤醒|播报|专注|番茄钟|提醒|每日简报|简报|闹钟|音乐|播放|歌曲|歌|组合|组合指令|看屏|代操作|屏幕|电脑|系统电源|显示器)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex LumeComponentPhraseRegex = new Regex(
            @"^(?:(?:桌面|lume)\s*)?(?:时钟|日历|天气|黄历|性能|倒数日|频谱|灵动岛|菜单栏|dock)(?:\s*组件)?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static bool IsLumeComponentPhrase(string target)
        {
            string t = (target ?? "").Trim();
            return t.Length > 0 && LumeComponentPhraseRegex.IsMatch(t);
        }

        public static bool TryParse(string text, out AppCloseTier tier, out string targetApp)
        {
            tier = AppCloseTier.None;
            targetApp = "";
            if (String.IsNullOrWhiteSpace(text)) return false;

            string trimmed = text.Trim().TrimEnd('。', '！', '!', '，', ',', ' ');
            if (String.IsNullOrEmpty(trimmed) || trimmed.Length > 120) return false;
            if (L2ActionParser.IsNegated(trimmed) || L2ActionParser.IsInquiry(text)) return false;

            Match m2 = Tier2PrefixRegex.Match(trimmed);
            if (!m2.Success) m2 = Tier2SuffixRegex.Match(trimmed);
            if (!m2.Success) m2 = Tier2BaRegex.Match(trimmed);
            if (m2.Success)
            {
                string app = CleanTarget(m2.Groups["app"].Value);
                if (IsCandidateTargetValid(app))
                {
                    tier = AppCloseTier.ForceQuitProcess;
                    targetApp = app;
                    return true;
                }
                return false;
            }

            Match m1 = Tier1Regex.Match(trimmed);
            if (!m1.Success) m1 = Tier1BaRegex.Match(trimmed);
            if (m1.Success)
            {
                string app = CleanTarget(m1.Groups["app"].Value);
                if (IsCandidateTargetValid(app))
                {
                    tier = AppCloseTier.GentleCloseWindow;
                    targetApp = app;
                    return true;
                }
            }
            return false;
        }

        private static string CleanTarget(string raw)
        {
            string s = (raw ?? "").Trim().Trim('「', '」', '"', '\'', '“', '”', ' ');
            if (s.StartsWith("一下", StringComparison.Ordinal)) s = s.Substring(2).Trim();
            return s;
        }

        private static bool IsCandidateTargetValid(string app)
        {
            if (String.IsNullOrWhiteSpace(app)) return false;
            if (NonAppFeatureNounRegex.IsMatch(app)) return false;
            if (IsLumeComponentPhrase(app)) return false;
            if (app.IndexOf("然后", StringComparison.Ordinal) >= 0 ||
                app.IndexOf("并且", StringComparison.Ordinal) >= 0 ||
                app.IndexOf("所有", StringComparison.Ordinal) >= 0 ||
                app.IndexOf("全部", StringComparison.Ordinal) >= 0)
                return false;
            return true;
        }
    }

    /// <summary>
    /// 8.6 白名单应用关闭与安全退出核心引擎：
    /// - 硬编码保护禁区（Lume*、旧 Desktop* 组件、DesktopAssistant/listen.py、Windows 系统关键进程）；
    /// - 严格应用身份解析（关 QQ 绝不影响 QQ音乐，关微信绝不影响企业微信）；
    /// - 档位 1 仅对唯一可见主窗发 WM_CLOSE，不强杀、不丢未保存数据；
    /// - 档位 2 拒绝静默强杀编辑器/办公文档类，其他白名单应用必须通过 15 秒二次确认卡确认。
    /// </summary>
    public static class AppCloser
    {
        private sealed class KnownAppIdentity
        {
            public string DisplayName;
            public string[] ProcessNames;
            public bool IsTrayResident;
            public bool IsEditorOrOffice;
            public string[] MatchKeys;
        }

        private static readonly HashSet<string> ProtectedSystemProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "explorer", "dwm", "csrss", "lsass", "winlogon", "wininit", "svchost", "system", "idle",
            "smss", "services", "sihost", "shellexperiencehost", "startmenuexperiencehost", "searchhost",
            "searchindexer", "textinputhost", "applicationframehost", "taskmgr", "ctfmon", "fontdrvhost",
            "spoolsv", "audiodg", "conhost", "runtimebroker", "securityhealthservice", "msmpeng", "nissrv",
            "registry", "ntoskrnl", "werfault", "dllhost", "lsaiso", "dashost", "wudfhost", "userinit",
            "logonui", "lockapp", "desktopassistant", "python", "pythonw",
            "desktopdrawer", "desktopisland", "desktopdock", "desktophud", "desktopsuite"
        };

        private static readonly HashSet<string> ProtectedChineseTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "系统资源管理器", "资源管理器", "文件资源管理器", "任务管理器", "任务栏", "桌面",
            "系统", "系统进程", "windows", "此电脑", "我的电脑", "回收站", "垃圾桶",
            "贾维斯", "助手", "桌面助手", "语音监听", "语音监听器", "监听器", "jarvis",
            "listen.py", "listen", "python"
        };

        private static readonly HashSet<string> EditorAndOfficeProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "notepad", "notepad++", "code", "devenv", "wps", "et", "wpp", "wpsoffice",
            "winword", "excel", "powerpnt", "onenote", "mspaint", "sublime_text",
            "idea64", "pycharm64", "webstorm64", "rider64", "clion64", "goland64",
            "typora", "obsidian", "photoshop", "kicad", "lceda", "wordpad"
        };

        private static readonly KnownAppIdentity[] KnownIdentities = new[]
        {
            new KnownAppIdentity { DisplayName = "微信", ProcessNames = new[] { "Weixin", "WeChat" }, IsTrayResident = true, MatchKeys = new[] { "微信", "wechat", "weixin" } },
            new KnownAppIdentity { DisplayName = "企业微信", ProcessNames = new[] { "WXWork" }, IsTrayResident = true, MatchKeys = new[] { "企业微信", "wecom", "wxwork" } },
            new KnownAppIdentity { DisplayName = "微信开发者工具", ProcessNames = new[] { "wechatdevtools" }, IsEditorOrOffice = true, MatchKeys = new[] { "微信开发者工具", "wechatdevtools" } },
            new KnownAppIdentity { DisplayName = "QQ", ProcessNames = new[] { "QQ", "QQNT" }, IsTrayResident = true, MatchKeys = new[] { "qq", "腾讯qq", "扣扣", "qqnt" } },
            new KnownAppIdentity { DisplayName = "TIM", ProcessNames = new[] { "TIM" }, IsTrayResident = true, MatchKeys = new[] { "tim" } },
            new KnownAppIdentity { DisplayName = "QQ 音乐", ProcessNames = new[] { "QQMusic" }, IsTrayResident = true, MatchKeys = new[] { "qq音乐", "qqmusic", "腾讯音乐" } },
            new KnownAppIdentity { DisplayName = "QQ 浏览器", ProcessNames = new[] { "QQBrowser" }, MatchKeys = new[] { "qq浏览器", "qqbrowser" } },
            new KnownAppIdentity { DisplayName = "网易云音乐", ProcessNames = new[] { "cloudmusic" }, IsTrayResident = true, MatchKeys = new[] { "网易云音乐", "网易云", "cloudmusic" } },
            new KnownAppIdentity { DisplayName = "飞书", ProcessNames = new[] { "Feishu", "Lark" }, IsTrayResident = true, MatchKeys = new[] { "飞书", "lark", "feishu" } },
            new KnownAppIdentity { DisplayName = "钉钉", ProcessNames = new[] { "DingTalk" }, IsTrayResident = true, MatchKeys = new[] { "钉钉", "dingtalk" } },
            new KnownAppIdentity { DisplayName = "腾讯会议", ProcessNames = new[] { "wemeetapp", "WeMeet" }, IsTrayResident = true, MatchKeys = new[] { "腾讯会议", "wemeet", "wemeetapp" } },
            new KnownAppIdentity { DisplayName = "记事本", ProcessNames = new[] { "notepad" }, IsEditorOrOffice = true, MatchKeys = new[] { "记事本", "notepad" } },
            new KnownAppIdentity { DisplayName = "Notepad++", ProcessNames = new[] { "notepad++" }, IsEditorOrOffice = true, MatchKeys = new[] { "notepad++" } },
            new KnownAppIdentity { DisplayName = "VS Code", ProcessNames = new[] { "Code" }, IsEditorOrOffice = true, MatchKeys = new[] { "vscode", "visualstudiocode", "code", "代码编辑器" } },
            new KnownAppIdentity { DisplayName = "Visual Studio", ProcessNames = new[] { "devenv" }, IsEditorOrOffice = true, MatchKeys = new[] { "visualstudio", "visualstudio2022", "devenv" } },
            new KnownAppIdentity { DisplayName = "WPS Office", ProcessNames = new[] { "wps", "et", "wpp", "wpsoffice" }, IsEditorOrOffice = true, MatchKeys = new[] { "wps", "wpsoffice" } },
            new KnownAppIdentity { DisplayName = "Word", ProcessNames = new[] { "WINWORD" }, IsEditorOrOffice = true, MatchKeys = new[] { "word", "winword" } },
            new KnownAppIdentity { DisplayName = "Excel", ProcessNames = new[] { "EXCEL" }, IsEditorOrOffice = true, MatchKeys = new[] { "excel" } },
            new KnownAppIdentity { DisplayName = "PowerPoint", ProcessNames = new[] { "POWERPNT" }, IsEditorOrOffice = true, MatchKeys = new[] { "powerpoint", "ppt", "powerpnt" } },
            new KnownAppIdentity { DisplayName = "Chrome", ProcessNames = new[] { "chrome" }, MatchKeys = new[] { "chrome", "谷歌浏览器", "googlechrome" } },
            new KnownAppIdentity { DisplayName = "Edge", ProcessNames = new[] { "msedge" }, MatchKeys = new[] { "edge", "微软浏览器", "microsoftedge", "msedge" } },
            new KnownAppIdentity { DisplayName = "Firefox", ProcessNames = new[] { "firefox" }, MatchKeys = new[] { "firefox", "火狐", "火狐浏览器" } },
            new KnownAppIdentity { DisplayName = "Everything", ProcessNames = new[] { "Everything" }, IsTrayResident = true, MatchKeys = new[] { "everything" } },
            new KnownAppIdentity { DisplayName = "画图", ProcessNames = new[] { "mspaint" }, IsEditorOrOffice = true, MatchKeys = new[] { "画图", "mspaint" } },
            new KnownAppIdentity { DisplayName = "计算器", ProcessNames = new[] { "CalculatorApp", "Calculator" }, MatchKeys = new[] { "计算器", "calculator" } }
        };

        public static bool IsProtectedTarget(string queryOrName, string processName, string executablePath, out string reason)
        {
            reason = "";
            string qNorm = NormalizeKey(queryOrName);
            string pNorm = StripExe(processName);

            if (AssistantPaths.RestrictedName(queryOrName) ||
                AssistantPaths.RestrictedName(processName) ||
                AssistantPaths.RestrictedName(executablePath) ||
                pNorm.StartsWith("lume", StringComparison.OrdinalIgnoreCase) ||
                qNorm.StartsWith("lume", StringComparison.OrdinalIgnoreCase))
            {
                reason = "安全拦截：禁止关闭 Lume 或旧桌面组件进程。";
                return true;
            }

            if (!String.IsNullOrWhiteSpace(executablePath))
            {
                if (AssistantPaths.IsProtected(executablePath) ||
                    executablePath.IndexOf("DesktopAssistant", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    executablePath.IndexOf("listen.py", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    reason = "安全拦截：禁止关闭受保护组件或助手自身进程。";
                    return true;
                }
            }

            if (ProtectedSystemProcesses.Contains(pNorm) || ProtectedSystemProcesses.Contains(StripExe(qNorm)) ||
                ProtectedChineseTargets.Contains(qNorm))
            {
                if (qNorm.Contains("贾维斯") || qNorm.Contains("助手") || qNorm.Contains("jarvis") ||
                    pNorm.Equals("desktopassistant", StringComparison.OrdinalIgnoreCase) ||
                    pNorm.Equals("python", StringComparison.OrdinalIgnoreCase) ||
                    pNorm.Equals("pythonw", StringComparison.OrdinalIgnoreCase) ||
                    qNorm.Contains("listen"))
                {
                    reason = "安全拦截：禁止通过应用关闭指令结束贾维斯自身或语音监听进程（退出助手请使用托盘菜单或文字窗口的「退出助手」）。";
                }
                else
                {
                    reason = "安全拦截：禁止关闭 Windows 系统关键进程或受保护系统组件。";
                }
                return true;
            }

            return false;
        }

        public static AppCloseRequest ResolveRequest(string rawCommand, AppCloseTier tier, string targetQuery, AppLauncher launcher)
        {
            AppCloseRequest req = new AppCloseRequest
            {
                RawCommand = rawCommand ?? "",
                Tier = tier,
                TargetQuery = (targetQuery ?? "").Trim()
            };

            string protectReason;
            if (IsProtectedTarget(req.TargetQuery, "", "", out protectReason))
            {
                req.IsProtected = true;
                req.ProtectedReason = protectReason;
                req.DisplayName = req.TargetQuery;
                return req;
            }

            string norm = NormalizeKey(req.TargetQuery);
            if (norm == "浏览器")
            {
                req.DisplayName = "浏览器";
                req.ProcessNames = new[] { "chrome", "msedge", "firefox" };
                req.WhitelistMatched = true;
                return req;
            }

            // 1. 优先精确匹配内置应用身份表（严格防误关：QQ 绝不命中 QQ音乐，微信绝不命中企业微信）
            for (int i = 0; i < KnownIdentities.Length; i++)
            {
                KnownAppIdentity id = KnownIdentities[i];
                for (int k = 0; k < id.MatchKeys.Length; k++)
                {
                    if (norm == id.MatchKeys[k])
                    {
                        req.DisplayName = id.DisplayName;
                        req.ProcessNames = id.ProcessNames;
                        req.IsTrayResident = id.IsTrayResident;
                        req.IsEditorOrOffice = id.IsEditorOrOffice;
                        req.WhitelistMatched = true;
                        return req;
                    }
                }
            }

            // 2. 通用白名单严格匹配反查（必须精确命中标题/Key/别名，绝不靠模糊子串误关其他软件）
            if (launcher != null)
            {
                WhitelistAppEntry entry = launcher.FindBestMatch(req.TargetQuery);
                if (entry != null && IsStrictWhitelistMatch(entry, norm))
                {
                    if (entry.Path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
                    {
                        req.IsProtected = true;
                        req.ProtectedReason = "安全拦截：禁止关闭系统外壳入口（" + entry.Title + "）。";
                        req.DisplayName = entry.Title;
                        return req;
                    }

                    string exePath = "";
                    try
                    {
                        ProcessStartInfo psi = entry.BuildSafeStartInfo(false);
                        exePath = psi != null ? (psi.FileName ?? "") : "";
                    }
                    catch { }

                    string procName = !String.IsNullOrWhiteSpace(exePath)
                        ? Path.GetFileNameWithoutExtension(exePath)
                        : "";

                    if (IsProtectedTarget(entry.Title, procName, exePath, out protectReason))
                    {
                        req.IsProtected = true;
                        req.ProtectedReason = protectReason;
                        req.DisplayName = entry.Title;
                        return req;
                    }

                    if (!String.IsNullOrWhiteSpace(procName))
                    {
                        req.DisplayName = entry.Title;
                        req.ProcessNames = new[] { procName };
                        req.IsEditorOrOffice = EditorAndOfficeProcesses.Contains(procName);
                        req.WhitelistMatched = true;
                        return req;
                    }
                }
            }

            req.DisplayName = req.TargetQuery;
            req.WhitelistMatched = false;
            return req;
        }

        private static bool IsStrictWhitelistMatch(WhitelistAppEntry entry, string normNeedle)
        {
            if (entry == null || String.IsNullOrEmpty(normNeedle)) return false;
            if (NormalizeKey(entry.Title) == normNeedle) return true;
            if (NormalizeKey(AppLauncher.StripSourcePrefix(entry.Key)) == normNeedle) return true;
            if (entry.Aliases != null)
            {
                for (int i = 0; i < entry.Aliases.Count; i++)
                {
                    if (NormalizeKey(entry.Aliases[i]) == normNeedle) return true;
                }
            }
            return false;
        }

        /// <summary>
        /// 档位 1 执行：仅对精确匹配的唯一可见主窗发 WM_CLOSE，绝不强杀进程。
        /// </summary>
        public static AppCloseResult ExecuteGentleClose(AppCloseRequest req, IAppCloseBackend backend)
        {
            if (req == null)
                return new AppCloseResult { Message = "关闭请求无效。" };

            if (req.IsProtected)
                return new AppCloseResult { Blocked = true, Message = req.ProtectedReason };

            if (!req.WhitelistMatched || req.ProcessNames == null || req.ProcessNames.Length == 0)
            {
                return new AppCloseResult
                {
                    Message = "未在白名单应用中找到可关闭的「" + req.TargetQuery + "」，未执行关闭操作。"
                };
            }

            IAppCloseBackend be = backend ?? NativeAppCloseBackend.Instance;
            List<CloseProcessInfo> running = FilterSafeProcesses(be.FindProcesses(req.ProcessNames));
            if (running.Count == 0)
            {
                return new AppCloseResult
                {
                    Success = false,
                    Message = req.DisplayName + " 当前未运行。"
                };
            }

            List<CloseWindowCandidate> visibleWindows = FilterSafeVisibleWindows(be.FindVisibleMainWindows(req.ProcessNames));
            if (visibleWindows.Count == 0)
            {
                return new AppCloseResult
                {
                    Success = false,
                    Message = req.DisplayName + " 当前没有打开的窗口（已在托盘运行）；如需完全结束进程，请说「彻底退出 " + req.DisplayName + "」。"
                };
            }

            if (visibleWindows.Count > 1)
            {
                List<string> titles = new List<string>();
                for (int i = 0; i < Math.Min(5, visibleWindows.Count); i++)
                {
                    string t = String.IsNullOrWhiteSpace(visibleWindows[i].Title)
                        ? visibleWindows[i].ProcessName
                        : visibleWindows[i].Title.Trim();
                    titles.Add("「" + t + "」");
                }
                return new AppCloseResult
                {
                    Success = false,
                    AmbiguousWindowCount = visibleWindows.Count,
                    Message = "检测到 " + visibleWindows.Count + " 个打开的 " + req.DisplayName + " 窗口（" +
                        String.Join("、", titles.ToArray()) + "），为避免误关，请先明确保留目标窗口或手动关闭。"
                };
            }

            CloseWindowCandidate targetWin = visibleWindows[0];
            bool sent = be.SendWmClose(targetWin.Hwnd);
            if (!sent)
            {
                return new AppCloseResult
                {
                    Success = false,
                    Message = "向 " + req.DisplayName + " 发送关闭窗口消息失败，请手动关闭。"
                };
            }

            string msg;
            if (req.IsTrayResident)
                msg = "已关闭 " + req.DisplayName + " 主窗口（按应用设置收回托盘）。";
            else if (req.IsEditorOrOffice)
                msg = "已向 " + req.DisplayName + " 发送关闭窗口请求（若有未保存内容，软件会保留保存提示）。";
            else
                msg = "已关闭 " + req.DisplayName + " 窗口。";

            return new AppCloseResult
            {
                Success = true,
                ClosedWindowCount = 1,
                Message = msg
            };
        }

        internal static List<CloseProcessInfo> FilterSafeProcesses(List<CloseProcessInfo> list)
        {
            List<CloseProcessInfo> safe = new List<CloseProcessInfo>();
            if (list == null) return safe;
            int ownPid = 0;
            try { ownPid = Process.GetCurrentProcess().Id; } catch { }

            for (int i = 0; i < list.Count; i++)
            {
                CloseProcessInfo p = list[i];
                if (p == null || p.ProcessId == 0 || (int)p.ProcessId == ownPid) continue;
                string reason;
                if (IsProtectedTarget("", p.ProcessName, p.ExecutablePath, out reason)) continue;
                safe.Add(p);
            }
            return safe;
        }

        internal static List<CloseWindowCandidate> FilterSafeVisibleWindows(List<CloseWindowCandidate> list)
        {
            List<CloseWindowCandidate> safe = new List<CloseWindowCandidate>();
            if (list == null) return safe;
            int ownPid = 0;
            try { ownPid = Process.GetCurrentProcess().Id; } catch { }

            for (int i = 0; i < list.Count; i++)
            {
                CloseWindowCandidate w = list[i];
                if (w == null || w.Hwnd == IntPtr.Zero || !w.IsVisible || (int)w.ProcessId == ownPid) continue;
                string reason;
                if (IsProtectedTarget("", w.ProcessName, w.ExecutablePath, out reason)) continue;
                safe.Add(w);
            }
            return safe;
        }

        public static ConfirmationDecision ParseQuitConfirmation(string utterance, string appDisplayName)
        {
            if (String.IsNullOrWhiteSpace(utterance)) return ConfirmationDecision.None;
            string norm = utterance.Trim().TrimEnd('。', '！', '!', '.').Replace(" ", "").ToLowerInvariant();

            string[] cancelWords = new[] { "取消", "算了", "别退", "不要退", "不退了", "别关", "不要关", "停止", "放弃", "cancel" };
            for (int i = 0; i < cancelWords.Length; i++)
            {
                if (norm.Contains(cancelWords[i]))
                    return ConfirmationDecision.Cancel;
            }

            if (norm == "确认退出") return ConfirmationDecision.Confirm;
            if (!String.IsNullOrWhiteSpace(appDisplayName))
            {
                string appNorm = NormalizeKey(appDisplayName);
                if (norm == "确认退出" + appNorm || norm == "确认彻底退出" + appNorm)
                    return ConfirmationDecision.Confirm;
            }
            return ConfirmationDecision.None;
        }

        internal static string NormalizeKey(string s)
        {
            if (String.IsNullOrWhiteSpace(s)) return "";
            return s.Trim().Replace(" ", "").Replace("（公用）", "").Replace("(公用)", "").ToLowerInvariant();
        }

        private static string StripExe(string name)
        {
            string n = (name ?? "").Trim().ToLowerInvariant();
            if (n.EndsWith(".exe", StringComparison.Ordinal))
                n = n.Substring(0, n.Length - 4);
            return n;
        }
    }

    /// <summary>
    /// 8.6 档位 2「彻底退出」15 秒二次确认协调器（复用 ActionLease + 右下角确认卡 + 语音/文字/按钮确认）。
    /// </summary>
    public sealed class AppCloseCoordinator : IDisposable
    {
        private sealed class PendingQuitSession
        {
            public string AppDisplayName;
            public DateTime ExpiresUtc;
            public int TimeoutMs;
            public readonly Stopwatch Elapsed = Stopwatch.StartNew();
            public ConfirmationDecision Decision;
            public bool Ready;
            public bool Speaking;
            public ManualResetEventSlim Resolved = new ManualResetEventSlim(false);

            public bool IsExpired(DateTime nowUtc)
            {
                return nowUtc >= ExpiresUtc || Elapsed.ElapsedMilliseconds >= TimeoutMs;
            }
        }

        private readonly IAppCloseBackend backend;
        private readonly Func<DateTime> utcNowProvider;
        private readonly object gate = new object();
        private PendingQuitSession activeSession;
        private volatile bool disposed;
        private int cancellationVersion;

        public Action<int> ListenForDecision { get; set; }

        public AppCloseCoordinator(IAppCloseBackend backend, Func<DateTime> utcNowProvider)
        {
            this.backend = backend ?? NativeAppCloseBackend.Instance;
            this.utcNowProvider = utcNowProvider ?? delegate { return DateTime.UtcNow; };
        }

        public bool HasPendingConfirmation
        {
            get
            {
                lock (gate)
                {
                    return activeSession != null && activeSession.Ready &&
                           activeSession.Decision == ConfirmationDecision.None &&
                           !activeSession.IsExpired(utcNowProvider());
                }
            }
        }

        public int RemainingConfirmationMs
        {
            get
            {
                lock (gate)
                {
                    PendingQuitSession s = activeSession;
                    if (s == null || !s.Ready || s.Decision != ConfirmationDecision.None) return 0;
                    return Math.Max(0, Math.Min(s.TimeoutMs - (int)s.Elapsed.ElapsedMilliseconds,
                        (int)Math.Min(s.TimeoutMs, (s.ExpiresUtc - utcNowProvider()).TotalMilliseconds)));
                }
            }
        }

        public void CancelActive()
        {
            Interlocked.Increment(ref cancellationVersion);
            lock (gate)
            {
                if (activeSession == null) return;
                activeSession.Decision = ConfirmationDecision.Cancel;
                activeSession.Resolved.Set();
            }
        }

        public bool SubmitVoiceDecision(string utterance, out ConfirmationDecision parsedDecision)
        {
            return SubmitDecision(utterance, true, out parsedDecision);
        }

        public bool SubmitTextDecision(string text, out ConfirmationDecision parsedDecision)
        {
            return SubmitDecision(text, false, out parsedDecision);
        }

        private bool SubmitDecision(string text, bool voice, out ConfirmationDecision parsedDecision)
        {
            parsedDecision = ConfirmationDecision.None;
            lock (gate)
            {
                PendingQuitSession s = activeSession;
                if (s == null || !s.Ready || s.Decision != ConfirmationDecision.None) return false;
                if (s.IsExpired(utcNowProvider()))
                {
                    s.Decision = parsedDecision = ConfirmationDecision.Expired;
                    s.Resolved.Set();
                    return false;
                }
                parsedDecision = AppCloser.ParseQuitConfirmation(text, s.AppDisplayName);
                if (parsedDecision == ConfirmationDecision.None ||
                    (voice && s.Speaking && parsedDecision == ConfirmationDecision.Confirm))
                {
                    return false;
                }
                s.Decision = parsedDecision;
                s.Resolved.Set();
                return true;
            }
        }

        public AppCloseResult ExecuteForceQuit(
            AppCloseRequest req,
            IIslandControlClient island,
            bool? micOwned,
            Action<string> speakCallback,
            int confirmTimeoutMs,
            int pollIntervalMs,
            Func<bool> isLocked = null)
        {
            if (disposed || req == null)
                return new AppCloseResult { Decision = ConfirmationDecision.Cancel, Message = "退出请求无效。" };

            if (req.IsProtected)
                return new AppCloseResult { Blocked = true, Decision = ConfirmationDecision.Cancel, Message = req.ProtectedReason };

            if (!req.WhitelistMatched || req.ProcessNames == null || req.ProcessNames.Length == 0)
            {
                return new AppCloseResult
                {
                    Decision = ConfirmationDecision.Cancel,
                    Message = "未在白名单应用中找到可退出的「" + req.TargetQuery + "」，未执行进程终止。"
                };
            }

            // 编辑器 / IDE / 办公文档类拒绝静默强杀防丢稿
            if (req.IsEditorOrOffice)
            {
                return new AppCloseResult
                {
                    Blocked = true,
                    Decision = ConfirmationDecision.Cancel,
                    Message = req.DisplayName + " 属于编辑器或办公文档软件，为防止丢失未保存文档，已拒绝强制结束进程。请先保存文档，或说「关闭 " + req.DisplayName + "」温和关闭窗口。"
                };
            }

            List<CloseProcessInfo> runningBefore = AppCloser.FilterSafeProcesses(backend.FindProcesses(req.ProcessNames));
            if (runningBefore.Count == 0)
            {
                return new AppCloseResult
                {
                    Decision = ConfirmationDecision.Cancel,
                    Message = req.DisplayName + " 当前未运行，无需退出。"
                };
            }

            if (island == null)
            {
                return new AppCloseResult
                {
                    Decision = ConfirmationDecision.Cancel,
                    Message = "缺少可用确认卡，已拒绝执行彻底退出。"
                };
            }

            int version = Volatile.Read(ref cancellationVersion);
            Func<bool> canContinue = delegate
            {
                return !disposed && version == Volatile.Read(ref cancellationVersion) && (isLocked == null || !isLocked());
            };

            using (ActionLease lease = ActionLease.TryAcquire())
            {
                if (lease == null)
                {
                    return new AppCloseResult
                    {
                        Decision = ConfirmationDecision.Cancel,
                        Message = "已有待确认或代操作任务正在进行，请先完成或取消。"
                    };
                }

                int timeoutMs = Math.Max(500, Math.Min(15000, confirmTimeoutMs <= 0 ? 15000 : confirmTimeoutMs));
                int pollMs = Math.Max(25, Math.Min(100, pollIntervalMs <= 0 ? 100 : pollIntervalMs));
                string cardId = "appquit_" + Guid.NewGuid().ToString("N");
                string procLabel = String.Join(", ", runningBefore.Select(p => p.ProcessName).Distinct(StringComparer.OrdinalIgnoreCase).ToArray());

                PendingQuitSession session = new PendingQuitSession
                {
                    AppDisplayName = req.DisplayName,
                    TimeoutMs = timeoutMs,
                    ExpiresUtc = utcNowProvider().AddMilliseconds(timeoutMs)
                };

                Action<int> listen = micOwned == true ? ListenForDecision : null;
                lock (gate) activeSession = session;
                try
                {
                    IslandPipeResponse cardResp = island.SetAssistantState(
                        "confirm",
                        "确认彻底退出 · " + req.DisplayName,
                        "即将结束 " + req.DisplayName + "（" + procLabel + "，共 " + runningBefore.Count + " 个进程），未保存状态将丢失。",
                        "15 秒内点「确认退出」或明确回复「确认退出」",
                        0,
                        timeoutMs,
                        micOwned,
                        cardId,
                        new List<AssistantCardAction>
                        {
                            new AssistantCardAction { Id = "confirm", Label = "确认退出", IsPrimary = true },
                            new AssistantCardAction { Id = "cancel", Label = "取消" }
                        },
                        false);

                    if (cardResp == null || !cardResp.Ok)
                    {
                        return new AppCloseResult { Decision = ConfirmationDecision.Cancel, Message = "确认卡不可用，已取消彻底退出。" };
                    }

                    lock (gate)
                    {
                        session.Speaking = speakCallback != null;
                        session.Ready = true;
                    }

                    if (speakCallback != null || listen != null)
                    {
                        ThreadPool.QueueUserWorkItem(delegate
                        {
                            lock (gate) if (activeSession != session || RemainingConfirmationMs == 0) return;
                            if (speakCallback != null)
                            {
                                try { speakCallback("即将彻底退出" + req.DisplayName + "，请在 15 秒内点击确认退出或明确说确认退出。"); }
                                catch { }
                            }
                            lock (gate)
                            {
                                if (activeSession != session) return;
                                session.Speaking = false;
                                int rem = RemainingConfirmationMs;
                                if (listen != null && rem > 0)
                                {
                                    try { listen(rem); } catch { }
                                }
                            }
                        });
                    }

                    while (RemainingConfirmationMs > 0)
                    {
                        session.Resolved.Wait(Math.Min(pollMs, RemainingConfirmationMs));
                        if (!canContinue()) { CancelActive(); break; }

                        ConfirmResultInfo info;
                        IslandPipeResponse resp = island.GetConfirmResult(cardId, out info);
                        if (resp == null || !resp.Ok || info == null) { CancelActive(); break; }
                        if (info.ConfirmId != cardId) continue;

                        lock (gate)
                        {
                            if (info.Status == "cancelled") session.Decision = ConfirmationDecision.Cancel;
                            else if (info.Status == "expired") session.Decision = ConfirmationDecision.Expired;
                            else if (session.Decision == ConfirmationDecision.None &&
                                     info.Status == "confirmed" && info.ActionId == "confirm")
                            {
                                session.Decision = ConfirmationDecision.Confirm;
                            }
                        }
                    }

                    ConfirmationDecision decision;
                    lock (gate)
                    {
                        if (session.Decision == ConfirmationDecision.None ||
                            (session.Decision == ConfirmationDecision.Confirm && session.IsExpired(utcNowProvider())))
                        {
                            session.Decision = ConfirmationDecision.Expired;
                        }
                        decision = session.Decision;
                    }

                    if (decision != ConfirmationDecision.Confirm || !canContinue())
                    {
                        return new AppCloseResult
                        {
                            Success = false,
                            Decision = decision == ConfirmationDecision.Expired ? ConfirmationDecision.Expired : ConfirmationDecision.Cancel,
                            Message = decision == ConfirmationDecision.Expired
                                ? ("确认超时，未退出 " + req.DisplayName + "。")
                                : ("已取消，未退出 " + req.DisplayName + "。")
                        };
                    }

                    // 获确认：先对可见主窗发 WM_CLOSE 给软件优雅收尾机会，再复核安全名单终止剩余目标进程
                    List<CloseWindowCandidate> vis = AppCloser.FilterSafeVisibleWindows(backend.FindVisibleMainWindows(req.ProcessNames));
                    for (int i = 0; i < vis.Count; i++)
                    {
                        backend.SendWmClose(vis[i].Hwnd);
                    }

                    List<CloseProcessInfo> currentProcs = AppCloser.FilterSafeProcesses(backend.FindProcesses(req.ProcessNames));
                    int terminated = 0;
                    for (int i = 0; i < currentProcs.Count; i++)
                    {
                        CloseProcessInfo p = currentProcs[i];
                        if (vis.Count > 0 && backend.WaitProcessExit(p.ProcessId, 250))
                        {
                            terminated++;
                            continue;
                        }
                        if (backend.TerminateProcess(p.ProcessId))
                            terminated++;
                    }

                    return new AppCloseResult
                    {
                        Success = terminated > 0,
                        Decision = ConfirmationDecision.Confirm,
                        TerminatedProcessCount = terminated,
                        Message = terminated > 0
                            ? ("已彻底退出 " + req.DisplayName + "（已结束 " + terminated + " 个进程）。")
                            : ("未能结束 " + req.DisplayName + " 进程（可能已退出或权限不足）。")
                    };
                }
                finally
                {
                    lock (gate) if (activeSession == session) activeSession = null;
                    if (listen != null) { try { listen(0); } catch { } }
                    session.Resolved.Dispose();
                    ActionLease.EndCard(island, cardId);
                }
            }
        }

        public void Dispose()
        {
            disposed = true;
            CancelActive();
        }
    }

    /// <summary>
    /// 真实 Windows Win32 应用关闭后端：
    /// - 档位 1 仅对可见主窗异步 PostMessage(WM_CLOSE)，绝不卡死模态保存对话框；
    /// - 档位 2 终止前再次复核进程名与可执行路径，绝不误杀受保护进程。
    /// </summary>
    public sealed class NativeAppCloseBackend : IAppCloseBackend
    {
        public static readonly NativeAppCloseBackend Instance = new NativeAppCloseBackend();

        private const uint WM_CLOSE = 0x0010;
        private const uint GW_OWNER = 4;
        private const int DWMWA_CLOAKED = 14;

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left, Top, Right, Bottom;
        }

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        public List<CloseProcessInfo> FindProcesses(string[] processNames)
        {
            List<CloseProcessInfo> list = new List<CloseProcessInfo>();
            if (processNames == null || processNames.Length == 0) return list;

            HashSet<uint> seenPids = new HashSet<uint>();
            for (int i = 0; i < processNames.Length; i++)
            {
                string pn = (processNames[i] ?? "").Trim();
                if (String.IsNullOrEmpty(pn)) continue;
                try
                {
                    Process[] procs = Process.GetProcessesByName(pn);
                    for (int p = 0; p < procs.Length; p++)
                    {
                        try
                        {
                            uint pid = (uint)procs[p].Id;
                            if (!seenPids.Add(pid)) continue;
                            string exe = "";
                            try { exe = procs[p].MainModule != null ? (procs[p].MainModule.FileName ?? "") : ""; }
                            catch { }
                            list.Add(new CloseProcessInfo
                            {
                                ProcessId = pid,
                                ProcessName = procs[p].ProcessName ?? pn,
                                ExecutablePath = exe
                            });
                        }
                        finally
                        {
                            try { procs[p].Dispose(); } catch { }
                        }
                    }
                }
                catch { }
            }
            return list;
        }

        public List<CloseWindowCandidate> FindVisibleMainWindows(string[] processNames)
        {
            List<CloseWindowCandidate> windows = new List<CloseWindowCandidate>();
            List<CloseProcessInfo> procs = FindProcesses(processNames);
            if (procs.Count == 0) return windows;

            Dictionary<uint, CloseProcessInfo> pidMap = new Dictionary<uint, CloseProcessInfo>();
            for (int i = 0; i < procs.Count; i++)
                pidMap[procs[i].ProcessId] = procs[i];

            EnumWindows(delegate (IntPtr hWnd, IntPtr lParam)
            {
                uint pid;
                GetWindowThreadProcessId(hWnd, out pid);
                CloseProcessInfo procInfo;
                if (!pidMap.TryGetValue(pid, out procInfo)) return true;
                if (!IsWindowVisible(hWnd)) return true;
                if (GetWindow(hWnd, GW_OWNER) != IntPtr.Zero) return true;
                int cloaked = 0;
                try
                {
                    if (DwmGetWindowAttribute(hWnd, DWMWA_CLOAKED, out cloaked, sizeof(int)) == 0 && cloaked != 0)
                        return true;
                }
                catch { }

                StringBuilder clsSb = new StringBuilder(128);
                GetClassName(hWnd, clsSb, clsSb.Capacity);
                StringBuilder titleSb = new StringBuilder(256);
                GetWindowText(hWnd, titleSb, titleSb.Capacity);

                RECT wr;
                int w = 0, h = 0;
                if (GetWindowRect(hWnd, out wr))
                {
                    w = Math.Max(0, wr.Right - wr.Left);
                    h = Math.Max(0, wr.Bottom - wr.Top);
                }

                bool iconic = IsIconic(hWnd);
                WindowCandidate scoreProbe = new WindowCandidate
                {
                    Hwnd = hWnd,
                    ProcessId = pid,
                    ProcessName = procInfo.ProcessName,
                    ClassName = clsSb.ToString(),
                    Title = titleSb.ToString(),
                    IsVisible = true,
                    IsIconic = iconic,
                    Width = w,
                    Height = h
                };
                if (WindowActivator.ScoreWindowCandidate(scoreProbe) < 80)
                    return true;

                windows.Add(new CloseWindowCandidate
                {
                    Hwnd = hWnd,
                    ProcessId = pid,
                    ProcessName = procInfo.ProcessName,
                    ExecutablePath = procInfo.ExecutablePath,
                    ClassName = scoreProbe.ClassName,
                    Title = scoreProbe.Title,
                    IsVisible = true,
                    IsIconic = iconic,
                    Width = w,
                    Height = h
                });
                return true;
            }, IntPtr.Zero);

            return windows;
        }

        public bool SendWmClose(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd) || !IsWindowVisible(hwnd)) return false;
            return PostMessage(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        }

        public bool WaitProcessExit(uint pid, int timeoutMs)
        {
            try
            {
                using (Process p = Process.GetProcessById((int)pid))
                {
                    return p.WaitForExit(Math.Max(50, timeoutMs));
                }
            }
            catch (ArgumentException)
            {
                return true; // 已退出
            }
            catch
            {
                return false;
            }
        }

        public bool TerminateProcess(uint pid)
        {
            try
            {
                using (Process p = Process.GetProcessById((int)pid))
                {
                    string exe = "";
                    try { exe = p.MainModule != null ? (p.MainModule.FileName ?? "") : ""; }
                    catch { }
                    string reason;
                    if (AppCloser.IsProtectedTarget("", p.ProcessName, exe, out reason))
                        return false;
                    p.Kill();
                    p.WaitForExit(1500);
                    return true;
                }
            }
            catch (ArgumentException)
            {
                return true; // 已退出
            }
            catch
            {
                return false;
            }
        }
    }
}
