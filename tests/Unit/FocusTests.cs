using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace DesktopAssistant
{
    internal static class FocusTests
    {
        private static void Check(bool passed, string message)
        {
            if (!passed) throw new Exception(message);
        }

        public static void Run()
        {
            string dir = Path.Combine(Path.GetTempPath(), "Jarvis-Focus-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                CheckRestore(new SettingsStore(dir));
                CheckMedia();
                CheckCards();
            }
            finally { Directory.Delete(dir, true); }
        }

        private static void CheckRestore(SettingsStore store)
        {
            string file = Path.Combine(store.DataDirectory, "focus.json");
            DateTime now = new DateTime(2026, 12, 28, 12, 0, 0, DateTimeKind.Utc);
            int calls = 0;
            Func<LocalDesktopBridge> start = delegate
            {
                var host = LocalDesktopBridge.ForDaemon(store, null, delegate { return now; });
                host.LocalFocusFinished += delegate(int minutes) { Interlocked.Add(ref calls, minutes); };
                host.StartFocusService();
                return host;
            };
            FocusStateInfo state;
            string instance;
            using (var cli = LocalDesktopBridge.ForCli(store, null))
            {
                Check(cli.FocusStart(25).Error == "assistant_offline" && !File.Exists(file), "无常驻实例时 CLI 不得自建计时器");
                using (var host = start())
                {
                    Check(cli.FocusStart(25).Ok && File.Exists(file), "启动须立即持久化");
                    Check(cli.FocusGetState(out state).Ok && state.RemainingMs == 1500000, "CLI 必须查询同一轮");
                    instance = state.Instance;
                    Check(!String.IsNullOrEmpty(instance) && host.FocusStart(1).Error == "focus_active", "不能重置进行中的专注");
                    using (var other = LocalDesktopBridge.ForCli(new SettingsStore(Path.Combine(store.DataDirectory, "other")), null))
                        Check(other.FocusReset().Error == "assistant_offline", "不同目录不能操控");
                    var invalid = new IslandControlClient(FocusPipe.Name(store.DataDirectory), 400);
                    Check(!invalid.Ping().Ok && !invalid.AudioSetVolume(0).Ok, "专注管道不应接收通用操作");
                }
                now = now.AddMinutes(10);
                using (var host = start())
                {
                    Check(cli.FocusGetState(out state).Ok && state.Instance == instance && state.RemainingMs == 900000, "跨重启应剩 15 分钟");
                    now = now.AddMinutes(-30);
                    Check(cli.FocusGetState(out state).Ok && state.RemainingMs == 900000, "回拨不能增加已见剩余时间");
                    Check(cli.FocusPause().Ok && !host.FocusStart(25).Ok, "暂停状态不得被新计时覆盖");
                }
                now = now.AddDays(3);
                using (var host = start())
                {
                    Check(cli.FocusGetState(out state).Ok && state.Status == "paused" && state.RemainingMs == 900000, "暂停跨重启不扣时");
                    Check(cli.FocusResume().Ok, "CLI 继续失败");
                }
                now = now.AddMinutes(16);
                using (var host = start())
                {
                    Check(calls == 25, "重启后到期应立即补报");
                    Check(cli.FocusGetState(out state).Ok && state.Status == "finished" && state.RemainingMs == 0, "到期应标记完成");
                }
                using (var host = start())
                {
                    Check(calls == 25 && host.FocusStart(1).Ok, "二次重启不得重复通知");
                    Check(cli.FocusGetState(out state).Ok && state.Instance != instance, "不同轮次须有独立 ID");
                    now = now.AddMinutes(1);
                    Parallel.For(0, 20, delegate(int i) { FocusStateInfo ignored; host.FocusGetState(out ignored); });
                    Check(calls == 26, "重复回调只能通知一次");
                    Check(host.FocusStart(1).Ok, "结束后应可重新启动");
                    now = now.AddMinutes(1);
                    Check(!host.FocusPause().Ok && calls == 27, "到期当下暂停不得吞掉通知");
                    Check(host.FocusStart(1).Ok && cli.FocusReset().Ok, "手动结束失败");
                }
                now = now.AddMinutes(5);
                using (var host = start())
                    Check(cli.FocusGetState(out state).Ok && state.Status == "idle" && calls == 27, "重置后不得恢复或补报");

                // A tray may defer a card while locked. Delivery starts once per
                // process, and only successful presentation settles the round.
                int pending = 0;
                Func<LocalDesktopBridge> tray = delegate
                {
                    var bridge = LocalDesktopBridge.ForDaemon(store, new Popup(), delegate { return now; });
                    bridge.LocalFocusFinished += delegate { pending++; };
                    bridge.StartFocusService();
                    return bridge;
                };
                using (var host = tray())
                {
                    Check(host.FocusStart(1).Ok, "有浮卡的主机应可启动");
                    now = now.AddMinutes(1);
                    host.FocusGetState(out state);
                    host.FocusGetState(out state);
                    Check(pending == 1, "未显示期间同一进程不得重复派发");
                }
                using (var host = tray())
                {
                    Check(pending == 2, "未能展示的提醒应在重启后重新排队");
                    host.AcknowledgeFocusNotification();
                    host.AcknowledgeFocusNotification();
                }
                using (var host = tray()) Check(pending == 2, "已显示的提醒重启不得再派发");

                File.WriteAllText(file, "{broken");
                using (var host = start())
                    Check(cli.FocusStart(1).Error == "focus_storage" && File.ReadAllText(file) == "{broken", "损坏状态文件不得覆盖");
                Check(cli.FocusStart(1).Error == "assistant_offline", "退出后管道应关闭");
            }
        }

        private sealed class Session
        {
            public string SourceAppUserModelId { get; set; }
            public string PlaybackStatus { get; set; }
            public Session GetPlaybackInfo() { return this; }
        }

        private static void CheckMedia()
        {
            var qq = new Session { SourceAppUserModelId = "QQMusic.exe", PlaybackStatus = "Paused" };
            var web = new Session { SourceAppUserModelId = "chrome.exe", PlaybackStatus = "Playing" };
            var all = new[] { qq, web };
            Check(LocalSmtcMediaBackend.SelectSession(qq, all) == web, "在播浏览器应优先于暂停的 QQ 音乐");
            qq.PlaybackStatus = "Playing";
            Check(LocalSmtcMediaBackend.SelectSession(web, all) == web, "同为播放应优先系统当前会话");
            Check(LocalSmtcMediaBackend.SelectSession(null, all) == qq, "无当前会话且同为播放应按播放器偏好");
        }

        private sealed class Popup : IAssistantPopupPresenter
        {
            public Action<string, string, string> Resolve;
            public int Shown, Cleared;
            public bool Fail;
            public void ShowState(string state, string title, string text, string subtext, int level,
                int ttlMs, string id, List<AssistantCardAction> actions, Action<string, string, string> callback)
            {
                if (Fail) throw new InvalidOperationException();
                Shown++;
                Resolve = callback;
            }
            public void Clear() { Cleared++; }
            public void Dispose() { }
        }

        private static void CheckCards()
        {
            var buttons = new List<AssistantCardAction> { new AssistantCardAction { Id = "stop", Label = "停止" } };
            using (var empty = new LocalDesktopBridge(null))
                Check(!empty.SetAssistantState("executing", "", "", "", 0, 0, null, "x", buttons, false).Ok, "无停止卡不可执行");
            var popup = new Popup();
            using (var host = new LocalDesktopBridge(popup))
            {
                popup.Fail = true;
                Check(!host.SetAssistantState("executing", "", "", "", 0, 0, null, "x", buttons, false).Ok && !host.IsBusyCard, "显示失败必须撤回");
                popup.Fail = false;
                Check(host.SetAssistantState("executing", "", "", "", 0, 0, null, "y", buttons, false).Ok && host.IsBusyCard, "停止卡未占用");
                var oldCallback = popup.Resolve;
                host.ClearAssistantState(false, false);
                host.EndActionCard("x");
                Check(!host.SetAssistantState("card", "专注完成", "", "", 0, 1000, null, "", null, false).Ok &&
                    popup.Shown == 1 && popup.Cleared == 0, "普通消息和旧操作不得覆盖执行卡");
                host.EndActionCard("y");
                Check(host.SetAssistantState("confirm", "", "", "", 0, 15000, null, "z", buttons, false).Ok, "确认卡未显示");
                oldCallback("z", "confirmed", "stop");
                ConfirmResultInfo result;
                Check(host.GetConfirmResult("z", out result).Ok && result.Status == "pending", "旧回调不能授权新卡");
                popup.Resolve("z", "cancelled", "stop");
                popup.Resolve("z", "confirmed", "stop");
                Check(host.GetConfirmResult("z", out result).Ok && result.Status == "cancelled", "重复点击不能覆盖取消");
                host.EndActionCard("z");
                Check(!host.IsBusyCard && popup.Cleared == 2, "释放卡片后应可显示普通提醒");
                host.SetAssistantState("confirm", "", "", "", 0, 15000, null, "locked", buttons, false);
                host.CancelActionCards();
                popup.Resolve("locked", "confirmed", "stop");
                Check(!host.IsBusyCard && host.GetConfirmResult("locked", out result).Ok && result.Status == "cancelled",
                    "锁屏应隐藏活动卡并拒绝迟到点击");
            }
        }
    }
}
