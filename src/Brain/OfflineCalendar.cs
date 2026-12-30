using System;
using System.Globalization;

namespace DesktopAssistant
{

    /// <summary>
    /// 离线日期、星期、中国农历（ChineseLunisolarCalendar）、法定节假日倒计时与二十四节气计算器（零联网）。
    /// </summary>
    public static class OfflineCalendar
    {
        private static readonly ChineseLunisolarCalendar Lunar = new ChineseLunisolarCalendar();
        private static readonly string[] Stems = new[] { "甲", "乙", "丙", "丁", "戊", "己", "庚", "辛", "壬", "癸" };
        private static readonly string[] Branches = new[] { "子", "丑", "寅", "卯", "辰", "巳", "午", "未", "申", "酉", "戌", "亥" };
        private static readonly string[] Zodiacs = new[] { "鼠", "牛", "虎", "兔", "龙", "蛇", "马", "羊", "猴", "鸡", "狗", "猪" };
        private static readonly string[] LunarMonths = new[] { "正", "二", "三", "四", "五", "六", "七", "八", "九", "十", "冬", "腊" };
        private static readonly string[] LunarDays = new[]
        {
            "初一", "初二", "初三", "初四", "初五", "初六", "初七", "初八", "初九", "初十",
            "十一", "十二", "十三", "十四", "十五", "十六", "十七", "十八", "十九", "二十",
            "廿一", "廿二", "廿三", "廿四", "廿五", "廿六", "廿七", "廿八", "廿九", "三十"
        };

        // 21 世纪 (2000-2099) 二十四节气近似常数 C 值，顺序从 1 月小寒到 12 月冬至
        private static readonly string[] SolarTermNames = new[]
        {
            "小寒", "大寒", "立春", "雨水", "惊蛰", "春分",
            "清明", "谷雨", "立夏", "小满", "芒种", "夏至",
            "小暑", "大暑", "立秋", "处暑", "白露", "秋分",
            "寒露", "霜降", "立冬", "小雪", "大雪", "冬至"
        };

        private static readonly double[] SolarTermC21 = new[]
        {
            5.4055, 20.12, 3.87, 18.73, 5.63, 20.646,
            4.81, 20.1, 5.52, 21.04, 5.678, 21.37,
            7.108, 22.83, 7.5, 23.13, 7.646, 23.042,
            8.318, 23.438, 7.438, 22.36, 7.18, 21.94
        };

        public static string GetWeekdayName(DayOfWeek dow)
        {
            switch (dow)
            {
                case DayOfWeek.Sunday: return "星期日";
                case DayOfWeek.Monday: return "星期一";
                case DayOfWeek.Tuesday: return "星期二";
                case DayOfWeek.Wednesday: return "星期三";
                case DayOfWeek.Thursday: return "星期四";
                case DayOfWeek.Friday: return "星期五";
                case DayOfWeek.Saturday: return "星期六";
                default: return "";
            }
        }

        public static string GetLunarDateText(DateTime date)
        {
            try
            {
                int lunarYear = Lunar.GetYear(date);
                int calMonth = Lunar.GetMonth(date);
                int day = Lunar.GetDayOfMonth(date);
                int leapMonth = Lunar.GetLeapMonth(lunarYear);

                string monthStr;
                if (leapMonth > 0 && calMonth == leapMonth)
                {
                    monthStr = "闰" + LunarMonths[Math.Max(0, Math.Min(11, calMonth - 2))] + "月";
                }
                else if (leapMonth > 0 && calMonth > leapMonth)
                {
                    monthStr = LunarMonths[Math.Max(0, Math.Min(11, calMonth - 2))] + "月";
                }
                else
                {
                    monthStr = LunarMonths[Math.Max(0, Math.Min(11, calMonth - 1))] + "月";
                }

                string dayStr = LunarDays[Math.Max(0, Math.Min(29, day - 1))];
                int stemIdx = (lunarYear - 4) % 10;
                if (stemIdx < 0) stemIdx += 10;
                int branchIdx = (lunarYear - 4) % 12;
                if (branchIdx < 0) branchIdx += 12;
                string ganZhi = Stems[stemIdx] + Branches[branchIdx] + Zodiacs[branchIdx] + "年";
                return ganZhi + monthStr + dayStr;
            }
            catch
            {
                return "";
            }
        }

        public static DateTime GetSolarTermDate(int year, int termIndex)
        {
            int month = (termIndex / 2) + 1;
            int y = year - 2000;
            if (y < 0) y = 0;
            int day = (int)(y * 0.2422 + SolarTermC21[termIndex]) - (y / 4);
            // 特殊闰年微调
            if (termIndex == 0 && year == 2019) day -= 1;
            if (termIndex == 1 && year == 2082) day += 1;
            if (termIndex == 3 && year == 2026) day -= 1;
            if (termIndex == 23 && year == 2021) day -= 1;
            int maxDay = DateTime.DaysInMonth(year, month);
            day = Math.Max(1, Math.Min(maxDay, day));
            return new DateTime(year, month, day);
        }

        public static string GetSolarTermSummary(DateTime today)
        {
            DateTime d = today.Date;
            DateTime bestDate = DateTime.MaxValue;
            string bestName = "";

            for (int yr = d.Year; yr <= d.Year + 1; yr++)
            {
                for (int i = 0; i < 24; i++)
                {
                    DateTime td = GetSolarTermDate(yr, i);
                    if (td == d)
                        return "今天正好是二十四节气中的" + SolarTermNames[i] + "。";
                    if (td > d && td < bestDate)
                    {
                        bestDate = td;
                        bestName = SolarTermNames[i];
                    }
                }
            }

            if (bestDate != DateTime.MaxValue)
            {
                int diff = (bestDate - d).Days;
                return String.Format("下一个节气是{0}（{1}月{2}日），还有{3}天。",
                    bestName, bestDate.Month, bestDate.Day, diff);
            }
            return "";
        }

        public static DateTime? GetNextHolidayDate(DateTime today, string holidayName, out string canonicalName)
        {
            canonicalName = "";
            DateTime d = today.Date;
            string q = (holidayName ?? "").Trim();

            if (q.Contains("春节") || q.Contains("过年") || q.Contains("大年初一"))
            {
                canonicalName = "春节";
                return NextLunarHoliday(d, 1, 1);
            }
            if (q.Contains("除夕") || q.Contains("大年三十"))
            {
                canonicalName = "除夕";
                DateTime? sf = NextLunarHoliday(d.AddDays(1), 1, 1);
                return sf.HasValue ? (DateTime?)sf.Value.AddDays(-1) : null;
            }
            if (q.Contains("元宵"))
            {
                canonicalName = "元宵节";
                return NextLunarHoliday(d, 1, 15);
            }
            if (q.Contains("端午"))
            {
                canonicalName = "端午节";
                return NextLunarHoliday(d, 5, 5);
            }
            if (q.Contains("七夕"))
            {
                canonicalName = "七夕节";
                return NextLunarHoliday(d, 7, 7);
            }
            if (q.Contains("中秋"))
            {
                canonicalName = "中秋节";
                return NextLunarHoliday(d, 8, 15);
            }
            if (q.Contains("重阳"))
            {
                canonicalName = "重阳节";
                return NextLunarHoliday(d, 9, 9);
            }
            if (q.Contains("元旦") || q.Contains("新年"))
            {
                canonicalName = "元旦";
                return NextGregorianHoliday(d, 1, 1);
            }
            if (q.Contains("清明"))
            {
                canonicalName = "清明节";
                DateTime qm = GetSolarTermDate(d.Year, 6);
                return qm >= d ? (DateTime?)qm : (DateTime?)GetSolarTermDate(d.Year + 1, 6);
            }
            if (q.Contains("劳动") || q.Contains("五一"))
            {
                canonicalName = "劳动节";
                return NextGregorianHoliday(d, 5, 1);
            }
            if (q.Contains("国庆") || q.Contains("十一"))
            {
                canonicalName = "国庆节";
                return NextGregorianHoliday(d, 10, 1);
            }
            if (q.Contains("圣诞"))
            {
                canonicalName = "圣诞节";
                return NextGregorianHoliday(d, 12, 25);
            }
            return null;
        }

        public static string GetNextUpcomingHolidaySummary(DateTime today)
        {
            string[] majors = new[] { "元旦", "春节", "清明", "劳动节", "端午", "中秋", "国庆" };
            DateTime bestDate = DateTime.MaxValue;
            string bestName = "";

            for (int i = 0; i < majors.Length; i++)
            {
                string canon;
                DateTime? dt = GetNextHolidayDate(today, majors[i], out canon);
                if (dt.HasValue && dt.Value < bestDate)
                {
                    bestDate = dt.Value;
                    bestName = canon;
                }
            }

            if (bestDate == DateTime.MaxValue) return "";
            int days = (bestDate - today.Date).Days;
            if (days == 0) return "今天就是" + bestName + "。";
            return String.Format("最近的节日是{0}（{1}月{2}日），还有{3}天。",
                bestName, bestDate.Month, bestDate.Day, days);
        }

        public static string GetHolidayTomorrow(DateTime today)
        {
            DateTime tomorrow = today.Date.AddDays(1);
            string[] majors = new[] { "元旦", "除夕", "春节", "元宵", "清明", "劳动节", "端午", "中秋", "国庆" };
            for (int i = 0; i < majors.Length; i++)
            {
                string canon;
                DateTime? dt = GetNextHolidayDate(tomorrow, majors[i], out canon);
                if (dt.HasValue && dt.Value.Date == tomorrow)
                    return canon;
            }
            return "";
        }

        public static string GetCalendarSummary(DateTime nowLocal)
        {
            string week = GetWeekdayName(nowLocal.DayOfWeek);
            string lunar = GetLunarDateText(nowLocal.Date);
            return String.Format("今天是{0}年{1}月{2}日，{3}，农历{4}。",
                nowLocal.Year, nowLocal.Month, nowLocal.Day, week, lunar);
        }

        private static DateTime NextGregorianHoliday(DateTime today, int month, int day)
        {
            DateTime candidate = new DateTime(today.Year, month, day);
            if (candidate < today)
                candidate = new DateTime(today.Year + 1, month, day);
            return candidate;
        }

        private static DateTime? NextLunarHoliday(DateTime today, int lunarMonth, int lunarDay)
        {
            try
            {
                int curLunarYear = Lunar.GetYear(today);
                for (int y = curLunarYear; y <= curLunarYear + 2; y++)
                {
                    int leap = Lunar.GetLeapMonth(y);
                    int calMonth = (leap > 0 && lunarMonth >= leap) ? (lunarMonth + 1) : lunarMonth;
                    int maxDay = Lunar.GetDaysInMonth(y, calMonth);
                    int day = Math.Min(lunarDay, maxDay);
                    DateTime dt = Lunar.ToDateTime(y, calMonth, day, 0, 0, 0, 0);
                    if (dt.Date >= today.Date)
                        return dt.Date;
                }
            }
            catch
            {
            }
            return null;
        }
    }
}
