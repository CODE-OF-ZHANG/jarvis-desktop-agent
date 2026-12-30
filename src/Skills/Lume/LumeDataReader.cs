using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace DesktopAssistant
{
    public sealed class LumeCountdownInfo
    {
        public bool Enabled { get; set; }
        public string Title { get; set; }
        public DateTime? TargetDate { get; set; }
        public int DaysRemaining { get; set; }
        public bool CountUp { get; set; }
        public bool Yearly { get; set; }
        public string Preset { get; set; }

        public LumeCountdownInfo()
        {
            Title = "";
            Preset = "";
        }
    }

    public sealed class LumeTodoInfo
    {
        public string Title { get; set; }
        public bool Completed { get; set; }
        public DateTime? DueLocal { get; set; }
        public string DueText { get; set; }

        public LumeTodoInfo()
        {
            Title = "";
            DueText = "";
        }
    }

    public sealed class LumeSnapshot
    {
        public bool Available { get; set; }
        public string DataDirectory { get; set; }
        public string UiTheme { get; set; }
        public bool DockEnabled { get; set; }
        public List<string> DockPinned { get; set; }
        public bool DynamicIslandEnabled { get; set; }
        public string DynamicIslandMaterial { get; set; }
        public string DynamicIslandLeftWidget { get; set; }
        public string DynamicIslandRightWidget { get; set; }
        public bool ClockEnabled { get; set; }
        public string ClockStyle { get; set; }
        public List<string> ClockAvailableStyles { get; set; }
        public bool CalendarEnabled { get; set; }
        public string CalendarTheme { get; set; }
        public bool AlmanacEnabled { get; set; }
        public bool MusicWidgetEnabled { get; set; }
        public LumeCountdownInfo Countdown { get; set; }
        public List<LumeTodoInfo> Todos { get; set; }

        public string TodoStatus = "数据目录不可用";
        public readonly Dictionary<string, bool?> Components = new Dictionary<string, bool?>();
        public readonly List<Rectangle> WidgetBounds = new List<Rectangle>();
        public bool? NotificationArea;
        public bool MenuBarEnabled { get; set; }
        public bool? MenuBarNotificationArea { get; set; }
        public string DockPosition { get; set; }
        public string MenuBarPosition { get; set; }
        public string IslandBaseMaterial;
        public List<LumeTodoInfo> Pending { get { return Todos.FindAll(t => !t.Completed); } }

        public LumeSnapshot()
        {
            DataDirectory = "";
            UiTheme = "";
            DockPinned = new List<string>();
            DynamicIslandMaterial = "";
            DynamicIslandLeftWidget = "";
            DynamicIslandRightWidget = "";
            ClockStyle = "";
            ClockAvailableStyles = new List<string>();
            CalendarTheme = "";
            DockPosition = "";
            MenuBarPosition = "";
            Todos = new List<LumeTodoInfo>();
        }
    }

    /// <summary>
    /// Lume v1.2.0 (LumeRemake) 明文 JSON 严格只读桥接：
    /// - 自动通过 %LOCALAPPDATA%\LumeRemake\data-location-v1.json 定位 active 数据目录；
    /// - 仅只读解析明文配置与组件数据（倒数日、待办、时钟/日历/黄历/音乐/Dock/灵动岛），
    ///   绝不修改任何 Lume 文件，绝不触碰加密文件（dynamic-island.json.tools / account-storage.json）。
    /// </summary>
    public sealed class LumeDataReader
    {
        private static readonly DateTime UnixEpochDate = new DateTime(1970, 1, 1);

        private readonly string explicitDataDir;
        private readonly string locationConfigPath;
        private readonly JavaScriptSerializer serializer;

        public LumeDataReader()
            : this(null, DefaultLocationConfigPath())
        {
        }

        public LumeDataReader(string explicitDataDir)
            : this(explicitDataDir, null)
        {
        }

        internal LumeDataReader(string explicitDataDir, string locationConfigPath)
        {
            this.explicitDataDir = explicitDataDir;
            this.locationConfigPath = locationConfigPath;
            this.serializer = new JavaScriptSerializer();
            this.serializer.MaxJsonLength = 4 * 1024 * 1024;
        }

        public static string DefaultLocationConfigPath()
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LumeRemake",
                "data-location-v1.json");
        }

        public string ResolveActiveDataDirectory()
        {
            if (explicitDataDir != null)
                return Directory.Exists(explicitDataDir) ? explicitDataDir : "";

            if (!String.IsNullOrWhiteSpace(locationConfigPath) && File.Exists(locationConfigPath))
            {
                Dictionary<string, object> obj = TryReadJsonObject(locationConfigPath);
                string active = GetStr(obj, "active");
                if (!String.IsNullOrWhiteSpace(active) && Path.IsPathRooted(active) &&
                    !active.StartsWith(@"\\") && Directory.Exists(active))
                    return active;
            }
            return "";
        }

        public LumeSnapshot ReadSnapshot(DateTime todayLocal, bool includeTodos = true)
        {
            LumeSnapshot snap = new LumeSnapshot();
            string dir = ResolveActiveDataDirectory();
            if (String.IsNullOrEmpty(dir))
            {
                snap.Available = false;
                return snap;
            }

            snap.Available = true;
            snap.DataDirectory = dir;

            // 1. application-settings.json
            Dictionary<string, object> appCfg = TryReadJsonObject(Path.Combine(dir, "application-settings.json"));
            snap.UiTheme = GetStr(appCfg, "uiTheme");

            // 2. dock.json & menu-bar.json（严格只读方位与通知区开关）
            Dictionary<string, object> dockCfg = TryReadJsonObject(Path.Combine(dir, "dock.json"));
            snap.DockEnabled = Component(snap, "Dock", dockCfg);
            if (dockCfg != null)
            {
                snap.NotificationArea = !dockCfg.ContainsKey("showNotificationArea") || GetBool(dockCfg, "showNotificationArea");
                snap.DockPosition = FirstNonEmpty(dockCfg, "position", "edge", "placement", "dockPosition", "location");
            }
            Dictionary<string, object> menuBarPrefs = GetObj(TryReadJsonObject(Path.Combine(dir, "menu-bar.json")), "preferences");
            snap.MenuBarEnabled = Component(snap, "菜单栏", menuBarPrefs);
            if (menuBarPrefs != null)
            {
                snap.MenuBarPosition = FirstNonEmpty(menuBarPrefs, "position", "edge", "placement", "location");
                if (menuBarPrefs.ContainsKey("showNotificationArea"))
                    snap.MenuBarNotificationArea = GetBool(menuBarPrefs, "showNotificationArea");
                else if (menuBarPrefs.ContainsKey("showSystemTray"))
                    snap.MenuBarNotificationArea = GetBool(menuBarPrefs, "showSystemTray");
                else if (menuBarPrefs.ContainsKey("showTray"))
                    snap.MenuBarNotificationArea = GetBool(menuBarPrefs, "showTray");
            }
            ReadStringList(dockCfg, "pinned", snap.DockPinned);

            // 3. dynamic-island.json & dynamic-island-display.json
            Dictionary<string, object> islandCfg = TryReadJsonObject(Path.Combine(dir, "dynamic-island.json"));
            Dictionary<string, object> islandDisp = TryReadJsonObject(Path.Combine(dir, "dynamic-island-display.json"));
            snap.DynamicIslandEnabled = Component(snap, "灵动岛", islandCfg);
            snap.IslandBaseMaterial = GetStr(islandCfg, "material");
            snap.DynamicIslandMaterial = GetStr(islandDisp, "material");
            if (String.IsNullOrEmpty(snap.DynamicIslandMaterial))
                snap.DynamicIslandMaterial = GetStr(islandCfg, "material");
            snap.DynamicIslandLeftWidget = GetStr(islandDisp, "leftWidget");
            snap.DynamicIslandRightWidget = GetStr(islandDisp, "rightWidget");

            // 4. desktop-clock.json
            Dictionary<string, object> clockRoot = TryReadJsonObject(Path.Combine(dir, "desktop-clock.json"));
            Dictionary<string, object> clockObj = GetObj(clockRoot, "clock");
            snap.ClockEnabled = Component(snap, "时钟", clockObj);
            if (clockObj != null)
            {
                snap.ClockStyle = GetStr(clockObj, "style");
                Dictionary<string, object> profiles = GetObj(clockObj, "profiles");
                if (profiles != null)
                {
                    foreach (string k in profiles.Keys)
                    {
                        if (!String.IsNullOrWhiteSpace(k)) snap.ClockAvailableStyles.Add(k);
                    }
                }
            }

            // 5. Widgets/*
            string widgetsDir = Path.Combine(dir, "Widgets");
            Dictionary<string, object> calCfg = TryReadJsonObject(Path.Combine(widgetsDir, "calendar-preferences.json"));
            snap.CalendarEnabled = Component(snap, "日历", calCfg);
            snap.CalendarTheme = GetStr(calCfg, "theme");

            Dictionary<string, object> almanacCfg = TryReadJsonObject(Path.Combine(widgetsDir, "almanac-preferences.json"));
            if (snap.CalendarEnabled) AddBounds(snap, GetObj(GetObj(calCfg, "profiles"), snap.CalendarTheme));
            snap.AlmanacEnabled = Component(snap, "黄历", almanacCfg);
            Component(snap, "性能", TryReadJsonObject(Path.Combine(widgetsDir, "performance-preferences.json")));
            Component(snap, "天气", GetObj(TryReadJsonObject(Path.Combine(widgetsDir, "weather-preferences.json")), "window"));
            Component(snap, "频谱", GetObj(TryReadJsonObject(Path.Combine(widgetsDir, "spectrum-preferences.json")), "window"));

            Dictionary<string, object> cdPref = TryReadJsonObject(Path.Combine(widgetsDir, "countdown-preferences.json"));
            Dictionary<string, object> cdEvent = TryReadJsonObject(Path.Combine(widgetsDir, "countdown-preferences.json.event"));
            Component(snap, "倒数日", cdPref);
            if (cdPref != null || cdEvent != null)
            {
                LumeCountdownInfo cd = new LumeCountdownInfo
                {
                    Enabled = GetBool(cdPref, "enabled"),
                    Title = GetStr(cdEvent, "title"),
                    CountUp = GetBool(cdEvent, "countUp"),
                    Yearly = GetBool(cdEvent, "yearly"),
                    Preset = GetStr(cdEvent, "preset")
                };
                DateTime today = todayLocal.Date;
                string holiday;
                if (Presets.TryGetValue(cd.Preset, out holiday))
                {
                    string canonical;
                    cd.TargetDate = OfflineCalendar.GetNextHolidayDate(today, holiday, out canonical);
                    cd.Title = holiday;
                    cd.CountUp = false;
                }
                else if (cd.Preset == "custom")
                {
                    int epochDays = GetInt(cdEvent, "date", -1);
                    if (epochDays >= 1 && epochDays <= 2932896)
                    {
                        DateTime original = UnixEpochDate.AddDays(epochDays);
                        DateTime target = original;
                        if (cd.Yearly && !cd.CountUp)
                        {
                            target = original.AddYears(today.Year - original.Year);
                            if (target < today && today.Year < 9999)
                                target = original.AddYears(today.Year + 1 - original.Year);
                        }
                        cd.TargetDate = target;
                        if (String.IsNullOrWhiteSpace(cd.Title)) cd.Title = "自定义事件";
                    }
                }
                if (cd.TargetDate.HasValue) cd.DaysRemaining = (cd.TargetDate.Value - today).Days;
                snap.Countdown = cd;
            }

            if (includeTodos) ReadTodosDirectory(Path.Combine(widgetsDir, "todo-data", "local"), snap);
            return snap;
        }

        public List<LumeTodoInfo> ListTodos(bool includeCompleted)
        {
            LumeSnapshot snap = ReadSnapshot(DateTime.Now);
            List<LumeTodoInfo> result = new List<LumeTodoInfo>();
            for (int i = 0; i < snap.Todos.Count; i++)
            {
                if (includeCompleted || !snap.Todos[i].Completed)
                    result.Add(snap.Todos[i]);
            }
            return result;
        }

        private static readonly Dictionary<string, string> Presets = new Dictionary<string, string> {
            { "newYear", "元旦" }, { "springFestival", "春节" }, { "labourDay", "劳动节" },
            { "dragonBoat", "端午节" }, { "midAutumn", "中秋节" }, { "nationalDay", "国庆节" }, { "christmas", "圣诞节" }
        };

        private static bool Component(LumeSnapshot s, string name, Dictionary<string, object> cfg)
        {
            bool enabled;
            if (!Boolean.TryParse(GetStr(cfg, "enabled"), out enabled))
            {
                s.Components[name] = null;
                return false;
            }
            s.Components[name] = enabled;
            if (enabled) AddBounds(s, cfg);
            return enabled;
        }

        private static void AddBounds(LumeSnapshot s, Dictionary<string, object> cfg)
        {
            if (!GetBool(cfg, "placed") && !GetBool(cfg, "hasPosition")) return;
            int w = GetInt(cfg, "width", 0), h = GetInt(cfg, "height", 0);
            if (w > 0 && h > 0) s.WidgetBounds.Add(new Rectangle(GetInt(cfg, "x", 0), GetInt(cfg, "y", 0), w, h));
        }

        public string BuildCountdownSummary(DateTime todayLocal) { return BuildCountdownSummary(ReadSnapshot(todayLocal)); }
        public string BuildCountdownSummary(LumeSnapshot snap)
        {
            if (!snap.Available) return "Lume 本地数据目录不可用。";
            LumeCountdownInfo cd = snap.Countdown;
            if (cd == null || !cd.TargetDate.HasValue) return "Lume 倒数日事件未知，预设或日期不可用。";
            DateTime target = cd.TargetDate.Value;
            if (cd.DaysRemaining == 0) return "今天是" + cd.Title + "。";
            if (Presets.ContainsKey(cd.Preset)) return "距 " + target.Year + " 年" + cd.Title + "还有 " + cd.DaysRemaining + " 天。";
            return "「" + cd.Title + "」（" + target.ToString("yyyy年M月d日") + "）" +
                (cd.DaysRemaining > 0 ? "还有 " + cd.DaysRemaining : "已过去 " + -cd.DaysRemaining) + " 天。";
        }

        public string BuildStatusSummary(DateTime todayLocal) { return BuildStatusSummary(ReadSnapshot(todayLocal)); }
        public string BuildStatusSummary(LumeSnapshot snap)
        {
            if (!snap.Available) return "Lume 本地数据目录不可用。";
            var sb = new StringBuilder("主题 " + Display(snap.UiTheme));
            foreach (bool? state in new bool?[] { true, false, null })
            {
                var names = snap.Components.Where(x => x.Value == state).Select(x => x.Key).ToArray();
                if (names.Length != 0)
                    sb.Append(state == true ? "。已开启 " : state == false ? "。已关闭 " : "。未知 ").Append(String.Join("、", names));
            }
            sb.Append("。时钟 ").Append(Display(snap.ClockStyle)).Append("，日历 ").Append(Display(snap.CalendarTheme));
            if (snap.DynamicIslandEnabled) sb.Append("。灵动岛左 / 右 ").Append(Display(snap.DynamicIslandLeftWidget))
                .Append(" / ").Append(Display(snap.DynamicIslandRightWidget)).Append("，材质（基础 / 显示）")
                .Append(Display(snap.IslandBaseMaterial)).Append(" / ").Append(Display(snap.DynamicIslandMaterial));
            if (snap.DockEnabled && snap.NotificationArea.HasValue) sb.Append("。Dock 通知区配置")
                .Append(snap.NotificationArea.Value ? "开启" : "关闭").Append("，固定 ").Append(snap.DockPinned.Count).Append(" 项");
            return sb.Append("。").ToString();
        }

        private static string Display(string text) { return String.IsNullOrWhiteSpace(text) ? "未知" : text; }

        private void ReadTodosDirectory(string folder, LumeSnapshot snap)
        {
            snap.TodoStatus = "本地待办目录不可用";
            if (!Directory.Exists(folder)) return;
            try
            {
                if (AssistantPaths.IsLinked(folder)) return;
                bool bad = false, truncated = false, valid = false;
                int files = 0;
                var found = new Dictionary<string, LumeTodoInfo>(StringComparer.Ordinal);
                var deleted = new HashSet<string>(StringComparer.Ordinal);
                foreach (string file in Directory.EnumerateFiles(folder, "*.json", SearchOption.TopDirectoryOnly))
                {
                    if (++files > 20) { truncated = true; break; }
                    if (new FileInfo(file).Length > 512 * 1024) { truncated = true; continue; }
                    var root = TryReadJsonObject(file);
                    if (root == null) { bad = true; continue; }
                    bool v1 = root.ContainsKey("version");
                    object rows;
                    if ((v1 && GetInt(root, "version", 0) != 1) ||
                        !root.TryGetValue(v1 ? "tasks" : "items", out rows) || !(rows is IList))
                    { bad = true; continue; }
                    valid = true;
                    foreach (object row in (IList)rows)
                    {
                        var task = row as Dictionary<string, object>;
                        string id = GetStr(task, "id"), title = GetStr(task, "title").Trim();
                        if (v1 && String.IsNullOrWhiteSpace(id)) { bad = true; continue; }
                        if (!v1) id = "legacy:" + title;
                        if (!String.IsNullOrWhiteSpace(GetStr(task, "deletedAt")))
                        { deleted.Add(id); found.Remove(id); continue; }
                        if (deleted.Contains(id)) continue;
                        if (String.IsNullOrWhiteSpace(title) || (!v1 && !task.ContainsKey("completed")))
                        { bad = true; continue; }
                        var t = new LumeTodoInfo { Title = title, Completed = v1 ?
                            GetStr(task, "status") == "completed" : GetBool(task, "completed") };
                        long ms;
                        if (Int64.TryParse(GetStr(task, "dueAt"), out ms) && ms >= -62135596800000L && ms <= 253402300799999L)
                        {
                            t.DueLocal = DateTime.SpecifyKind(UnixEpochDate, DateTimeKind.Utc).AddMilliseconds(ms).ToLocalTime();
                            t.DueText = t.DueLocal.Value.ToString("yyyy-MM-dd HH:mm");
                        }
                        else if (!v1) t.DueText = FirstNonEmpty(task, "dueDate", "due", "deadline");
                        if (found.Count >= 100 && !found.ContainsKey(id)) { truncated = true; continue; }
                        if (!found.ContainsKey(id) || t.Completed) found[id] = t;
                    }
                }
                snap.Todos.AddRange(found.Values);
                snap.TodoStatus = truncated ? "本地数据已截断" : bad ? "部分数据读取失败或格式未知" :
                    !valid ? "本地目录为空，未验证存储格式" : snap.Pending.Count == 0 ? "无未完成项" : "";
            }
            catch { snap.TodoStatus = "本地数据读取失败"; }
        }

        private Dictionary<string, object> TryReadJsonObject(string path)
        {
            if (String.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
            try
            {
                if (AssistantPaths.IsLinked(path)) return null;
                FileInfo fi = new FileInfo(path);
                if (fi.Length == 0 || fi.Length > 1024 * 1024) return null;
                string raw = File.ReadAllText(path, Encoding.UTF8);
                return serializer.Deserialize<Dictionary<string, object>>(raw);
            }
            catch
            {
                return null;
            }
        }

        private static Dictionary<string, object> GetObj(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v))
                return v as Dictionary<string, object>;
            return null;
        }

        private static string GetStr(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null)
                return Convert.ToString(v, CultureInfo.InvariantCulture) ?? "";
            return "";
        }

        private static string FirstNonEmpty(Dictionary<string, object> d, params string[] keys)
        {
            for (int i = 0; i < keys.Length; i++)
            {
                string val = GetStr(d, keys[i]);
                if (!String.IsNullOrWhiteSpace(val)) return val;
            }
            return "";
        }

        private static bool GetBool(Dictionary<string, object> d, string key)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return false;
            if (v is bool) return (bool)v;
            bool b;
            return Boolean.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), out b) && b;
        }

        private static int GetInt(Dictionary<string, object> d, string key, int fallback)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return fallback;
            if (v is int) return (int)v;
            int n;
            return Int32.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), out n) ? n : fallback;
        }

        private static void ReadStringList(Dictionary<string, object> d, string key, List<string> target)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return;
            IEnumerable seq = v as IEnumerable;
            if (seq == null || v is string) return;
            foreach (object item in seq)
            {
                if (item != null)
                {
                    string s = Convert.ToString(item, CultureInfo.InvariantCulture);
                    if (!String.IsNullOrWhiteSpace(s)) target.Add(s.Trim());
                }
            }
        }
    }
}
