using System;
using System.Text.RegularExpressions;

namespace DesktopAssistant
{

    /// <summary>
    /// 中文与阿拉伯数字及口语时长解析器（支持“半小时”“一小时二十分钟”“五十”“180”等）。
    /// </summary>
    public static class ChineseNumeralParser
    {
        private static readonly Regex ArabicRegex = new Regex(@"\d+", RegexOptions.Compiled);
        private static readonly Regex ChineseNumRegex = new Regex(@"[零〇一二两三四五六七八九十百]+", RegexOptions.Compiled);

        public static bool TryParseInt(string text, out int value)
        {
            value = 0;
            if (String.IsNullOrWhiteSpace(text)) return false;

            Match m = ArabicRegex.Match(text);
            if (m.Success && Int32.TryParse(m.Value, out value))
                return true;

            Match cm = ChineseNumRegex.Match(text);
            if (cm.Success)
                return TryParseChineseNumeralToken(cm.Value, out value);

            return false;
        }

        public static bool TryParseMinutes(string text, out int minutes)
        {
            minutes = 0;
            if (String.IsNullOrWhiteSpace(text)) return false;
            string s = text.Trim();

            // 一个半小时 / 1个半小时 / 两个半小时
            Match halfHourPlus = Regex.Match(s, @"([一二两三\d]+)\s*个?半\s*(?:小时|钟头)");
            if (halfHourPlus.Success)
            {
                int h;
                if (TryParseInt(halfHourPlus.Groups[1].Value, out h))
                {
                    minutes = h * 60 + 30;
                    return true;
                }
            }

            // 纯“半小时 / 半个小时”
            if (s.Contains("半小时") || s.Contains("半个小时") || s.Contains("半钟头"))
            {
                minutes = 30;
                return true;
            }

            // X 小时 Y 分钟
            Match hm = Regex.Match(s, @"([零〇一二两三四五六七八九十百\d]+)\s*个?(?:小时|钟头)(?:零|又)?([零〇一二两三四五六七八九十百\d]+)?\s*(?:分钟|分)?");
            if (hm.Success)
            {
                int h;
                if (TryParseInt(hm.Groups[1].Value, out h))
                {
                    int extraMin = 0;
                    if (hm.Groups[2].Success && !String.IsNullOrWhiteSpace(hm.Groups[2].Value))
                    {
                        TryParseInt(hm.Groups[2].Value, out extraMin);
                    }
                    minutes = h * 60 + extraMin;
                    return true;
                }
            }

            // X 分钟 / X 分
            Match mm = Regex.Match(s, @"([零〇一二两三四五六七八九十百\d]+)\s*(?:分钟|分)");
            if (mm.Success)
            {
                int m;
                if (TryParseInt(mm.Groups[1].Value, out m))
                {
                    minutes = m;
                    return true;
                }
            }

            return false;
        }

        private static bool TryParseChineseNumeralToken(string token, out int value)
        {
            value = 0;
            if (String.IsNullOrEmpty(token)) return false;
            int total = 0;
            int current = 0;
            bool seenAny = false;

            for (int i = 0; i < token.Length; i++)
            {
                char ch = token[i];
                int digit = DigitVal(ch);
                if (digit >= 0)
                {
                    current = digit;
                    seenAny = true;
                }
                else if (ch == '十')
                {
                    total += (current == 0 ? 1 : current) * 10;
                    current = 0;
                    seenAny = true;
                }
                else if (ch == '百')
                {
                    total += (current == 0 ? 1 : current) * 100;
                    current = 0;
                    seenAny = true;
                }
            }
            if (!seenAny) return false;
            value = total + current;
            return true;
        }

        private static int DigitVal(char ch)
        {
            switch (ch)
            {
                case '零': case '〇': return 0;
                case '一': return 1;
                case '二': case '两': return 2;
                case '三': return 3;
                case '四': return 4;
                case '五': return 5;
                case '六': return 6;
                case '七': return 7;
                case '八': return 8;
                case '九': return 9;
                default: return -1;
            }
        }
    }
}
