using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace DesktopAssistant
{
    // 本地结构化数据不进入聊天记录或模型工具。组合与偏好分开保存，任一损坏都拒绝覆盖原件。
    internal sealed class PersonalFile<T>
    {
        private readonly string path;
        private readonly byte[] entropy;

        internal PersonalFile(string root, string name)
        {
            path = Path.Combine(root, name + ".bin");
            entropy = Encoding.UTF8.GetBytes("DesktopAssistant." + name + ".v1");
        }

        internal bool Exists { get { return File.Exists(path); } }

        internal Dictionary<string,T> Read()
        {
            if (AssistantPaths.IsProtected(path)) throw new UnauthorizedAccessException();
            if (!Exists) return new Dictionary<string,T>(StringComparer.OrdinalIgnoreCase);
            if (new FileInfo(path).Length > 1024 * 1024) throw new InvalidDataException();
            byte[] plain = ProtectedData.Unprotect(File.ReadAllBytes(path), entropy, DataProtectionScope.CurrentUser);
            var values = new JavaScriptSerializer().Deserialize<Dictionary<string,T>>(Encoding.UTF8.GetString(plain));
            if (values == null || values.Any(pair => String.IsNullOrWhiteSpace(pair.Key) || pair.Value == null))
                throw new InvalidDataException();
            return new Dictionary<string,T>(values, StringComparer.OrdinalIgnoreCase);
        }

        internal void Save(Dictionary<string,T> values)
        {
            if (AssistantPaths.IsProtected(path)) throw new UnauthorizedAccessException();
            byte[] plain = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(values));
            byte[] encrypted = ProtectedData.Protect(plain, entropy, DataProtectionScope.CurrentUser);
            if (encrypted.Length > 1024 * 1024) throw new InvalidDataException();
            SettingsStore.WriteAllBytesAtomic(path, encrypted);
        }
    }

    internal sealed class Preference
    {
        public string Value { get; set; }
        public string Kind { get; set; }
    }

    internal sealed class LocalFeatures
    {
        private readonly PersonalFile<Preference> preferences;
        private readonly LocalCombinations groups;
        private readonly Func<DateTime> now;
        private readonly string mutexName;
        private WindowSplit windows;
        internal readonly ScopedFileSearch Files = new ScopedFileSearch();
        private string lastKey;
        private string clearSnapshot;
        private DateTime clearUntil;
        private const string Project = "工作目录";
        private const string MemoryPrefix = @"^(?:记住|请记住|帮我记住|忘记|你记住了什么|查看记忆|记忆帮助|(?:确认)?清空记忆|把(?:我的)?(?:偏好|工作目录|项目目录|工作项目|项目路径|编辑器|应用别名).*改成)";
        private const string Update = @"^把(?:我的)?(.{1,32}?)改成\s*(.+)$";
        private const string MemoryHelp = "可说“记住我常用的编辑器是 VS Code”“记住应用别名 小绿 是 微信”“把工作目录改成 D:\\项目”。输入“查看记忆”“忘记编辑器”或“清空记忆”。";
        private static readonly Regex Sensitive = new Regex(
            @"密码|密钥|口令|验证码|隐私|账户|账号|银行卡|聊天|消息|正文|通知|剪贴板|代码片段|源代码|源码|截图|截屏|授权|允许|同意|确认|发送|自动|执行|脚本|代操作|关闭|启动|下载|删除|运行命令|支付|购买|转账|开通|运行脚本|换壁纸|lume|freefall|Desktop(?:Dock|Drawer|Hud|Island|Suite|Assistant)|passw(?:or)?d|api[ _-]?key|secret|token|bearer|cookie|sk[-_]|[a-z0-9_-]{30,}|\d{6,}|[\r\n]",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal LocalFeatures(SettingsStore store, AppLauncher launcher, IIslandControlClient bridge,
            Func<DateTime> clock, Action<ProcessStartInfo> starter)
        {
            now = clock ?? (() => DateTime.Now);
            windows = new WindowSplit(launcher);
            if (store == null) return;
            preferences = new PersonalFile<Preference>(store.DataDirectory, "preferences");
            groups = new LocalCombinations(store.DataDirectory, launcher, bridge, windows, starter);
            using (var sha = SHA256.Create())
                mutexName = @"Local\DesktopAssistant.Local." + BitConverter.ToString(sha.ComputeHash(
                    Encoding.UTF8.GetBytes(Path.GetFullPath(store.DataDirectory).TrimEnd('\\').ToUpperInvariant())));
        }

        internal void SetWindowSplitForTest(WindowSplit custom)
        {
            if (custom != null) windows = custom;
        }

        internal string TryReadPreference(string key)
        {
            if (preferences == null || !preferences.Exists || String.IsNullOrWhiteSpace(key)) return "";
            try
            {
                using (var gate = new Mutex(false, mutexName))
                {
                    try { if (!gate.WaitOne(400)) return ""; }
                    catch (AbandonedMutexException) { }
                    try
                    {
                        var map = preferences.Read();
                        Preference p;
                        if (map.TryGetValue(Key(key), out p) && p != null && !String.IsNullOrWhiteSpace(p.Value))
                            return p.Value.Trim();
                        return "";
                    }
                    finally { gate.ReleaseMutex(); }
                }
            }
            catch { return ""; }
        }

        internal RouteResult TryHandleNaturalPreferencePhrase(string text)
        {
            if (preferences == null || groups == null || String.IsNullOrWhiteSpace(text)) return null;
            string t = Clean(text);
            if (t.Length == 0 || t.Length > 80 || L2ActionParser.IsInquiry(t) || L2ActionParser.IsNegated(t)) return null;

            // 1. 「以后听歌默认开/用 QQ音乐」
            Match mMusic = Regex.Match(t, @"^(?:请|帮我)?(?:记住)?(?:以后|平时)?(?:听歌|听音乐)(?:默认|都|优先)?(?:开|打开|用)\s*(?<app>.+?)(?:吧)?$");
            if (mMusic.Success)
            {
                string app = mMusic.Groups["app"].Value.Trim().Trim('「', '」', '"', '\'', '“', '”');
                if (AssistantPaths.RestrictedName(app) || Sensitive.IsMatch(app) || !groups.ValidApp(app))
                    return Response("memory", "本地记忆", "拒绝保存未核验或受保护的应用偏好。");
                return SavePreferenceDirect("默认音乐软件", app, "app");
            }

            // 2. 「以后我说 小绿 就是指 微信」
            Match mAlias = Regex.Match(t, @"^(?:请|帮我)?(?:记住)?以后我说\s*(?<alias>[\p{L}\p{N} _-]{1,20}?)\s*(?:就是指|就是|指的是|指)\s*(?<app>.+?)(?:吧)?$");
            if (mAlias.Success)
            {
                string alias = mAlias.Groups["alias"].Value.Trim();
                string app = mAlias.Groups["app"].Value.Trim().Trim('「', '」', '"', '\'', '“', '”');
                if (AssistantPaths.RestrictedName(alias) || AssistantPaths.RestrictedName(app) ||
                    Sensitive.IsMatch(alias) || Sensitive.IsMatch(app) || !groups.ValidApp(app))
                    return Response("memory", "本地记忆", "拒绝保存敏感或未核验的应用别名。");
                return SavePreferenceDirect(alias, app, "app");
            }

            // 3. 「写代码时爱听纯音乐 / Lo-fi」
            Match mStyle = Regex.Match(t, @"^(?:请|帮我)?(?:记住)?(?:我)?写代码(?:时|的时候)(?:爱听|喜欢听|默认听)\s*(?<style>.+?)(?:吧)?$");
            if (mStyle.Success)
            {
                string style = mStyle.Groups["style"].Value.Trim();
                if (String.IsNullOrWhiteSpace(style) || style.Length > 32 || Sensitive.IsMatch(style) || AssistantPaths.RestrictedName(style))
                    return Response("memory", "本地记忆", "拒绝保存敏感或无效偏好。");
                return SavePreferenceDirect("写代码音乐偏好", style, "value");
            }

            return null;
        }

        private RouteResult SavePreferenceDirect(string key, string value, string kind)
        {
            try
            {
                using (var gate = new Mutex(false, mutexName))
                {
                    try { if (!gate.WaitOne(700)) return Response("busy", "本地助手", "另一条本地指令正在执行，请稍后重试。"); }
                    catch (AbandonedMutexException) { }
                    try
                    {
                        var map = preferences.Read();
                        string cleanKey = Key(key);
                        map[cleanKey] = new Preference { Kind = kind, Value = value };
                        preferences.Save(map);
                        lastKey = cleanKey;
                        return Response("memory", "本地记忆", "已记住" + cleanKey + " = " + value);
                    }
                    finally { gate.ReleaseMutex(); }
                }
            }
            catch
            {
                return Response("storage", "本地助手", "本地数据损坏、访问受限或操作失败，已保留原文件。");
            }
        }

        internal static bool IsCommand(string text)
        {
            string t = Clean(text);
            return Regex.IsMatch(t, MemoryPrefix) || LocalCombinations.IsCommand(t)
                || ScopedFileSearch.IsCommand(t) || WindowSplit.IsCommand(t);
        }

        internal bool Cancel()
        {
            clearSnapshot = null;
            return groups != null && groups.Cancel();
        }

        private static string Clean(string s)
        {
            return (s ?? "").Trim().TrimEnd('。', '！', '!', '？', '?').Trim();
        }

        private static RouteResult Response(string kind, string title, string reply)
        {
            return new RouteResult { IntentName = "local." + kind, CardTitle = title, ReplyText = reply,
                Channel = reply.StartsWith("拒绝") ? RouteChannel.SecurityBlocked : RouteChannel.LocalFastPath };
        }

        internal RouteResult TryRoute(string text)
        {
            string t = Clean(text);
            if (t.Length == 0) return null;
            if (groups == null) return IsCommand(t) ? Response("unavailable", "本地助手", "未指定助手数据目录。") : null;
            bool inquiry = L2ActionParser.IsInquiry(text);
            if (inquiry && (WindowSplit.IsCommand(t) || (IsCommand(t) && Regex.IsMatch(t,
                @"^(?:把|请记住|帮我记住|记住|忘记|(?:确认)?清空记忆|定位第|(?:新建|创建|修改|重命名|改名|编辑|删除|运行|执行)组合)"))))
                return Response("guide", "操作说明", "这是询问，未执行操作。请明确指定要执行的指令。");
            if (Regex.IsMatch(t, @"^(?:停止|取消)(?:组合|组合指令)$"))
                return Response("combo", "组合指令", Cancel() ? "已停止组合。" : "无正在运行的组合。");
            try
            {
                if (WindowSplit.IsCommand(t) && !LocalCombinations.IsCommand(t) && !Regex.IsMatch(t, MemoryPrefix))
                    return Response("windows", "窗口管理", windows.Route(t));
                if (ScopedFileSearch.IsCommand(t))
                    return Response("files", "文件搜索", Files.Route(t, now(), ProjectPath));
                if (!IsCommand(t) && !groups.Exists && !preferences.Exists) return null;
                // 串行化 CLI 和常驻实例的读改写，防止同时修改导致已忘记的项目被写回。
                using (var gate = new Mutex(false, mutexName))
                {
                    try
                    {
                        if (!gate.WaitOne(700)) return Response("busy", "本地助手", "另一条本地指令正在执行，请稍后重试。");
                    }
                    catch (AbandonedMutexException) { }
                    try
                    {
                        if (Regex.IsMatch(t, MemoryPrefix) || (preferences.Exists && Regex.IsMatch(t, Update) &&
                            preferences.Read().ContainsKey(Key(Regex.Match(t, Update).Groups[1].Value))))
                            return Response("memory", "本地记忆", ManageMemory(t));
                        string result = groups.TryHandle(t, inquiry);
                        if (result != null) return Response("combo", "组合指令", result);
                        if (preferences.Exists && Regex.IsMatch(t, @"^(?:帮我|请)?(?:打开|启动)"))
                        {
                            Preference pref;
                            string key = Key(AppLauncher.CleanVoiceIntentPrefix(t));
                            if (!inquiry && preferences.Read().TryGetValue(key, out pref) && pref.Kind == "app")
                                return Response("alias", "本地应用", groups.OpenAlias(pref.Value));
                        }
                        return null;
                    }
                    finally { gate.ReleaseMutex(); }
                }
            }
            catch
            {
                return Response("storage", "本地助手", "本地数据损坏、访问受限或操作失败，已保留原文件。");
            }
        }

        private string ProjectPath()
        {
            Preference p;
            return preferences.Read().TryGetValue(Project, out p) && p.Kind == "path" ? p.Value : "";
        }

        private static string Key(string text)
        {
            string key = Regex.Replace(text.Trim(), @"^(?:(?:我说的|我的|我常用的|常用的|偏好|应用别名)\s*)+", "").Trim();
            return Regex.IsMatch(key, "^(?:工作项目|项目目录|项目路径|项目文件夹|工作目录)$") ? Project : key;
        }

        private string ManageMemory(string t)
        {
            if (t == "记忆帮助") return MemoryHelp;
            var map = preferences.Read();
            string list = String.Join("\r\n", map.Select(p => p.Key + " = " + p.Value.Value));
            if (t == "清空记忆" && map.Count != 0)
            {
                clearSnapshot = list;
                clearUntil = now().AddSeconds(15);
                return "将清空 " + map.Count + " 条偏好。请在 15 秒内在此处输入“确认清空记忆”。";
            }
            bool clear = t == "确认清空记忆" && clearSnapshot == list && now() <= clearUntil;
            clearSnapshot = null;
            if (t == "确认清空记忆")
            {
                if (!clear) return "确认已失效，请重新输入“清空记忆”。";
                map.Clear();
                preferences.Save(map);
                lastKey = null;
                return "已清空记忆。";
            }
            if (t == "你记住了什么" || t == "查看记忆" || t == "清空记忆")
                return map.Count == 0 ? "尚未保存偏好。" : list;
            if (t.StartsWith("忘记"))
            {
                string remove = Key(t.Substring(2));
                if (remove == "这条偏好" || remove == "这条")
                    remove = lastKey ?? (map.Count == 1 ? map.Keys.First() : "");
                if (!map.Remove(remove)) return "请指定要忘记的偏好名称。";
                preferences.Save(map);
                lastKey = null;
                return "已忘记" + remove + "。";
            }
            Match m = Regex.Match(t, Update);
            if (!m.Success) m = Regex.Match(t, @"^(?:帮我|请)?记住\s*(.{1,32}?)(?:是|为|指的是|指|=|：)\s*(.+)$");
            if (!m.Success) return "拒绝保存未明确的偏好。" + MemoryHelp;
            string key = Key(m.Groups[1].Value), value = m.Groups[2].Value.Trim().Trim('"');
            if (!Regex.IsMatch(key, @"^[\p{L}\p{N} _-]{1,32}$") || Sensitive.IsMatch(key) || (key != Project && Sensitive.IsMatch(t)))
                return "拒绝保存敏感或无效偏好。";
            string kind = "value";
            if (key == Project)
            {
                if (!ScopedFileSearch.ValidRoot(value)) return "请明确指定有效的本地项目目录，例如“把工作目录改成 D:\\项目”。";
                value = Path.GetFullPath(value);
                kind = "path";
            }
            else
            {
                if (!Regex.IsMatch(value, @"^[\p{L}\p{N} ._+#-]{1,64}$")) return "拒绝保存敏感或非偏好材料。";
                Preference previous;
                bool alias = m.Groups[1].Value.Contains("应用别名") ||
                    (map.TryGetValue(key, out previous) && previous.Kind == "app");
                if (alias || key == "编辑器" || key == "浏览器")
                {
                    if (groups.ValidApp(value)) kind = "app";
                    else if (alias) return "拒绝保存未核验的应用别名。";
                }
            }
            map[key] = new Preference { Kind = kind, Value = value };
            preferences.Save(map);
            lastKey = key;
            return "已记住" + key + " = " + value;
        }
    }
}
