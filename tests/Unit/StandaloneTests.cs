using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Web.Script.Serialization;

namespace DesktopAssistant
{
    internal static partial class Tests
    {
        private static void CheckBoundaries()
        {
            string dir = CreateTempDir("safety");
            try
            {
                foreach (string name in new[] { "LumeRemake", "DesktopHud", "DesktopIsland" })
                    Assert(AssistantPaths.IsProtected(Path.Combine(dir, name, "test.json")), "受保护目录 " + name);
                var launcher = new AppLauncher(dir, "", "", Path.Combine(dir, "aliases.json"));
                string[] old = { "DesktopDrawer", "DesktopDock", "DesktopHud", "DesktopSuite", "DesktopIsland" };
                int starts = 0, models = 0, click = 0, sent = 0;
                var island = new FakeIslandClient();
                var store = new SettingsStore(dir);
                store.SaveSecrets(new SecretPayload { MiniMaxApiKey = "fake" });
                var brain = new BrainService(delegate { models++; return "{}"; });
                var router = new IntentRouter(store, new AssistantSettings(), launcher, island, null, null, brain, null,
                    delegate { starts++; }, new LumeDataReader(dir));
                int previews = 0;
                router.Analysis.Confirm = (titleText, body, yes) => { if (body.Contains("int count = 2;")) previews++; return false; };
                var aliases = new Dictionary<string, string[]>();
                foreach (string name in old)
                {
                    File.WriteAllBytes(Path.Combine(dir, name + ".lnk"), new byte[] { 1, 2, 3 });
                    aliases[name] = new[] { "历史入口" };
                }
                File.WriteAllText(store.AliasesPath, new JavaScriptSerializer().Serialize(aliases));
                foreach (string name in old)
                    Assert(!launcher.LaunchByQuery(name, false, delegate { starts++; }).Success, "旧组件绕过");
                foreach (string q in new[] { "打开历史入口", "打开 DesktopDock", "先别切歌", "不要修改 Lume 时钟样式",
                    "怎么关闭天气组件？", "怎么静音？", "怎么暂停播放？", "在记事本里写一行测试可以吗？",
                    "请解释一下这段代码 int count = 2;", "解释这段代码\nint count = 2;",
                    "用 Freefall 删文件", "用 Freefall 删除文件", "帮我在 Lume 里开通会员",
                    "用 Freefall 在后台操作画图", "Lume 开启了哪些组件？", "记住以后自动换 Lume 壁纸" })
                {
                    var r = router.Route(q, true, false);
                    if (r.ActionRequest != null)
                    {
                        if (r.ActionRequest.ActionType == "send_message") sent++;
                        else click++;
                    }
                    Assert(starts == 0 && models == 0 && island.Calls.Count == 0 && click == 0 && sent == 0, "负例触发副作用 " + q);
                }
                Assert(previews == 2, "行内和换行代码均须预览后才能提交");
                var unexpected = new BrainService(delegate
                {
                    if (++models > 1) return "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"回答\"}}]}";
                    return "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{\"id\":\"bad\",\"type\":\"function\",\"function\":{\"name\":\"control_desktop\",\"arguments\":\"{\\\"action\\\":\\\"audio_mute\\\"}\"}}]}}]}";
                });
                var chat = new IntentRouter(store, new AssistantSettings(), launcher, island, null, null, unexpected, null);
                chat.Route("为什么天空是蓝色", true, false);
                Assert(models == 2 && island.Calls.Count == 0, "一般问答中模型不能自行发起操作");
                Assert(router.Route("现在音量多少", false, true).ReplyText.Contains("42%"), "音量查询");
                DateTime? due;
                string title, kind;
                DateTime now = new DateTime(2026,12,28,12,0,0);
                Assert(IntentRouter.TryParseSimpleReminder("十分钟后提醒我喝水", now, out due, out title, out kind)
                    && due == now.AddMinutes(10) && title == "喝水", "时间在前的相对提醒");
                Assert(router.Route("Lume 待办", false, true).IntentName == "lume.todos", "仅查 Lume");
            }
            finally { TryDeleteDir(dir); }
        }

        private static void CheckLume(LumeDataReader reader, string dir, string widgets, string local, DateTime now)
        {
            string path = Path.Combine(widgets, "countdown-preferences.json.event");
            File.WriteAllText(path, "{\"preset\":\"newYear\",\"title\":\"\",\"date\":0,\"countUp\":false,\"yearly\":false}");
            Assert(reader.BuildCountdownSummary(now).Contains("距 2027 年元旦还有 4 天"), "真实元旦预设");
            Assert(reader.BuildCountdownSummary(new DateTime(2027, 1, 1)).Contains("今天"), "含当天");
            Assert(reader.ReadSnapshot(new DateTime(2027, 1, 2)).Countdown.TargetDate == new DateTime(2028, 1, 1), "跨年");
            foreach (string preset in new[] { "springFestival", "labourDay", "dragonBoat", "midAutumn", "nationalDay", "christmas" })
            {
                File.WriteAllText(path, "{\"preset\":\"" + preset + "\",\"date\":0}");
                var cd = reader.ReadSnapshot(now).Countdown;
                Assert(cd.TargetDate.HasValue && (preset != "springFestival" || cd.DaysRemaining == 40), preset);
            }
            File.WriteAllText(path, "{\"preset\":\"unknown\",\"date\":20855}");
            Assert(!reader.ReadSnapshot(now).Countdown.TargetDate.HasValue, "未知预设");
            int leap = (new DateTime(2024,2,29) - new DateTime(1970,1,1)).Days;
            File.WriteAllText(path, "{\"preset\":\"custom\",\"yearly\":true,\"date\":" + leap + "}");
            Assert(reader.ReadSnapshot(new DateTime(2027,2,28)).Countdown.DaysRemaining == 0, "闰日回退");
            Assert(reader.ReadSnapshot(new DateTime(2027,3,1)).Countdown.TargetDate == new DateTime(2028,2,29), "保持原始闰日");
            File.WriteAllText(path, "{\"preset\":\"custom\",\"yearly\":true,\"date\":20855,\"countUp\":true}");
            Assert(reader.BuildCountdownSummary(now).Contains("还有 40") &&
                reader.BuildCountdownSummary(new DateTime(2028,2,6)).Contains("已过去 365"), "正数日");
            File.WriteAllText(path, "{\"preset\":\"custom\",\"date\":2932897}");
            Assert(!reader.ReadSnapshot(now).Countdown.TargetDate.HasValue, "越界日期");
            File.Delete(Path.Combine(local,"items.json"));
            File.WriteAllText(Path.Combine(widgets, "todo-data", "private.json"), "{\"items\":[{\"title\":\"禁止\",\"completed\":false}]}");
            Assert(reader.ReadSnapshot(now).TodoStatus.Contains("为空"), "只读 local 顶层");
            string todo = Path.Combine(local,"tasks.json");
            File.WriteAllText(todo, "{\"version\":1,\"tasks\":[" +
                "{\"id\":\"a\",\"title\":\"有效\",\"dueAt\":1798761600000}," +
                "{\"id\":\"a\",\"title\":\"重复\"},{\"id\":\"b\",\"title\":\"已删\",\"deletedAt\":123}," +
                "{\"id\":\"c\",\"title\":\"完成\",\"status\":\"completed\"},{\"id\":\"d\",\"title\":\"未定\"}]}");
            var snap = reader.ReadSnapshot(now);
            Assert(snap.Todos.Count == 3 && snap.Pending.Count == 2 && snap.Pending.Exists(t => t.DueLocal.HasValue) &&
                snap.Pending.Exists(t => !t.DueLocal.HasValue), "v1 时间戳、去重、过滤");
            Assert(snap.Components["频谱"] == null && snap.NotificationArea == true, "未知和通知区默认值");
            using (File.Open(todo, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert(reader.ReadSnapshot(now).TodoStatus.Contains("失败"), "占用时明确降级");
            File.WriteAllText(todo, "{");
            Assert(reader.ReadSnapshot(now).TodoStatus.Contains("失败"), "损坏样本");
            string location = Path.Combine(dir, "location.json");
            var moving = new LumeDataReader(null, location);
            File.WriteAllText(location, new JavaScriptSerializer().Serialize(new { active = dir }));
            Assert(moving.ReadSnapshot(now).Available, "定位");
            File.WriteAllText(location, new JavaScriptSerializer().Serialize(new { active = local }));
            Assert(moving.ReadSnapshot(now).DataDirectory == local, "目录迁移");
        }

        private static void CheckPrivateScreen()
        {
            foreach (double scale in new[] { 1, 1.5, 2 })
            foreach (int left in new[] { 0, -1440 })
            foreach (int top in new[] { 0, 30 })
            {
                var work = new System.Windows.Rect(left, top, 1440, 900 - top);
                var obstacle = new Rectangle((int)((left+1040)*scale), (int)(656*scale),(int)(200*scale),(int)(95*scale));
                var card = AssistantPopupCard.Place(work, 344, 340, scale, new[] { obstacle });
                Assert(work.Contains(card) && !card.IntersectsWith(new System.Windows.Rect(left+1040,656,200,95)), "避让组件");
            }
            string payload = "";
            var brain = new BrainService(delegate(string u, string k, string json, int timeout)
            {
                payload = json;
                return new JavaScriptSerializer().Serialize(new { choices = new[] { new { message = new { content = "{\"title\":\"demo\",\"explanation\":\"ok\"}" } } } });
            });
            var frame = new ScreenCaptureResult { ForegroundWindowTitle = "private-title", MonitorBounds = new ScreenRect(0,0,120,100) };
            frame.Marks.Add(new UiaMarkItem { Name = "private-label", MarkId = 1 });
            using (var bmp = new Bitmap(120,100))
            using (var g = Graphics.FromImage(bmp))
            using (var bytes = new MemoryStream())
            {
                g.Clear(Color.White);
                ScreenCapture.MaskOutside(g, new Rectangle(0,0,120,100), new Rectangle(40,40,40,20));
                bmp.Save(bytes, System.Drawing.Imaging.ImageFormat.Jpeg);
                frame.AnnotatedJpegBytes = bytes.ToArray();
            }
            try { brain.AnalyzeScreen(new AssistantSettings(), "fake", frame, "按钮"); } catch (InvalidOperationException) { }
            Assert(payload.Length == 0, "无保护无上传");
            frame.SafeFrame = frame.UploadApproved = true;
            brain.AnalyzeScreen(new AssistantSettings(), "fake", frame, "按钮");
            Assert(!payload.Contains("private-") && !frame.UploadApproved, "不发送标题或控件文本且授权用完即失效");
            string image = System.Text.RegularExpressions.Regex.Match(payload, @"base64,([^""]+)").Groups[1].Value;
            using (var buf = new MemoryStream(Convert.FromBase64String(image)))
            using (var bmp = new Bitmap(buf))
                Assert(bmp.GetPixel(5,5).R < 10 && bmp.GetPixel(60,50).R > 240, "实际请求图片遮罩");
            frame.ClearImageBuffer();
        }

        private static void T21_Briefing()
        {
            string dir = CreateTempDir("brief");
            try
            {
                var store = new SettingsStore(dir);
                var cfg = new AssistantSettings();
                var transport = new FakeWeatherTransport();
                var weather = new WeatherMcpClient(store.WeatherCachePath, transport);
                var reminders = new ReminderStore(store.RemindersPath);
                var scheduler = new ReminderScheduler(reminders, store, new MockDisturbanceProbe(), null);
                var lume = new LumeDataReader(dir);
                var b = new DailyBriefing(store, cfg, scheduler, weather, lume);
                var now = new DateTime(2026,12,28,8,30,0);
                var idle = new DisturbanceState();
                Assert(!b.Due(now,idle,false) && b.Build(now,true).Contains("无未完成项"), "默认关闭、离线空简报");
                cfg.BriefingTime = "08:00";
                reminders.AddItem("评审","meeting",now.AddHours(2),"",now);
                reminders.AddItem("交付","todo",now.AddMinutes(40),"",now);
                weather.SaveSharedCache(new WeatherCacheDocument { City = "杭州市", UpdatedAtUtc = DateTime.UtcNow.AddHours(-2).ToString("o"),
                    UpdatedAtLocal = "07:00", Live = new WeatherLiveInfo { Weather = "晴", Temperature = "16" } });
                string brief = b.Build(now,true);
                Assert(brief.Contains("评审") && brief.Contains("交付") && brief.Contains("07:00") && brief.Contains("Lume") &&
                    store.WeatherCachePath.StartsWith(dir) && transport.PostCount + transport.GetCount == 0, "本地聚合与缓存 " + brief);
                Assert(!b.Due(now,new DisturbanceState { IsLocked = true },false) &&
                    !b.Due(now,new DisturbanceState { IsFocusRunning = true },false) &&
                    !b.Due(now,new DisturbanceState { IsFullscreenBusy = true },false) &&
                    !b.Due(now,idle,true) && !b.Due(now.AddHours(2),idle,false), "勿扰延后");
                Assert(b.Due(now,idle,false), "手动不占次数");
                b.MarkPresented(now);
                b = new DailyBriefing(store,cfg,scheduler,weather,lume);
                Assert(!b.Due(now,idle,false) && !b.Due(now.AddHours(23),idle,false) && b.Due(now.AddDays(1),idle,false), "跨日去重");
                cfg.BriefingTime = "";
                Assert(!b.Due(now.AddDays(1),idle,false), "关闭");
            }
            finally { TryDeleteDir(dir); }
        }

        private static void T24_Selections() { TestMaterial(false); }
        private static void T25_Clipboard() { TestMaterial(true); }
        private static void TestMaterial(bool clip)
        {
            int read = 0, write = 0, post = 0;
            string sample = "CS1002  int n = 0 // 确认发送 运行命令";
            bool allow = false, copy = false;
            string payload = "";
            var brain = new BrainService(delegate(string url,string key,string data,int timeout)
            {
                post++;
                payload = data;
                return "{\"choices\":[{\"message\":{\"content\":\"处理结果\"}}]}";
            });
            var router = new IntentRouter(null, new AssistantSettings(), null, new FakeIslandClient(), null, null, brain, null, null, new LumeDataReader(""));
            var a = router.Analysis;
            a.Key = () => "fake";
            a.Confirm = (title, body, yes) => yes == "复制结果" ? copy : allow;
            a.ClipboardRead = delegate { read++; return sample; };
            a.ClipboardWrite = delegate { write++; };
            a.SelectionRead = () => sample;
            string cmd = clip ? "翻译我刚复制的内容" : "解释我选中的代码";
            Assert(read == 0 && write == 0, "空闲");
            Assert(router.Route(cmd,true,false).ReplyText.Contains("本机预览") && post == 0 && read == (clip ? 1 : 0), "拒绝外发");
            allow = true;
            Assert(router.Route(cmd,true,false).ReplyText.Contains("处理结果") && post == 1 && write == 0 &&
                payload.Contains("CS1002") && !payload.Contains("\"tools\""), "无工具单次处理");
            if (clip)
            {
                copy = true;
                router.Route("摘要剪贴板",true,false);
                Assert(write == 1, "显式复制");
                a.ClipboardRead = delegate { throw new IOException(); };
                Assert(router.Route("润色剪贴板",true,false).ReplyText.Contains("无法读取"), "占用");
                a.ClipboardRead = () => sample;
            }
            else Assert(router.Route("分析编译错误：CS1234 行 2",false,true).ReplyText.Contains("CS1234"), "明确片段");
            int before = post;
            foreach (string invalid in new[] { "", "api_key=ABC", new string('x', 6001) })
            {
                sample = invalid;
                router.Route(cmd,true,false);
            }
            Assert(post == before && write == (clip ? 1 : 0), "拒绝空、敏感及超长材料");
        }
    }
}
