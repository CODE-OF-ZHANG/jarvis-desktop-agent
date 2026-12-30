using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace DesktopAssistant
{
    /// <summary>
    /// 动态语音情绪与声线配置（供 MiniMax speech-2.8-hd T2A v2 使用，离线自动退化为本地纯文字）。
    /// </summary>
    public sealed class VoiceEmotionProfile
    {
        public string Emotion { get; set; }      // calm | gentle | happy | serious
        public double SpeedDelta { get; set; }   // 叠加在 settings.VoiceSpeed 上
        public double VolMultiplier { get; set; } // 乘在 settings.VoiceVol 上
        public int PitchDelta { get; set; }      // 叠加在 settings.VoicePitch 上
        public bool IsLateNight { get; set; }

        public VoiceEmotionProfile()
        {
            Emotion = "calm";
            SpeedDelta = 0.0;
            VolMultiplier = 1.0;
            PitchDelta = 0;
            IsLateNight = false;
        }
    }

    public static class DynamicToneResolver
    {
        private static readonly Regex EmotionTagRegex = new Regex(
            @"^\s*\[(?:emotion|tone)\s*[:：=]\s*(?<emo>[a-zA-Z_-]+)\s*\]\s*",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex InlineEmotionTagRegex = new Regex(
            @"\s*\[(?:emotion|tone)\s*[:：=]\s*(?<emo>[a-zA-Z_-]+)\s*\]\s*",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex ComfortUserRegex = new Regex(
            @"好累|累死了|好烦|烦死了|压力大|压力好大|难过|伤心|睡不着|失眠|心情不好|头疼|头痛|加班|熬夜|崩溃|委屈|想哭",
            RegexOptions.Compiled);

        private static readonly Regex HappyReplyRegex = new Regex(
            @"节日愉快|专注已完成|可以休息|祝你|好消息|顺利完成|辛苦了",
            RegexOptions.Compiled);

        public static bool IsLateNight(DateTime nowLocal)
        {
            return nowLocal.Hour >= 23 || nowLocal.Hour < 6 || (nowLocal.Hour == 22 && nowLocal.Minute >= 30);
        }

        public static string NormalizeEmotionName(string raw)
        {
            string s = (raw ?? "").Trim().ToLowerInvariant();
            switch (s)
            {
                case "gentle":
                case "soft":
                case "warm":
                case "comfort":
                case "sad":
                case "empathetic":
                    return "gentle";
                case "happy":
                case "cheerful":
                case "joy":
                case "excited":
                case "bright":
                    return "happy";
                case "serious":
                case "warning":
                case "alert":
                case "stern":
                case "angry":
                    return "serious";
                case "calm":
                case "neutral":
                case "normal":
                    return "calm";
                default:
                    return "";
            }
        }

        public static string ExtractEmotionTag(string raw, out string emotion)
        {
            emotion = "";
            if (String.IsNullOrEmpty(raw)) return "";

            Match m = EmotionTagRegex.Match(raw);
            if (m.Success)
            {
                emotion = NormalizeEmotionName(m.Groups["emo"].Value);
                return InlineEmotionTagRegex.Replace(raw.Substring(m.Length), " ").Trim();
            }

            Match any = InlineEmotionTagRegex.Match(raw);
            if (any.Success)
            {
                emotion = NormalizeEmotionName(any.Groups["emo"].Value);
                return InlineEmotionTagRegex.Replace(raw, " ").Trim();
            }

            return raw;
        }

        public static VoiceEmotionProfile Resolve(
            AssistantSettings settings,
            string explicitEmotion,
            RouteChannel channel,
            string intentName,
            string userText,
            string replyText,
            DateTime nowLocal)
        {
            bool lateNight = IsLateNight(nowLocal);
            string emo = NormalizeEmotionName(explicitEmotion);
            if (String.IsNullOrEmpty(emo))
            {
                string intent = (intentName ?? "").ToLowerInvariant();
                if (channel == RouteChannel.SecurityBlocked ||
                    intent.StartsWith("security.", StringComparison.Ordinal) ||
                    intent.Contains("blocked") ||
                    intent.Contains("error") ||
                    intent.Contains("forbidden"))
                {
                    emo = "serious";
                }
                else if (!String.IsNullOrEmpty(userText) && ComfortUserRegex.IsMatch(userText))
                {
                    emo = "gentle";
                }
                else if (intent == "scene.relax" || intent == "calendar.holiday_countdown" ||
                         (!String.IsNullOrEmpty(replyText) && HappyReplyRegex.IsMatch(replyText)))
                {
                    emo = "happy";
                }
                else if (lateNight)
                {
                    emo = "gentle";
                }
                else
                {
                    string cfgEmo = settings != null ? NormalizeEmotionName(settings.VoiceEmotion) : "";
                    emo = String.IsNullOrEmpty(cfgEmo) ? "calm" : cfgEmo;
                }
            }

            VoiceEmotionProfile profile = new VoiceEmotionProfile
            {
                Emotion = emo,
                IsLateNight = lateNight
            };

            switch (emo)
            {
                case "gentle":
                    profile.SpeedDelta = -0.05;
                    profile.VolMultiplier = lateNight ? 0.78 : 0.94;
                    profile.PitchDelta = 0;
                    break;
                case "happy":
                    profile.SpeedDelta = 0.04;
                    profile.VolMultiplier = lateNight ? 0.82 : 1.02;
                    profile.PitchDelta = 1;
                    break;
                case "serious":
                    profile.SpeedDelta = -0.02;
                    profile.VolMultiplier = lateNight ? 0.85 : 1.0;
                    profile.PitchDelta = -1;
                    break;
                default:
                    profile.SpeedDelta = lateNight ? -0.04 : 0.0;
                    profile.VolMultiplier = lateNight ? 0.78 : 1.0;
                    profile.PitchDelta = 0;
                    break;
            }
            return profile;
        }

        private static readonly object WakeLock = new object();
        private static int lastWakeIndex = -1;
        private static int wakeSequence = 0;
        private static int searchTransitionSeq = 0;

        public static string PickWakeAck(string persona, DateTime nowLocal, out string emotion)
        {
            bool butler = String.Equals(persona, "butler", StringComparison.OrdinalIgnoreCase);
            bool lateNight = IsLateNight(nowLocal);
            int hour = nowLocal.Hour;

            string[] pool;
            if (lateNight)
            {
                emotion = "gentle";
                pool = butler
                    ? new[]
                    {
                        "夜深了，我在，请讲。",
                        "还在忙吗？我在，随时效劳。",
                        "深夜待命中，有什么需要？",
                        "我在，轻声说就行。"
                    }
                    : new[]
                    {
                        "这么晚还没睡？说吧，找我什么事。",
                        "夜深了，我一直在，直接说吧。",
                        "嗯，听着呢，这么晚还要忙什么？",
                        "我在，别太熬夜了，有什么安排？"
                    };
            }
            else if (hour >= 5 && hour < 11)
            {
                emotion = "happy";
                pool = butler
                    ? new[]
                    {
                        "早安，系统已就绪，请指示。",
                        "早上好，随时为您效劳，请说。",
                        "我在，今天先从哪件事开始？",
                        "已上线，早安，需要我处理什么？"
                    }
                    : new[]
                    {
                        "早啊，精神还行吗？想做什么直接说。",
                        "我在，今天打算先忙什么？",
                        "嗯，刚上线，早安，说吧。",
                        "听着呢，一早就叫我，有什么安排？"
                    };
            }
            else if (hour >= 18)
            {
                emotion = "calm";
                pool = butler
                    ? new[]
                    {
                        "晚上好，我在，请说。",
                        "随时待命，今晚有什么安排？",
                        "我在，直接说您的需求。",
                        "已就绪，需要我帮您处理什么？"
                    }
                    : new[]
                    {
                        "晚上好，我在，说吧。",
                        "听着呢，今晚想做点什么？",
                        "嗯，一直都在，直接讲。",
                        "叫我了？说吧，什么事。"
                    };
            }
            else
            {
                emotion = "calm";
                pool = butler
                    ? new[]
                    {
                        "我在，随时效劳，请指示。",
                        "系统在线，请说您的安排。",
                        "听着呢，需要我做什么？",
                        "随时待命，直接说就行。",
                        "在的，交给我来处理吧。"
                    }
                    : new[]
                    {
                        "嗯，我在，说吧又有什么事？",
                        "听着呢，直接讲就行。",
                        "在呢，需要我帮你处理什么？",
                        "随时在线，什么安排？",
                        "嗯哼，说吧，我在听。"
                    };
            }

            int pick;
            lock (WakeLock)
            {
                wakeSequence++;
                int seed = Math.Abs(wakeSequence * 7 + nowLocal.Minute + nowLocal.Second);
                pick = seed % pool.Length;
                if (pool.Length > 1 && pick == lastWakeIndex)
                    pick = (pick + 1) % pool.Length;
                lastWakeIndex = pick;
            }
            return pool[pick];
        }

        public static string PickSearchTransitionAck(string persona, DateTime nowLocal, string query)
        {
            bool butler = String.Equals(persona, "butler", StringComparison.OrdinalIgnoreCase);
            bool lateNight = IsLateNight(nowLocal);
            string[] pool = butler
                ? (lateNight
                    ? new[] { "稍等，我帮您联网查一下。", "好的，这就为您检索资料。" }
                    : new[] { "稍等，我上网为您核查一下。", "明白，正在检索公开资料，请稍候。", "好的，马上帮您查证。" })
                : (lateNight
                    ? new[] { "稍等，我帮你去网上看一眼。", "行，我去查一下，马上告诉你。" }
                    : new[] { "稍等，我上网帮你查一下。", "行，这就去给你搜一下，别急。", "好，我先核对几条来源，马上总结给你。" });

            int idx;
            lock (WakeLock)
            {
                searchTransitionSeq++;
                idx = Math.Abs(searchTransitionSeq) % pool.Length;
            }
            return pool[idx];
        }

        public static string PickNaturalAck(
            string persona,
            string category,
            string target,
            DateTime nowLocal,
            int turnCounter,
            bool isRapidConsecutive)
        {
            bool butler = String.Equals(persona, "butler", StringComparison.OrdinalIgnoreCase);
            bool lateNight = IsLateNight(nowLocal);
            int idx = Math.Abs(turnCounter);

            if (category == "open_app")
            {
                if (isRapidConsecutive || lateNight)
                    return butler ? ("已打开 " + target + "。") : (target + "开了。");
                if (butler)
                {
                    string[] variants = new[]
                    {
                        "已为您打开 " + target + "。",
                        target + "已就绪。",
                        "正在打开 " + target + "。"
                    };
                    return variants[idx % variants.Length];
                }
                else
                {
                    string[] variants = new[]
                    {
                        "好，正在为你打开" + target + "。",
                        target + "已经帮你叫出来了。",
                        "行，这就给你打开" + target + "。"
                    };
                    return variants[idx % variants.Length];
                }
            }

            if (category == "media_next")
            {
                if (isRapidConsecutive || lateNight)
                    return "下一首。";
                if (butler)
                {
                    string[] variants = new[] { "已切换下一首。", "下一首已就绪。" };
                    return variants[idx % variants.Length];
                }
                else
                {
                    string[] variants = new[] { "好了，下一首。", "换下一首了。", "切好了，听听这首。" };
                    return variants[idx % variants.Length];
                }
            }

            if (category == "media_prev")
            {
                if (isRapidConsecutive || lateNight)
                    return "上一首。";
                return butler ? "已切换上一首。" : ((idx % 2 == 0) ? "切回上一首了。" : "好，回到上一首。");
            }

            if (category == "media_pause")
            {
                if (isRapidConsecutive || lateNight)
                    return "已暂停。";
                return butler ? "已暂停播放。" : ((idx % 2 == 0) ? "音乐先停下了。" : "行，先安静一会儿。");
            }

            if (category == "media_play")
            {
                if (isRapidConsecutive || lateNight)
                    return "继续放。";
                return butler ? "已开始播放音乐。" : ((idx % 2 == 0) ? "好，继续放歌。" : "行，接着听吧。");
            }

            if (category == "audio_mute")
            {
                if (isRapidConsecutive || lateNight)
                    return "已静音。";
                return butler ? "已为您静音。" : ((idx % 2 == 0) ? "静音了，这下安静了。" : "好，先静音。");
            }

            if (category == "audio_unmute")
            {
                if (isRapidConsecutive || lateNight)
                    return "声音已恢复。";
                return butler ? "已取消静音。" : ((idx % 2 == 0) ? "声音已经帮你恢复了。" : "好了，有声音了。");
            }

            return "";
        }
    }

    /// <summary>
    /// 白名单应用类别识别器（纯本地规则，零外部依赖）：
    /// music | chat | browser | dev | office | meeting | utility | other
    /// </summary>
    public static class AppCategoryClassifier
    {
        public static string Classify(WhitelistAppEntry entry)
        {
            if (entry == null) return "other";
            StringBuilder sb = new StringBuilder();
            sb.Append(entry.Title).Append(' ')
              .Append(AppLauncher.StripSourcePrefix(entry.Key)).Append(' ')
              .Append(Path.GetFileNameWithoutExtension(entry.Path ?? ""));
            if (entry.Aliases != null)
            {
                for (int i = 0; i < entry.Aliases.Count; i++)
                    sb.Append(' ').Append(entry.Aliases[i]);
            }
            return ClassifyText(sb.ToString());
        }

        public static string ClassifyText(string text)
        {
            string s = (text ?? "").ToLowerInvariant();
            if (String.IsNullOrWhiteSpace(s)) return "other";

            if (Regex.IsMatch(s, @"听歌识曲|卸载|uninstall|修复|更新程序|安装包|帮助文档"))
                return "utility";
            if (Regex.IsMatch(s, @"qq\s*音乐|qqmusic|网易云|cloudmusic|酷狗|kugou|酷我|kuwo|汽水音乐|spotify|apple\s*music|foobar|musicbee|potplayer|音乐播放器"))
                return "music";
            if (Regex.IsMatch(s, @"腾讯会议|wemeet|zoom|teams|钉钉会议|飞书会议|开会"))
                return "meeting";
            if (Regex.IsMatch(s, @"微信|wechat|weixin|企业微信|wxwork|wecom|(?<![a-z])qq(?![a-z]|音乐|music|浏览器)|qqnt|(?<![a-z])tim(?![a-z])|飞书|feishu|lark|钉钉|dingtalk|telegram|discord|slack"))
                return "chat";
            if (Regex.IsMatch(s, @"chrome|edge|msedge|firefox|brave|opera|浏览器|safari|arc"))
                return "browser";
            if (Regex.IsMatch(s, @"visual\s*studio|vs\s*code|vscode|(?<![a-z])code(?![a-z])|idea|pycharm|webstorm|rider|goland|clion|cursor|windsurf|sublime|notepad\+\+|git|terminal|postman|嘉立创"))
                return "dev";
            if (Regex.IsMatch(s, @"wps|word|excel|powerpoint|winword|onenote|notion|obsidian|typora|记事本|notepad|文档|办公|pdf|acrobat"))
                return "office";
            if (Regex.IsMatch(s, @"everything|画图|mspaint|计算器|calc|此电脑|回收站|7-zip|winrar|bandizip|snipaste"))
                return "utility";
            return "other";
        }
    }

    public sealed class WhitelistFuzzyMatchResult
    {
        public WhitelistAppEntry UniqueMatch { get; set; }
        public List<WhitelistAppEntry> AmbiguousCandidates { get; set; }
        public string MatchReason { get; set; }

        public bool IsUnique { get { return UniqueMatch != null; } }
        public bool IsAmbiguous { get { return UniqueMatch == null && AmbiguousCandidates != null && AmbiguousCandidates.Count > 1; } }

        public WhitelistFuzzyMatchResult()
        {
            AmbiguousCandidates = new List<WhitelistAppEntry>();
            MatchReason = "";
        }
    }

    /// <summary>
    /// 仅限已核验白名单内的离线 ASR 同音错字 / 拼音 / 编辑距离容错匹配器。
    /// 严禁匹配受限名称（Lume/旧桌面组件）或白名单外任意路径；多候选歧义时返回列表供用户选择，绝不盲启。
    /// </summary>
    public static class WhitelistFuzzyMatcher
    {
        private static readonly Dictionary<char, string> CharPinyin = BuildCharPinyinMap();

        private static Dictionary<char, string> BuildCharPinyinMap()
        {
            var map = new Dictionary<char, string>();
            Action<string, string> add = delegate (string py, string chars)
            {
                for (int i = 0; i < chars.Length; i++)
                {
                    if (!map.ContainsKey(chars[i])) map[chars[i]] = py;
                }
            };
            add("wei", "微维威卫为未位味围唯伟");
            add("xin", "信新芯心欣辛薪寻");
            add("kou", "扣口抠寇");
            add("qiu", "球求秋丘");
            add("yin", "音因银印引隐饮");
            add("yue", "乐月越悦阅约跃");
            add("wang", "网王往旺忘望汪");
            add("yi", "易艺义意议一以已衣医仪亿");
            add("yun", "云运允匀韵晕");
            add("teng", "腾疼藤滕");
            add("xun", "讯训迅寻询巡旬");
            add("hui", "会惠慧汇回灰挥辉");
            add("fei", "飞非菲肥费废肺");
            add("shu", "书舒输叔数树熟属术");
            add("ding", "钉丁定顶订鼎");
            add("ji", "记计纪技机鸡基极级集辑即");
            add("shi", "事视试市世是时实十识士式");
            add("ben", "本苯笨奔");
            add("liu", "浏流留刘六柳");
            add("lan", "览蓝兰懒栏篮烂");
            add("qi", "器气汽企起启奇齐七期其");
            add("gu", "谷古鼓股固故顾估");
            add("ge", "歌哥割格个各革隔");
            add("ye", "业夜叶页也野爷");
            add("hua", "画话花华化划滑");
            add("tu", "图涂途徒土吐突");
            add("jian", "剪简见建件间检健坚尖");
            add("ying", "映影硬应英营迎赢");
            add("bi", "哔比毕必笔闭壁避");
            add("li", "哩里理力利历立离丽");
            add("dou", "抖斗豆都兜");
            add("ban", "办班半板版伴搬");
            add("gong", "公工功宫共供攻");
            add("wen", "文问闻温稳纹");
            add("dang", "档当党挡荡");
            add("dian", "电店点垫典");
            add("nao", "脑闹恼");
            add("shou", "收手首守受售瘦");
            add("zhan", "站占战暂展粘");
            add("bian", "编边变便遍辩");
            add("zhong", "终中忠钟重种众");
            add("duan", "端段短断锻");
            add("sou", "搜艘");
            add("suo", "索所锁缩");
            add("zhuo", "桌捉卓");
            add("mian", "面棉免绵");
            add("ruan", "软");
            add("you", "游由油友有优右邮又");
            add("xi", "戏西细系洗喜习息");
            add("bo", "播波博拨伯薄");
            add("fang", "放方房防访仿");
            add("xiang", "箱香想向象像项");
            add("suan", "算蒜酸");
            add("jie", "截节结姐解借介界接");
            add("ping", "屏平瓶评凭苹");
            add("lu", "录路陆露绿鲁");
            add("fan", "翻反范饭烦返繁");
            add("dao", "道到导倒刀岛");
            add("bai", "百白摆拜败柏");
            add("du", "度都读毒独赌");
            add("kua", "夸跨垮");
            add("ke", "克客科刻可课颗");
            add("lei", "雷累类泪");
            add("ai", "爱艾碍矮挨");
            add("ku", "酷库苦裤哭");
            add("gou", "狗购够构沟");
            add("wo", "我握窝卧");
            add("shui", "水谁睡税");
            add("huo", "火活或货获");
            add("hu", "狐胡呼湖乎户护");
            add("xiao", "小笑校效销消");
            add("hong", "红洪宏鸿虹");
            add("zhi", "知之支直只指纸志治");
            add("fu", "付副富复服福父夫");
            add("gao", "高告搞稿糕");
            add("de", "德得的");
            add("di", "地第底滴迪低弟敌");
            add("jin", "金今进近紧仅尽");
            add("shan", "山删闪善扇");
            add("ci", "词次此磁刺");
            add("ba", "霸把八吧巴拔");
            add("da", "答大打达搭");
            add("qing", "清青轻晴请情庆");
            add("dan", "单但弹蛋淡担");
            add("jia", "嘉加家佳假架价");
            add("chuang", "窗床创闯");
            add("su", "速素苏诉宿");
            add("an", "安按暗案岸");
            add("quan", "全权圈泉劝");
            add("guan", "管关官观馆冠");
            add("ru", "如入乳");
            add("ting", "听停挺厅庭");
            add("bo", "播波博");
            return map;
        }

        public static string ToPinyinKey(string text)
        {
            if (String.IsNullOrWhiteSpace(text)) return "";
            StringBuilder sb = new StringBuilder(text.Length * 3);
            string s = text.Replace("（公用）", "").Trim().ToLowerInvariant();
            for (int i = 0; i < s.Length; i++)
            {
                char ch = s[i];
                if (Char.IsWhiteSpace(ch) || ch == '-' || ch == '_' || ch == '.' || ch == '·')
                    continue;
                if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9'))
                {
                    sb.Append(ch);
                }
                else
                {
                    string py;
                    if (CharPinyin.TryGetValue(ch, out py))
                        sb.Append(py);
                    else
                        sb.Append(ch);
                }
            }
            return sb.ToString();
        }

        public static int EditDistance(string a, string b)
        {
            if (String.IsNullOrEmpty(a)) return String.IsNullOrEmpty(b) ? 0 : b.Length;
            if (String.IsNullOrEmpty(b)) return a.Length;
            int n = a.Length, m = b.Length;
            int[] prev = new int[m + 1];
            int[] curr = new int[m + 1];
            for (int j = 0; j <= m; j++) prev[j] = j;
            for (int i = 1; i <= n; i++)
            {
                curr[0] = i;
                for (int j = 1; j <= m; j++)
                {
                    int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                    int del = prev[j] + 1;
                    int ins = curr[j - 1] + 1;
                    int sub = prev[j - 1] + cost;
                    curr[j] = Math.Min(Math.Min(del, ins), sub);
                }
                int[] tmp = prev; prev = curr; curr = tmp;
            }
            return prev[m];
        }

        public static WhitelistFuzzyMatchResult Match(IList<WhitelistAppEntry> whitelist, string rawQuery)
        {
            WhitelistFuzzyMatchResult result = new WhitelistFuzzyMatchResult();
            if (whitelist == null || whitelist.Count == 0 || String.IsNullOrWhiteSpace(rawQuery))
                return result;

            string cleaned = AppLauncher.CleanVoiceIntentPrefix(rawQuery).Trim();
            if (cleaned.Length < 2 || AssistantPaths.RestrictedName(cleaned))
                return result;
            if (cleaned.IndexOf('\\') >= 0 || cleaned.IndexOf('/') >= 0 ||
                cleaned.IndexOf(':') >= 0 || cleaned.IndexOf('&') >= 0 ||
                cleaned.IndexOf('|') >= 0 || cleaned.IndexOf(';') >= 0)
            {
                return result;
            }

            string qNorm = NormalizeFlat(cleaned);
            string qPy = ToPinyinKey(cleaned);
            if (qNorm.Length < 2 || String.IsNullOrEmpty(qPy)) return result;

            int bestScore = 0;
            List<WhitelistAppEntry> topEntries = new List<WhitelistAppEntry>();
            string bestReason = "";

            for (int i = 0; i < whitelist.Count; i++)
            {
                WhitelistAppEntry entry = whitelist[i];
                if (entry == null) continue;
                if (AssistantPaths.RestrictedName(entry.Key) ||
                    AssistantPaths.RestrictedName(entry.Title) ||
                    AssistantPaths.RestrictedName(entry.Path))
                    continue;

                string reason;
                int score = ScoreCandidate(entry, qNorm, qPy, out reason);
                if (score <= 0) continue;

                if (score > bestScore)
                {
                    bestScore = score;
                    bestReason = reason;
                    topEntries.Clear();
                    topEntries.Add(entry);
                }
                else if (score == bestScore)
                {
                    if (!topEntries.Exists(e => String.Equals(e.Title, entry.Title, StringComparison.OrdinalIgnoreCase)))
                        topEntries.Add(entry);
                }
            }

            if (bestScore >= 85 && topEntries.Count == 1)
            {
                result.UniqueMatch = topEntries[0];
                result.MatchReason = bestReason;
            }
            else if (bestScore >= 75 && topEntries.Count > 1)
            {
                result.AmbiguousCandidates.AddRange(topEntries.Take(4));
                result.MatchReason = "ambiguous";
            }

            return result;
        }

        private static int ScoreCandidate(WhitelistAppEntry entry, string qNorm, string qPy, out string reason)
        {
            reason = "";
            List<string> labels = new List<string>();
            if (!String.IsNullOrWhiteSpace(entry.Title)) labels.Add(entry.Title);
            string rawKey = AppLauncher.StripSourcePrefix(entry.Key);
            if (!String.IsNullOrWhiteSpace(rawKey)) labels.Add(rawKey);
            if (entry.Aliases != null) labels.AddRange(entry.Aliases);

            int best = 0;
            for (int i = 0; i < labels.Count; i++)
            {
                string label = labels[i];
                if (String.IsNullOrWhiteSpace(label)) continue;
                string lNorm = NormalizeFlat(label);
                string lPy = ToPinyinKey(label);
                if (String.IsNullOrEmpty(lNorm) || String.IsNullOrEmpty(lPy)) continue;

                // 1. 精确拼音匹配（例如「微新」-> weixin ==「微信」，「腾迅会议」-> tengxunhuiyi ==「腾讯会议」）
                if (String.Equals(qPy, lPy, StringComparison.OrdinalIgnoreCase))
                {
                    if (94 > best) { best = 94; reason = "pinyin_exact"; }
                    continue;
                }

                // 2. 纯英文/数字编辑距离容错（例如「vscod」-> vscode，「chorme」-> chrome）
                if (IsAsciiAlphaNum(qNorm) && IsAsciiAlphaNum(lNorm))
                {
                    int maxDist = Math.Min(qNorm.Length, lNorm.Length) >= 6 ? 2 : (Math.Min(qNorm.Length, lNorm.Length) >= 4 ? 1 : 0);
                    if (maxDist > 0)
                    {
                        int d = EditDistance(qNorm, lNorm);
                        if (d <= maxDist)
                        {
                            int s = d == 1 ? 90 : 86;
                            if (s > best) { best = s; reason = "ascii_typo"; }
                            continue;
                        }
                    }
                }

                // 3. 长拼音单字/单字母偏差（仅限较长词 >= 7 拼音字母，防止短词误撞）
                if (qPy.Length >= 7 && lPy.Length >= 7 && Math.Abs(qPy.Length - lPy.Length) <= 1)
                {
                    int d = EditDistance(qPy, lPy);
                    if (d == 1)
                    {
                        if (86 > best) { best = 86; reason = "pinyin_near"; }
                    }
                }

                // 4. 歧义前缀（仅收集多个候选供反问，不触发唯一自动启动）
                if (qNorm.Length >= 2 && lNorm.StartsWith(qNorm, StringComparison.OrdinalIgnoreCase) && lNorm.Length > qNorm.Length)
                {
                    if (76 > best) { best = 76; reason = "prefix"; }
                }
            }

            return best;
        }

        private static string NormalizeFlat(string s)
        {
            return (s ?? "").Replace(" ", "").Replace("-", "").Replace("_", "").Replace("（公用）", "").ToLowerInvariant();
        }

        private static bool IsAsciiAlphaNum(string s)
        {
            if (String.IsNullOrEmpty(s)) return false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))) return false;
            }
            return true;
        }
    }

    public enum SlotKind
    {
        None = 0,
        AwaitingMusicMood = 1,
        AwaitingAppChoice = 2,
        AwaitingFuzzyAppConfirm = 3
    }

    public sealed class ActiveSlotState
    {
        public SlotKind Kind { get; set; }
        public string TargetApp { get; set; }
        public string Category { get; set; }
        public List<string> Candidates { get; set; }
        public DateTime ExpiresUtc { get; set; }

        public ActiveSlotState()
        {
            Kind = SlotKind.None;
            TargetApp = "";
            Category = "";
            Candidates = new List<string>();
            ExpiresUtc = DateTime.MinValue;
        }
    }

    /// <summary>
    /// 60–120 秒短期操作上下文与多轮追问状态机（Slot-Filling）：
    /// - 支持「打开微信」→「把它最大化」→「放到右边」→「把它关了」自然指代；
    /// - 高危指代「彻底退出它」改写为带真实应用名的「彻底退出 微信」，继续走 15 秒确认卡绝不绕过；
    /// - 支持多轮追问（听什么歌 / 多音乐软件选哪一个 / 模糊拼音多候选选哪一个）与中途反悔退出。
    /// </summary>
    public sealed class ShortTermContext
    {
        public const int ContextTtlSeconds = 120;
        public const int SlotTtlSeconds = 90;

        private static readonly Regex PronounRegex = new Regex(
            @"刚才那个(?:主窗口|窗口|软件|应用)?|刚刚那个(?:主窗口|窗口|软件|应用)?|这个(?:主窗口|窗口|软件|应用)|那个(?:主窗口|窗口|软件|应用)|它",
            RegexOptions.Compiled);

        private static readonly Regex SubjectlessWindowOrCloseRegex = new Regex(
            @"^(?:请|帮我|麻烦)?\s*(?:(?<win>(?:拖动|拖拽|移动|移至|放|移|挪|靠|贴|拖|搬)(?:到|在|至)?(?:屏幕)?(?:左上角?|右上角?|左下角?|右下角?|左(?:半边|半屏|边|侧)?|右(?:半边|半屏|边|侧)?|上(?:半边|半屏|边|侧)?|下(?:半边|半屏|边|侧)?|(?:正)?中间|副屏|主屏|另一个屏幕|另一块屏幕|(?:坐标|位置)?\s*-?\d{1,4}\s*(?:,|，|\s+)\s*-?\d{1,4})|(?:往|向|朝)(?:左|右|上|下)(?:边|侧|面)?(?:拖动|拖拽|移动|挪动|拉动|移|挪|拖|拉|靠)(?:\s*(?:一点点|一点儿|一点|一些|点|些|一下|\d{2,4}\s*(?:px|像素)?))?|换(?:个|一个)?屏幕|最大化|全屏显示|全屏|最小化|居中(?:显示)?|还原(?:窗口|大小|原样)?|取消最大化|退出全屏|(?:放大|调大|变大|缩小|调小|变小)(?:一点点|一点儿|一点|一些|点|些|一下)?|(?:调成|调整成|调整为|改成|设为)\s*\d{3,4}\s*(?:x|X|×|\*|乘以|乘|,|，|\s)\s*\d{3,4})|(?<close>关了|关掉|关闭|收起|关了吧|关掉吧|彻底退出|完全关闭|结束进程))(?:\s*(?:一下|回去|回来|吧))?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex NonCorefGuardRegex = new Regex(
            @"声音|音量|音乐|歌曲|专注|番茄钟|提醒|待办|天气|日历|Lume|Desktop(?:Drawer|Island|Dock|Hud|Suite|Assistant)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly object gate = new object();
        private string lastAppTitle = "";
        private string lastAppCategory = "";
        private string lastActionKind = "";
        private DateTime lastAppUtc = DateTime.MinValue;
        private DateTime lastTurnUtc = DateTime.MinValue;
        private int turnCount = 0;
        private ActiveSlotState slot = new ActiveSlotState();

        public int NextTurnNumber(DateTime nowUtc, out bool isRapidConsecutive)
        {
            lock (gate)
            {
                isRapidConsecutive = lastTurnUtc != DateTime.MinValue && (nowUtc - lastTurnUtc).TotalSeconds <= 12.0;
                lastTurnUtc = nowUtc;
                turnCount++;
                return turnCount;
            }
        }

        public void RecordApp(string appTitle, string category, string actionKind, DateTime nowUtc)
        {
            if (String.IsNullOrWhiteSpace(appTitle) || AssistantPaths.RestrictedName(appTitle)) return;
            lock (gate)
            {
                lastAppTitle = appTitle.Trim();
                lastAppCategory = String.IsNullOrWhiteSpace(category)
                    ? AppCategoryClassifier.ClassifyText(lastAppTitle)
                    : category;
                lastActionKind = actionKind ?? "";
                lastAppUtc = nowUtc;
            }
        }

        public string GetRecentApp(DateTime nowUtc)
        {
            lock (gate)
            {
                if (String.IsNullOrEmpty(lastAppTitle) || lastAppUtc == DateTime.MinValue) return "";
                if ((nowUtc - lastAppUtc).TotalSeconds > ContextTtlSeconds)
                {
                    lastAppTitle = "";
                    lastAppCategory = "";
                    lastActionKind = "";
                    lastAppUtc = DateTime.MinValue;
                    return "";
                }
                return lastAppTitle;
            }
        }

        public string BuildSafePromptHint(DateTime nowUtc)
        {
            lock (gate)
            {
                string app = GetRecentApp(nowUtc);
                if (String.IsNullOrEmpty(app)) return "";
                return "最近操作的应用：" + app + "（类别：" + lastAppCategory + "）。";
            }
        }

        public void SetSlot(SlotKind kind, string targetApp, string category, IEnumerable<string> candidates, DateTime nowUtc)
        {
            lock (gate)
            {
                slot = new ActiveSlotState
                {
                    Kind = kind,
                    TargetApp = targetApp ?? "",
                    Category = category ?? "",
                    Candidates = candidates != null ? new List<string>(candidates) : new List<string>(),
                    ExpiresUtc = nowUtc.AddSeconds(SlotTtlSeconds)
                };
            }
        }

        public ActiveSlotState PeekActiveSlot(DateTime nowUtc)
        {
            lock (gate)
            {
                if (slot == null || slot.Kind == SlotKind.None) return null;
                if (nowUtc > slot.ExpiresUtc)
                {
                    slot = new ActiveSlotState();
                    return null;
                }
                return new ActiveSlotState
                {
                    Kind = slot.Kind,
                    TargetApp = slot.TargetApp,
                    Category = slot.Category,
                    Candidates = new List<string>(slot.Candidates),
                    ExpiresUtc = slot.ExpiresUtc
                };
            }
        }

        public void ClearSlot()
        {
            lock (gate)
            {
                slot = new ActiveSlotState();
            }
        }

        public void ClearAll()
        {
            lock (gate)
            {
                lastAppTitle = "";
                lastAppCategory = "";
                lastActionKind = "";
                lastAppUtc = DateTime.MinValue;
                slot = new ActiveSlotState();
            }
        }

        public bool TryResolveCoreference(string rawText, DateTime nowUtc, out string rewritten, out string resolvedApp)
        {
            rewritten = rawText;
            resolvedApp = "";
            if (String.IsNullOrWhiteSpace(rawText)) return false;

            string app = GetRecentApp(nowUtc);
            if (String.IsNullOrEmpty(app) || AssistantPaths.RestrictedName(app)) return false;

            string trimmed = rawText.Trim();
            if (trimmed.Length > 48 || NonCorefGuardRegex.IsMatch(trimmed)) return false;
            if (L2ActionParser.IsInquiry(trimmed) || L2ActionParser.IsNegated(trimmed)) return false;
            // 不覆盖「撤销窗口调整」「还原窗口」「取消最大化」等无应用名全局窗口撤销
            if (Regex.IsMatch(trimmed, @"^(?:请|帮我)?(?:撤销|还原)(?:上一次|上次)?(?:窗口)?(?:排列|分屏|布局|调整)$"))
                return false;

            // 1. 显式代词指代：「把它最大化」「把它放到右边」「把它往左移一点」「把它拖到左上角」「把它关了」「彻底退出它」
            if (PronounRegex.IsMatch(trimmed) &&
                Regex.IsMatch(trimmed, @"打开|启动|关闭|关掉|关了|收起|退出|结束|最大|最小|还原|恢复|放|移|挪|靠|贴|拖|搬|居中|放大|缩小|调大|调小|变大|变小|调成|调整|改成|设为|全屏|屏幕|副屏|主屏"))
            {
                string replaced = PronounRegex.Replace(trimmed, " " + app + " ");
                replaced = Regex.Replace(replaced, @"\s{2,}", " ").Trim();
                if (!String.Equals(replaced, trimmed, StringComparison.Ordinal))
                {
                    rewritten = replaced;
                    resolvedApp = app;
                    return true;
                }
            }

            // 2. 紧随其后的无主语单窗/关闭指令：「放到右边」「最大化」「关了」「彻底退出」
            string body = trimmed.TrimEnd('。', '！', '!', '？', '?', ' ');
            Match sm = SubjectlessWindowOrCloseRegex.Match(body);
            if (sm.Success)
            {
                if (sm.Groups["close"].Success)
                {
                    string c = sm.Groups["close"].Value;
                    if (c.Contains("彻底") || c.Contains("完全") || c.Contains("结束"))
                        rewritten = "彻底退出 " + app;
                    else
                        rewritten = "关闭 " + app;
                    resolvedApp = app;
                    return true;
                }
                if (sm.Groups["win"].Success)
                {
                    string w = sm.Groups["win"].Value;
                    rewritten = "把 " + app + " " + w;
                    resolvedApp = app;
                    return true;
                }
            }

            return false;
        }
    }

    public enum JarvisSceneKind
    {
        None = 0,
        CodingWork = 1,
        Meeting = 2,
        RelaxBreak = 3,
        MusicDiscovery = 4
    }

    /// <summary>
    /// 意图驱动一键场景与安全复合句拆解器：
    /// 所有复合句必须在执行第 1 步前完成整句安全预校验，任一步含禁区/Lume 写/旧组件即整句拒绝（0 执行）。
    /// </summary>
    public static class SceneAndCompoundPlanner
    {
        private static readonly Regex CodingSceneRegex = new Regex(
            @"^(?:请|帮我)?(?:我要|准备|开始)?(?:专心)?(?:写代码|编程|敲代码|码代码)(?:了|吧)?$|^(?:请|帮我)?(?:进入|开启|切换到?)(?:写代码|编程|编码|专心工作|工作)(?:模式|状态)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex MeetingSceneRegex = new Regex(
            @"^(?:请|帮我)?(?:我要|准备|马上要?|开始)?开会(?:了|啦|吧)?$|^(?:请|帮我)?(?:进入|开启|切换到?)会议(?:模式|状态|免打扰)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RelaxSceneRegex = new Regex(
            @"^(?:请|帮我)?(?:我要|先)?休息(?:一下|一会儿|一会|了|吧)?$|^(?:下班了)?(?:放松一下|我要放松了|进入休息模式)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex MusicDiscoveryRegex = new Regex(
            @"^(?:请|帮我)?(?:我)?(?:想|要|准备)?(?:听(?:个|一首|点|些)?(?:歌|音乐)|来(?:点|首|一首|个)(?:歌|音乐)|放(?:点|些|一首)(?:歌|音乐)|找(?:点|首)(?:歌|音乐))(?<mood>.*)?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex CompoundConnectorRegex = new Regex(
            @"(?:\s*(?:[，,;；]\s*(?:顺便|然后|并且|再|接着|并)|顺便|然后|并且|接着)\s*)",
            RegexOptions.Compiled);

        private static readonly Regex CompoundStepPrefixClean = new Regex(
            @"^(?:请|帮我|麻烦|顺便|然后|并且|接着|再|并)+\s*",
            RegexOptions.Compiled);

        public static JarvisSceneKind DetectScene(string text, out string musicMoodHint)
        {
            musicMoodHint = "";
            if (String.IsNullOrWhiteSpace(text)) return JarvisSceneKind.None;
            string t = text.Trim().TrimEnd('。', '！', '!', '？', '?', ' ');
            if (t.Length == 0 || t.Length > 60) return JarvisSceneKind.None;
            if (L2ActionParser.IsNegated(t) || L2ActionParser.IsInquiry(t)) return JarvisSceneKind.None;

            if (CodingSceneRegex.IsMatch(t)) return JarvisSceneKind.CodingWork;
            if (MeetingSceneRegex.IsMatch(t)) return JarvisSceneKind.Meeting;
            if (RelaxSceneRegex.IsMatch(t)) return JarvisSceneKind.RelaxBreak;

            // 不抢占已有明确 SMTC 播控词（播放音乐/暂停音乐/下一首/上一首/继续听歌/放歌）
            if (t == "播放音乐" || t == "放歌" || t == "继续听歌" || t == "播放" || t == "继续播放")
                return JarvisSceneKind.None;

            Match mm = MusicDiscoveryRegex.Match(t);
            if (mm.Success)
            {
                musicMoodHint = (mm.Groups["mood"].Value ?? "").Trim('。', '！', '!', '，', ',', ' ');
                return JarvisSceneKind.MusicDiscovery;
            }
            if (Regex.IsMatch(t, @"^(?:请|帮我)?(?:我)?(?:想听|来点|放点|放些|放一首|播一首|搜一首|找一首|点一首|来首|放首|播首|搜首).{1,24}(?:歌|音乐|歌单|曲|旋律)$") ||
                Regex.IsMatch(t, @"^(?:请|帮我)?(?:我)?(?:放一首|播一首|搜一首|找一首|点一首|来首|放首|播首|搜首).{1,24}$"))
            {
                string hint = MusicSearchCoordinator.BuildSearchQueryFromMood(t);
                if (!String.IsNullOrWhiteSpace(hint) && !Regex.IsMatch(hint, @"^(?:音乐|歌|歌曲|个歌|个音乐)$"))
                {
                    musicMoodHint = hint;
                    return JarvisSceneKind.MusicDiscovery;
                }
            }
            Match explicitSearchPlay = Regex.Match(
                t,
                @"^(?:请|帮我)?(?:在|用)?\s*(?:QQ\s*音乐|网易云音乐|网易云|酷狗|酷我|音乐软件)?\s*(?:搜|搜索|搜播|点播|播放|放|听)(?:一首|首|一下|点)?\s*(?<q>.{1,28}?)(?:的歌|这首歌|吧)?$",
                RegexOptions.IgnoreCase);
            if (explicitSearchPlay.Success &&
                !Regex.IsMatch(t, @"上网|联网|网上|网页|必应|百度|谷歌|文件|目录|Lume|新闻|资料|天气", RegexOptions.IgnoreCase) &&
                Regex.IsMatch(t, @"QQ\s*音乐|网易云|酷狗|酷我|搜播|点播|一首|首歌|的歌|纯音乐|歌单", RegexOptions.IgnoreCase))
            {
                string q = explicitSearchPlay.Groups["q"].Value.Trim();
                if (!String.IsNullOrWhiteSpace(q))
                {
                    musicMoodHint = q;
                    return JarvisSceneKind.MusicDiscovery;
                }
            }
            return JarvisSceneKind.None;
        }

        public static bool TrySplitAndValidateCompound(
            string rawText,
            out List<string> steps,
            out bool blockedBySecurity,
            out string blockReason)
        {
            steps = new List<string>();
            blockedBySecurity = false;
            blockReason = "";
            if (String.IsNullOrWhiteSpace(rawText)) return false;

            string t = rawText.Trim().TrimEnd('。', '！', '!', '？', '?').Trim();
            if (t.Length > 140 || !CompoundConnectorRegex.IsMatch(t)) return false;
            if (L2ActionParser.IsNegated(t) || L2ActionParser.IsInquiry(t)) return false;

            // 已有专门复合语义由对应模块处理，不拆解
            string a, b;
            if (WindowSplit.Parse(t, out a, out b)) return false;
            if (LocalCombinations.IsCommand(t)) return false;
            L2ActionRequest sendReq;
            if (L2ActionParser.TryParseSendMessage(t, out sendReq)) return false;
            if (Regex.IsMatch(t, @"发\s*(?:微信|WeChat|QQ)|发消息给|给.{1,16}发", RegexOptions.IgnoreCase))
                return false;

            string[] rawParts = CompoundConnectorRegex.Split(t);
            List<string> cleaned = new List<string>();
            for (int i = 0; i < rawParts.Length; i++)
            {
                string part = CompoundStepPrefixClean.Replace((rawParts[i] ?? "").Trim(), "").Trim('，', ',', '；', ';', ' ');
                if (!String.IsNullOrEmpty(part)) cleaned.Add(part);
            }
            if (cleaned.Count < 2 || cleaned.Count > 3) return false;

            // 整句安全预校验（F1 红线：任一步涉及禁区/Lume 写/旧组件/高危命令，整句拒绝、0 执行）
            for (int i = 0; i < cleaned.Count; i++)
            {
                string step = cleaned[i];
                string forbidden;
                if (HighRiskActionGuard.IsForbiddenText(step, out forbidden))
                {
                    blockedBySecurity = true;
                    blockReason = "复合指令中含禁止项，已整句拦截（未执行任何步骤）：" + forbidden;
                    return true;
                }
                if (AssistantPaths.RestrictedName(step))
                {
                    blockedBySecurity = true;
                    blockReason = "复合指令中涉及受保护组件或旧桌面模块，已整句拦截（未执行任何步骤）。";
                    return true;
                }
                string lower = step.ToLowerInvariant();
                if (lower.Contains("cmd.exe") || lower.Contains("powershell") || lower.Contains("rm -rf") ||
                    step.Contains("聊天记录") || step.Contains("改密码") || step.Contains("删文件") ||
                    step.Contains("转账") || step.Contains("付款") || step.Contains("关机") || step.Contains("重启电脑"))
                {
                    blockedBySecurity = true;
                    blockReason = "复合指令中含高危或隐私禁区，已整句拦截（未执行任何步骤）。";
                    return true;
                }
                L2ActionRequest directReq;
                if (L2ActionParser.TryParseDirectDesktopTask(step, out directReq))
                {
                    blockedBySecurity = true;
                    blockReason = "复合指令不得自动夹带 Lume 修改或代操作步骤，已整句拦截（未执行任何步骤）。";
                    return true;
                }
                AppCloseTier closeTier;
                string closeTarget;
                if (AppCloseParser.TryParse(step, out closeTier, out closeTarget))
                {
                    string protReason;
                    if (AppCloser.IsProtectedTarget(closeTarget, "", "", out protReason))
                    {
                        blockedBySecurity = true;
                        blockReason = "复合指令中涉及受保护进程，已整句拦截：" + protReason;
                        return true;
                    }
                    if (closeTier == AppCloseTier.ForceQuitProcess)
                    {
                        blockedBySecurity = true;
                        blockReason = "彻底退出进程需要独立 15 秒人工确认，不能与其他指令合并自动执行。请单独说「" + step + "」。";
                        return true;
                    }
                }
            }

            // 确认所有子步骤均为已知安全本地动作，避免把普通自然聊天句误拆
            for (int i = 0; i < cleaned.Count; i++)
            {
                if (!IsRecognizedSafeAtomicStep(cleaned[i]))
                    return false;
            }

            steps.AddRange(cleaned);
            return true;
        }

        private static bool IsRecognizedSafeAtomicStep(string step)
        {
            if (String.IsNullOrWhiteSpace(step)) return false;
            if (AppLauncher.IsLaunchPhrase(step)) return true;
            if (WindowSplit.IsCommand(step)) return true;
            AppCloseTier closeTier;
            string closeTarget;
            if (AppCloseParser.TryParse(step, out closeTier, out closeTarget) && closeTier == AppCloseTier.GentleCloseWindow)
                return true;
            if (Regex.IsMatch(step, @"静音|取消静音|音量|声音|下一首|上一首|暂停音乐|暂停播放|播放音乐|开始专注|暂停专注|继续专注|结束专注|专注\s*[零〇一二两三四五六七八九十百\d半个]+"))
                return true;
            return false;
        }
    }
}
