using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace DesktopAssistant
{
    internal sealed class DailyBriefing
    {
        private readonly SettingsStore store;
        private readonly AssistantSettings settings;
        private readonly ReminderScheduler scheduler;
        private readonly WeatherMcpClient weather;
        private readonly LumeDataReader lume;
        private readonly string stamp;

        internal DailyBriefing(SettingsStore store, AssistantSettings settings, ReminderScheduler scheduler,
            WeatherMcpClient weather, LumeDataReader lume)
        {
            this.store = store;
            this.settings = settings;
            this.scheduler = scheduler;
            this.weather = weather;
            this.lume = lume;
            if (store != null) stamp = Path.Combine(store.DataDirectory, "briefing-day.txt");
        }

        private List<ReminderItem> Items()
        {
            return scheduler == null ? new List<ReminderItem>() : scheduler.Store.ListItems(false);
        }

        internal static bool ParseTime(string value, out TimeSpan at)
        {
            return TimeSpan.TryParseExact(value, @"hh\:mm", CultureInfo.InvariantCulture, out at) && at.TotalHours < 24;
        }

        internal bool Due(DateTime now, DisturbanceState state, bool busy)
        {
            TimeSpan at;
            if (busy || stamp == null || state == null || state.IsLocked || state.IsFullscreenBusy ||
                state.IsFocusRunning || !ParseTime(settings.BriefingTime, out at) || now.TimeOfDay < at) return false;
            if (File.Exists(stamp) && String.CompareOrdinal(File.ReadAllText(stamp), now.ToString("yyyyMMdd")) >= 0)
                return false;
            foreach (var item in Items())
            {
                DateTime due;
                if (item.Kind == "meeting" && ReminderScheduler.TryParseLocalTime(item.DueAtLocal, out due)
                    && (due - now).TotalMinutes <= 15 && (now - due).TotalMinutes <= 60) return false;
            }
            return true;
        }

        internal void MarkPresented(DateTime now)
        {
            SettingsStore.WriteAllTextAtomic(stamp, now.ToString("yyyyMMdd"));
        }

        internal string Tasks(DateTime now, LumeSnapshot snapshot, bool todayOnly, bool lumeOnly)
        {
            var parts = new List<string>();
            if (!lumeOnly)
            {
                try
                {
                    var local = new List<string>();
                    foreach (var item in Items())
                    {
                        DateTime due;
                        bool dated = ReminderScheduler.TryParseLocalTime(item.DueAtLocal, out due);
                        if (todayOnly && (item.Kind == "meeting" || (dated && due.Date != now.Date))) continue;
                        local.Add((dated ? due.ToString("MM-dd HH:mm ") : "未定日期 ") + item.Title);
                    }
                    parts.Add("贾维斯待办 · " + (local.Count == 0 ? "无未完成项" : String.Join("、", local)));
                }
                catch { parts.Add("贾维斯待办读取失败"); }
            }
            string[] pending = snapshot.Pending.Where(t => !todayOnly || !t.DueLocal.HasValue || t.DueLocal.Value.Date == now.Date)
                .Select(t => (String.IsNullOrEmpty(t.DueText) ? "未定日期" : t.DueText) + " " + t.Title).ToArray();
            string status = snapshot.TodoStatus;
            parts.Add("Lume 待办 · " + (pending.Length == 0 && status.Length == 0 ? "今日无未完成项" :
                String.Join("、", pending) + (status.Length == 0 ? "" : " " + status)));
            return String.Join(Environment.NewLine, parts);
        }

        internal string Build(DateTime now, bool offline)
        {
            string forecast = "天气暂不可用";
            try
            {
                if (weather != null)
                {
                    var w = weather.QueryWeather(settings, offline || store == null ? "" : store.ResolveAmapApiKey(),
                        "", "today", false, offline);
                    if (w.Success) forecast = w.SpokenSummary + (w.OfflineFallback || w.FromCache ?
                        "（缓存 " + w.UpdatedAtLocal + "）" : "");
                }
            }
            catch { }
            string meeting = "暂无即将开始的会议";
            try
            {
                DateTime nearest = DateTime.MaxValue;
                foreach (var item in Items())
                {
                    DateTime due;
                    if (item.Kind == "meeting" && ReminderScheduler.TryParseLocalTime(item.DueAtLocal, out due) &&
                        due >= now && due < nearest)
                    {
                        nearest = due;
                        meeting = "最近会议 · " + due.ToString("MM-dd HH:mm ") + item.Title;
                    }
                }
            }
            catch { meeting = "会议读取失败"; }
            var snapshot = lume.ReadSnapshot(now);
            return String.Join(Environment.NewLine, new[] { now.ToString("MM-dd ") + OfflineCalendar.GetWeekdayName(now.DayOfWeek),
                forecast, meeting, Tasks(now, snapshot, true, false), lume.BuildCountdownSummary(snapshot) });
        }
    }
}
