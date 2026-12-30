using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace DesktopAssistant
{
    internal sealed class LocalCombination
    {
        public List<LocalStep> Steps { get; set; }
        public long LastStartedUtc { get; set; }
    }

    internal sealed class LocalStep
    {
        public string Kind { get; set; }
        public string First { get; set; }
        public string Second { get; set; }
        public int Value { get; set; }

        public override string ToString()
        {
            switch (Kind)
            {
                case "open": return "打开 " + First;
                case "split": return First + " 左，" + Second + " 右";
                case "volume": return "音量 " + Value + "%";
                case "focus": return "专注 " + Value + " 分钟";
                default: return Kind;
            }
        }
    }

    internal sealed class LocalCombinations
    {
        private const string Help = "示例“新建组合 开始工作：打开 VS Code；打开浏览器；开始专注25分钟”。可用“查看组合”“预览组合 开始工作”“重命名组合 开始工作 为 上班”“编辑组合 上班：音量调到30%；播放音乐”“删除组合 上班”。直接说组合名称执行，说“停止组合”中止。";
        private const string NamePattern = @"^[\p{L}\p{N} _-]{2,32}$";
        private const string Command = @"^(新建|创建|预览|重命名|改名|编辑|修改|删除|运行|执行|取消|停止|查看|列出)?组合(?:指令)?\s*(.*)$";
        private const string Forbidden = @"Lume|freefall|Desktop(?:Dock|Drawer|Island|Hud|Suite|Assistant)|发送|消息|回复|发微信|转账|权限|支付|购买|会员|关机|重启|确认|取消|停止|删除|命令|执行|脚本|自动|(?:^| )cmd(?:\.| |$)|powershell|\.exe|[;&|/\\]";
        private readonly AppLauncher launcher;
        private readonly IIslandControlClient bridge;
        private readonly WindowSplit windows;
        private readonly Action<ProcessStartInfo> starter;
        private readonly PersonalFile<LocalCombination> file;
        private int state; // 0 空闲、1 执行、2 已请求停止

        internal LocalCombinations(string root, AppLauncher apps, IIslandControlClient desktop,
            WindowSplit windowSplit, Action<ProcessStartInfo> customStart)
        {
            file = new PersonalFile<LocalCombination>(root, "combinations");
            launcher = apps;
            bridge = desktop;
            windows = windowSplit;
            starter = customStart;
        }

        internal bool Exists { get { return file.Exists; } }
        internal static bool IsCommand(string text) { return Regex.IsMatch(text, Command); }
        internal bool Cancel() { return Interlocked.CompareExchange(ref state, 2, 1) == 1; }
        private static bool Allowed(string value)
        {
            return !String.IsNullOrWhiteSpace(value) && !AssistantPaths.RestrictedName(value)
                && !Regex.IsMatch(value, Forbidden, RegexOptions.IgnoreCase);
        }

        private static bool NameAllowed(string value)
        {
            return Allowed(value) && Regex.IsMatch(value, NamePattern) &&
                !Regex.IsMatch(value, @"^(?:不要|别|怎么|如何|请问|记住|忘记|组合|查找|搜索|打开|关掉|帮我|请|启动|运行|确认|清空|允许|拒绝|停止|关闭|退出|专注|开始专注|分屏|音量|播放|静音|暂停|继续)");
        }

        internal bool ValidApp(string alias)
        {
            if (launcher == null || !Allowed(alias) || !Regex.IsMatch(alias, @"^[\p{L}\p{N} ._+#\-()（）]{1,64}$")) return false;
            AppLaunchResult r = launcher.LaunchByQuery(alias, true, starter);
            if (!r.Success || r.Entry == null || r.Entry.Path.StartsWith("shell:") || !Allowed(r.Entry.Title)) return false;
            string exact = alias.Replace(" ", "");
            return new[] { r.Entry.Title, AppLauncher.StripSourcePrefix(r.Entry.Key) }.Concat(r.Entry.Aliases)
                .Any(n => String.Equals(n.Replace(" ", ""), exact, StringComparison.OrdinalIgnoreCase));
        }

        internal string OpenAlias(string app)
        {
            return ValidApp(app) ? launcher.LaunchByQuery(app, false, starter).Message : "拒绝启动未核验的应用。";
        }

        internal string TryHandle(string text, bool inquiry)
        {
            Match m = Regex.Match(text, Command);
            if (!m.Success && (!NameAllowed(text) || !file.Exists)) return null;
            if (text == "组合帮助") return Help;
            var map = file.Read();
            string verb = m.Success ? m.Groups[1].Value : "";
            string name = m.Success ? m.Groups[2].Value.Trim() : text;
            LocalCombination item;
            if (verb == "新建" || verb == "创建" || verb == "编辑" || verb == "修改")
            {
                string[] definition = name.Split(new[] { '：', ':', '=' }, 2);
                if (definition.Length != 2) return "拒绝无效定义。" + Help;
                name = definition[0].Trim();
                bool creating = verb == "新建" || verb == "创建";
                if (!NameAllowed(name)) return "拒绝使用保留字、操作指令或敏感名称。";
                if (creating == map.ContainsKey(name)) return creating ? "同名组合已存在，请使用编辑组合。" : "没有这个组合。";
                var steps = Regex.Split(definition[1], @"[；;\r\n]+\s*(?:然后|接着)?|[，,]\s*(?:然后|接着)|[，,、]\s*(?=打开|启动|音量|播放|暂停|静音|开始专注|继续专注|专注|上一首|下一首|分屏)|然后|接着")
                    .Select(s => Parse(s.Trim())).ToList();
                if (!Validate(steps, false)) return "拒绝整组，存在无效、受保护或未验证的步骤。";
                map[name] = new LocalCombination { Steps = steps };
                file.Save(map);
                return "已保存“" + name + "” " + Describe(steps);
            }
            if (verb == "重命名" || verb == "改名")
            {
                string[] names = Regex.Split(name, @"\s*(?:改为|为|改成|=>)\s*");
                if (names.Length != 2 || !map.TryGetValue(names[0], out item)) return "请指定已有组合及新名称。";
                if (!NameAllowed(names[1]) || map.ContainsKey(names[1])) return "拒绝无效或重复名称。";
                map.Remove(names[0]);
                map[names[1]] = item;
                file.Save(map);
                return "已改名为“" + names[1] + "”。";
            }
            if (name == "" || verb == "列出") return map.Count == 0 ? Help : String.Join("、", map.Keys);
            if (!map.TryGetValue(name, out item)) return m.Success ? "未找到这个组合。" + Help : null;
            if (inquiry) return "未执行。组合预览 " + Describe(item.Steps);
            if (verb == "删除")
            {
                map.Remove(name);
                file.Save(map);
                return "已删除组合“" + name + "”。";
            }
            if (verb == "预览" || verb == "查看" || (verb == "" && m.Success)) return Describe(item.Steps);
            if (m.Success && verb != "执行" && verb != "运行") return Help;
            if (!NameAllowed(name) || !Validate(item.Steps, true)) return "拒绝整组，目标不可用、不唯一或步骤无效，未执行。";
            if (DateTime.UtcNow.Ticks - item.LastStartedUtc < TimeSpan.FromSeconds(5).Ticks)
                return "刚执行过此组合，已忽略重复请求。";
            if (Interlocked.CompareExchange(ref state, 1, 0) != 0) return "正在执行组合。";
            var done = new List<LocalStep>();
            try
            {
                item.LastStartedUtc = DateTime.UtcNow.Ticks;
                file.Save(map);
                foreach (LocalStep step in item.Steps)
                {
                    if (Thread.VolatileRead(ref state) != 1) return "已停止。已完成 " + Describe(done);
                    bool ok;
                    try { ok = Execute(step); }
                    catch { ok = false; }
                    if (!ok) return "因“" + step + "”失败已停止。已完成 " + Describe(done);
                    done.Add(step);
                }
                return "已完成 " + Describe(done);
            }
            finally { Interlocked.Exchange(ref state, 0); }
        }

        private static string Describe(List<LocalStep> steps)
        {
            return steps.Count == 0 ? "0 项。" : String.Join(" → ", steps.Select(s => s.ToString()));
        }

        private static LocalStep Parse(string text)
        {
            if (!Allowed(text)) return null;
            string a, b;
            if (WindowSplit.Parse(text, out a, out b)) return new LocalStep { Kind = "split", First = a, Second = b };
            if (text.StartsWith("打开") || text.StartsWith("启动"))
                return new LocalStep { Kind = "open", First = text.Substring(2).Trim() };
            Match m = Regex.Match(text, @"^(?:开始)?专注\s*(\d{1,3})\s*分钟$");
            if (m.Success) return new LocalStep { Kind = "focus", Value = Int32.Parse(m.Groups[1].Value) };
            m = Regex.Match(text, @"^音量(?:调到|设置为|设为)?\s*(\d{1,3})\s*[%％]?$");
            if (m.Success) return new LocalStep { Kind = "volume", Value = Int32.Parse(m.Groups[1].Value) };
            return new LocalStep { Kind = text };
        }

        private bool Validate(List<LocalStep> steps, bool running)
        {
            if (steps == null || steps.Count == 0 || steps.Count > 20) return false;
            foreach (LocalStep step in steps)
            {
                if (step == null) return false;
                switch (step.Kind)
                {
                    case "open": if (!ValidApp(step.First)) return false; break;
                    case "split": if (!WindowSplit.Allowed(step.First) || !WindowSplit.Allowed(step.Second) ||
                        (running && windows.Arrange(step.First, step.Second, true) != null)) return false; break;
                    case "focus": if (bridge == null || step.Value < 1 || step.Value > 180) return false; break;
                    case "volume": if (bridge == null || step.Value < 0 || step.Value > 100) return false; break;
                    case "播放音乐": case "暂停音乐": case "上一首": case "下一首": case "静音":
                    case "暂停专注": case "继续专注": if (bridge == null) return false; break;
                    default: return false;
                }
            }
            return true;
        }

        private bool Execute(LocalStep step)
        {
            switch (step.Kind)
            {
                case "open": return launcher.LaunchByQuery(step.First, false, starter).Success;
                case "split": return windows.Arrange(step.First, step.Second, false) == null;
                case "focus":
                    FocusStateInfo current;
                    if (!bridge.FocusGetState(out current).Ok || current == null) return false;
                    return current.Status == "idle" || current.Status == "finished" ? bridge.FocusStart(step.Value).Ok :
                        current.Status == "running" || current.Status == "paused";
                case "volume": return bridge.AudioSetVolume(step.Value).Ok;
                case "播放音乐": return bridge.MediaPlay().Ok;
                case "暂停音乐": return bridge.MediaPause().Ok;
                case "上一首": return bridge.MediaPrev().Ok;
                case "下一首": return bridge.MediaNext().Ok;
                case "静音": return bridge.AudioSetMute(true).Ok;
                case "暂停专注": return bridge.FocusPause().Ok;
                case "继续专注": return bridge.FocusResume().Ok;
                default: return false;
            }
        }
    }
}
