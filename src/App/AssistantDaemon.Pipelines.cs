using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace DesktopAssistant
{
    public sealed partial class AssistantDaemon
    {
        private string ExecuteScreenExplainPipeline(string userQuestion, bool speakReply)
        {
            if (shuttingDown || offline || localBridge.IsBusyCard || router.Analysis.Locked()) return "当前无法联网看屏。";
            lock (turnLock)
            {
                if (shuttingDown) return "";
                busyProcessing = true;
                visualListeningActive = false;
                bool micOwned = currentMode == "voice";
                ScreenCaptureResult cap = null;
                bool overlayShown = false;

                try
                {
                    if (!settings.EnableL2ScreenExplain)
                    {
                        string disabledMsg = "L2-A 按需看屏讲解当前已在设置中关闭。";
                        island.SetAssistantState("card", "L2-A 按需看屏", disabledMsg, "", 0, 4500, micOwned, "", null, false);
                        return disabledMsg;
                    }

                    string visionKey = settingsStore.ResolveVisionApiKey();
                    if (String.IsNullOrWhiteSpace(visionKey))
                    {
                        string noKeyMsg = "尚未配置视觉模型 API Key，请先执行 `DesktopAssistant.exe set-key`。";
                        island.SetAssistantState("card", "L2-A 看屏未配置", noKeyMsg, "", 0, 5000, micOwned, "", null, false);
                        return noKeyMsg;
                    }

                    const string themeId = "crimson-obsidian";
                    cap = ScreenCapture.CaptureActiveScreen();
                    if (!router.Analysis.Prompt("允许看屏？", "将鼠标指向控件的一帧画面和问题提交至 " +
                        settings.VisionModel + "，可能计费。", "仅本次允许") ||
                        !settings.EnableL2ScreenExplain || router.Analysis.Locked()) return "未提交画面。";
                    cap.UploadApproved = true;
                    VisionLocateResult loc;
                    try
                    {
                        loc = brain.AnalyzeScreen(settings, visionKey, cap, userQuestion);
                    }
                    finally
                    {
                        // 截屏纯内存用完即焚
                        cap.ClearImageBuffer();
                    }

                    ScreenRect resolved = ScreenCapture.ResolveTargetRect(loc, cap);
                    string title = String.IsNullOrWhiteSpace(loc.Title) ? "屏幕讲解" : loc.Title.Trim();
                    string explanation = String.IsNullOrWhiteSpace(loc.Explanation) ? title : loc.Explanation.Trim();
                    string anchorTag = loc.TargetType == "uia_mark" ? ("UIA #" + loc.MarkId) : "BBox 定位";
                    string sub = anchorTag + " · " + loc.ElapsedMs + "ms" + (cap.RedactedWindowCount > 0 ? (" · 已遮黑" + cap.RedactedWindowCount + "窗") : "");

                    island.SetAssistantState("card", title, explanation, sub, 0, 9000, micOwned, "", null, false);

                    if (resolved != null)
                    {
                        annotator.ShowAnnotation(new ScreenAnnotationRequest
                        {
                            MonitorBoundsPx = cap.MonitorBounds,
                            TargetBoundsPx = resolved,
                            FallbackDpiScale = cap.DpiScale,
                            CapturedForegroundHwnd = cap.ForegroundHwnd,
                            Title = title,
                            Explanation = explanation,
                            BadgeText = "JARVIS · " + anchorTag,
                            ThemeId = themeId,
                            HoldAfterSpeechMs = 3000,
                            MaxLifetimeMs = 28000
                        });
                        overlayShown = true;
                    }

                    if (speakReply)
                    {
                        SpeakPrivate(explanation);
                    }
                    else if (settings.EnableSoundEffects)
                    {
                        VoiceService.PlayChime(false);
                    }

                    return explanation;
                }
                catch (Exception ex)
                {
                    if (cap != null) cap.ClearImageBuffer();
                    string errMsg = "看屏讲解失败：" + ex.Message;
                    island.SetAssistantState("card", "L2-A 看屏失败", errMsg, "", 0, 6000, micOwned, "", null, false);
                    return errMsg;
                }
                finally
                {
                    if (cap != null) cap.ClearImageBuffer();
                    if (overlayShown)
                    {
                        annotator.NotifySpeechFinished();
                    }
                    busyProcessing = false;
                }
            }
        }

        // 只在检索服务完成校验并上报真实进度后显示检索词、启动过渡语。
        private RouteResult RouteWithSearchProgress(string text, bool speakReply, Action<string, string> updateDialog)
        {
            Task transition = null;
            bool micOwned = currentMode == "voice";
            RouteResult result = router.Route(text, !offline, offline, delegate (string title, string detail)
            {
                if (shuttingDown || sessionLocked) return;
                island.SetAssistantState("thinking", title, detail, "实时检索进度", 0, 18000, micOwned, "", null, false);
                if (updateDialog != null) updateDialog(title, detail);

                string query;
                if (transition == null && speakReply && !settings.MuteTts && WebSearchService.TryParseWebSearchQuery(text, out query))
                {
                    string lead = DynamicToneResolver.PickSearchTransitionAck(settings.Persona, DateTime.Now, query);
                    VoiceEmotionProfile tone = DynamicToneResolver.Resolve(settings, "calm", RouteChannel.LocalFastPath, "web.search_start", text, lead, DateTime.Now);
                    transition = Task.Factory.StartNew(delegate { SpeakSafe(lead, tone); });
                }
            });
            if (transition != null) { try { transition.Wait(4500); } catch (AggregateException) { } }
            return result;
        }

        private void ProcessUtterance(string utterance, bool speakReply)
        {
            if (String.IsNullOrWhiteSpace(utterance) || shuttingDown || StopRequested(utterance) ||
                localBridge.IsBusyCard || router.Analysis.Locked()) return;

            RouteResult preCheck = null;
            lock (turnLock)
            {
                if (shuttingDown) return;
                busyProcessing = true;
                visualListeningActive = false;
                bool micOwned = currentMode == "voice";
                try
                {
                    island.SetAssistantState("thinking", "贾维斯", "正在处理…", "", 0, 15000, micOwned, "", null, false);
                    RouteResult res = RouteWithSearchProgress(utterance, speakReply, null);

                    if (res.Channel == RouteChannel.L2ScreenExplain || res.Channel == RouteChannel.L2ActionRequest ||
                        res.Channel == RouteChannel.AppCloseConfirm || res.Channel == RouteChannel.MusicSearchAction)
                    {
                        preCheck = res;
                    }
                    else
                    {
                        string reply = String.IsNullOrWhiteSpace(res.ReplyText) ? "已完成。" : res.ReplyText;
                        string spoken = res.EffectiveSpokenText;

                        int cardTtl = Math.Max(6000, Math.Min(15000, 4500 + reply.Length * 75));
                        island.SetAssistantState(
                            "card",
                            String.IsNullOrWhiteSpace(res.CardTitle) ? "贾维斯" : res.CardTitle,
                            reply,
                            res.CardSubtext ?? "",
                            0,
                            cardTtl,
                            micOwned,
                            "",
                            res.Actions,
                            false);

                        if (speakReply)
                        {
                            VoiceEmotionProfile tone = DynamicToneResolver.Resolve(
                                settings,
                                res.ReplyEmotion,
                                res.Channel,
                                res.IntentName,
                                utterance,
                                spoken,
                                DateTime.Now);
                            if (!res.PrivateReply) SpeakSafe(spoken, tone);
                            if (currentMode == "voice" && !shuttingDown && !sessionLocked &&
                                listenerHost != null && listenerHost.VoiceListenerReady &&
                                (res.WantsFollowUpListen ||
                                 res.Channel == RouteChannel.LlmSmartPath ||
                                 (res.IntentName ?? "").StartsWith("app.", StringComparison.Ordinal) ||
                                 res.IntentName == "local.windows" ||
                                 (res.IntentName ?? "").StartsWith("scene.", StringComparison.Ordinal) ||
                                 (res.IntentName ?? "").StartsWith("music.", StringComparison.Ordinal)))
                            {
                                listenerHost.StartFollowUpWindow(res.WantsFollowUpListen ? 10000 : 8000);
                            }
                        }
                        else if (settings.EnableSoundEffects)
                        {
                            VoiceService.PlayChime(false);
                        }
                    }
                }
                catch (Exception ex)
                {
                    island.SetAssistantState("card", "贾维斯", "处理指令时遇到一点问题：" + ex.Message, "", 0, 5000, micOwned, "", null, false);
                }
                finally
                {
                    busyProcessing = false;
                }
            }

            if (preCheck != null && preCheck.Channel == RouteChannel.L2ScreenExplain)
            {
                ExecuteScreenExplainPipeline(preCheck.ScreenQuestion, speakReply);
            }
            else if (preCheck != null && preCheck.Channel == RouteChannel.L2ActionRequest && preCheck.ActionRequest != null)
            {
                ExecuteL2ActionPipeline(preCheck.ActionRequest, speakReply);
            }
            else if (preCheck != null && preCheck.Channel == RouteChannel.AppCloseConfirm && preCheck.CloseRequest != null)
            {
                ExecuteAppCloseConfirmPipeline(preCheck.CloseRequest, speakReply);
            }
            else if (preCheck != null && preCheck.Channel == RouteChannel.MusicSearchAction && preCheck.MusicRequest != null)
            {
                ExecuteMusicSearchPipeline(preCheck.MusicRequest, speakReply);
            }
        }


        private string ExecuteMusicSearchPipeline(MusicSearchRequest req, bool speakReply)
        {
            if (req == null || shuttingDown) return "";
            if (offline) return "离线模式下未启动云端视觉音乐搜播，请在播放器窗口手动点播。";
            if (router.Analysis.Locked()) return "锁屏状态下不能执行音乐搜播。";

            lock (turnLock)
            {
                if (shuttingDown) return "";
                busyProcessing = true;
                visualListeningActive = false;
                bool micOwned = currentMode == "voice";
                try
                {
                    MusicSearchOutcome outcome = musicSearchCoordinator.Execute(
                        req,
                        island,
                        micOwned,
                        speakReply ? (Action<string>)SpeakSafe : null,
                        delegate { return shuttingDown || sessionLocked || dndProbe.Probe().IsLocked; });

                    string reply = String.IsNullOrWhiteSpace(outcome.Summary) ? "音乐搜播已结束。" : outcome.Summary;
                    string sub = outcome.VerifiedBySmtc && !String.IsNullOrWhiteSpace(outcome.PlayingTitle)
                        ? ("SMTC 已核验 · " + outcome.PlayingTitle)
                        : ("窗口隔离 · " + outcome.Status);

                    if (!shuttingDown && !sessionLocked)
                    {
                        island.SetAssistantState(
                            "card",
                            "音乐搜播 · " + req.TargetApp,
                            reply,
                            sub,
                            0,
                            8500,
                            micOwned,
                            "",
                            null,
                            false);
                    }
                    if (speakReply && !String.IsNullOrWhiteSpace(reply))
                    {
                        VoiceEmotionProfile tone = DynamicToneResolver.Resolve(
                            settings,
                            outcome.Emotion,
                            RouteChannel.MusicSearchAction,
                            "music.search_play",
                            req.RawCommand,
                            reply,
                            DateTime.Now);
                        SpeakSafe(reply, tone);
                    }
                    return reply;
                }
                catch (Exception ex)
                {
                    string err = "窗口隔离音乐搜播异常：" + ex.Message;
                    island.SetAssistantState("card", "音乐搜播失败", err, "", 0, 5500, micOwned, "", null, false);
                    return err;
                }
                finally
                {
                    busyProcessing = false;
                }
            }
        }

        private string ExecuteAppCloseConfirmPipeline(AppCloseRequest req, bool speakReply)
        {
            if (req == null || shuttingDown) return "";
            if (router.Analysis.Locked()) return "锁屏状态下不能执行彻底退出。";

            lock (turnLock)
            {
                if (shuttingDown) return "";
                busyProcessing = true;
                visualListeningActive = false;
                bool micOwned = currentMode == "voice";
                try
                {
                    AppCloseResult result = appCloseCoordinator.ExecuteForceQuit(
                        req,
                        island,
                        micOwned,
                        speakReply ? (Action<string>)SpeakSafe : null,
                        15000,
                        100,
                        delegate { return shuttingDown || sessionLocked || dndProbe.Probe().IsLocked; });

                    if (!shuttingDown && !sessionLocked && !String.IsNullOrWhiteSpace(result.Message))
                    {
                        island.SetAssistantState("card", "彻底退出 · " + req.DisplayName, result.Message, "", 0, 6000, micOwned, "", null, false);
                    }
                    if (speakReply && !String.IsNullOrWhiteSpace(result.Message))
                    {
                        SpeakSafe(result.Message);
                    }
                    return result.Message;
                }
                catch (Exception ex)
                {
                    string err = "彻底退出异常：" + ex.Message;
                    island.SetAssistantState("card", "彻底退出失败", err, "", 0, 5000, micOwned, "", null, false);
                    return err;
                }
                finally
                {
                    busyProcessing = false;
                }
            }
        }

        private string ExecuteL2ActionPipeline(L2ActionRequest req, bool speakReply)
        {
            if (req == null || shuttingDown) return "";
            if (router.Analysis.Locked() || !settings.EnableL2ActionAgent) return "当前无法代操作。";
            if (req.ActionType != "send_message")
                return ExecuteDirectFreefallPipeline(req, speakReply);

            lock (turnLock)
            {
                if (shuttingDown) return "";
                busyProcessing = true;
                visualListeningActive = false;
                bool micOwned = currentMode == "voice";
                try
                {
                    CommitActionResult result = actionCoordinator.ExecuteTwoPhaseAction(
                        req,
                        island,
                        micOwned,
                        speakReply && settings.ReadPrivateAloud ? (Action<string>)SpeakPrivate : null,
                        15000,
                        300);

                    if (speakReply && !String.IsNullOrWhiteSpace(result.Message))
                    {
                        if (settings.ReadPrivateAloud) SpeakPrivate(result.Message);
                    }
                    return result.Message;
                }
                catch (Exception ex)
                {
                    string err = "L2-B 代操作异常：" + ex.Message;
                    island.SetAssistantState("card", "代操作失败", err, "", 0, 5000, micOwned, "", null, false);
                    return err;
                }
                finally
                {
                    busyProcessing = false;
                }
            }
        }

        private string ExecuteDirectFreefallPipeline(L2ActionRequest req, bool speakReply)
        {
            if (req == null || shuttingDown) return "";
            lock (turnLock)
            {
                if (shuttingDown) return "";
                busyProcessing = true;
                visualListeningActive = false;
                bool micOwned = currentMode == "voice";
                try
                {
                    string message;
                    if (req.ActionType == "lume_control" && (offline || !req.AllowOnceRequested))
                        message = "Lume 默认只读。请打开 Lume 设置，选择" + req.Component + "，再调整开关或样式。";
                    else if (offline) message = "离线模式下未启动 Freefall。";
                    else message = freefallRunner.RunInteractive(req, island, micOwned,
                        speakReply ? (Action<string>)SpeakSafe : null).Summary;
                    if (!shuttingDown && !sessionLocked)
                        island.SetAssistantState("card", "代操作", message, "", 0, 7500, micOwned, "", null, false);
                    return message;
                }
                finally { busyProcessing = false; }
            }
        }

        private void SpeakPrivate(string text)
        {
            if (offline || settings.MuteTts || !settings.ReadPrivateAloud || router.Analysis.Locked()) return;
            ListenerHost h = listenerHost;
            try
            {
                if (h != null) h.Hold();
                voice.SpeakPrivate(settings, text);
            }
            catch { }
            finally { if (h != null && h.IsRunning) h.Resume(); }
        }

        private void SpeakSafe(string text)
        {
            SpeakSafe(text, null);
        }

        private void SpeakSafe(string text, VoiceEmotionProfile tone)
        {
            if (offline || sessionLocked || String.IsNullOrWhiteSpace(text) || settings.MuteTts) return;
            string apiKey = settingsStore.ResolveMiniMaxApiKey();
            if (String.IsNullOrWhiteSpace(settings.VoiceId) || String.IsNullOrWhiteSpace(apiKey))
                return;

            ListenerHost host = listenerHost;
            try
            {
                voice.SpeakSegmented(
                    settings,
                    apiKey,
                    text,
                    null,
                    true,
                    delegate
                    {
                        if (host != null && host.IsRunning) host.Hold();
                    },
                    delegate
                    {
                        if (host != null && host.IsRunning) host.Resume();
                    },
                    tone);
            }
            catch
            {
                // 断网或额度不足时静默降级：助手文字卡仍正常显示，确保释放监听锁
                if (host != null && host.IsRunning)
                {
                    try { host.Resume(); } catch { }
                }
            }
        }

        private void OnReminderTimerTick()
        {
            if (shuttingDown || sessionLocked || busyProcessing || localBridge.IsBusyCard ||
                Interlocked.Exchange(ref reminderBusy, 1) != 0) return;
            Task.Factory.StartNew(delegate
            {
                try
                {
                    if (PresentFocus()) return;
                    var list = reminderScheduler.EvaluateTick(settings);
                    foreach (var notification in list)
                    {
                        if (shuttingDown || sessionLocked) return;
                        PresentReminderNotification(notification);
                    }
                    var now = DateTime.Now;
                    if (!router.Briefing.Due(now, dndProbe.Probe(), list.Count != 0 || localBridge.IsBusyCard || busyProcessing)) return;
                    string brief = router.Briefing.Build(now, offline);
                    if (DateTime.Now.Date != now.Date || shuttingDown || !router.Briefing.Due(DateTime.Now, dndProbe.Probe(),
                        sessionLocked || localBridge.IsBusyCard || busyProcessing)) return;
                    if (island.SetAssistantState("card", "今日简报", brief, "", 0, 30000, currentMode == "voice", "", null, false).Ok)
                    {
                        router.Briefing.MarkPresented(now);
                        if (settings.ReadPrivateAloud) SpeakPrivate(brief);
                        else SpeakSafe("今日简报已送达，请在本机查看。");
                    }
                }
                catch { }
                finally { Interlocked.Exchange(ref reminderBusy, 0); }
            });
        }

        private void PresentReminderNotification(ReminderNotification notif)
        {
            if (notif == null) return;
            bool silentMeetingDnd = router != null && router.MeetingDndActive && notif.Urgency != ReminderUrgency.Urgent;
            lock (turnLock)
            {
                if (shuttingDown) return;
                bool micOwned = currentMode == "voice";
                if (notif.Kind == "meeting" && !String.IsNullOrWhiteSpace(notif.LaunchAppHint))
                {
                    router.SetPendingMeetingHint(notif.LaunchAppHint, 45);
                }

                island.SetAssistantState(
                    "card",
                    notif.Title,
                    notif.SpokenText,
                    silentMeetingDnd ? (notif.Subtext + " · 会议静默").Trim(' ', '·') : notif.Subtext,
                    0,
                    silentMeetingDnd ? 10000 : 20000,
                    micOwned,
                    notif.ConfirmId,
                    notif.Actions,
                    silentMeetingDnd);

                if (!silentMeetingDnd)
                {
                    if (settings.EnableSoundEffects)
                        VoiceService.PlayChime(false);

                    if (settings.ReadPrivateAloud) SpeakPrivate(notif.SpokenText);
                    else SpeakSafe("有一条新的提醒，请在本机查看。", DynamicToneResolver.Resolve(settings, "calm", RouteChannel.LocalFastPath, "reminder.notify", "", notif.SpokenText, DateTime.Now));
                }
            }

            // 后台轮询助手卡片按钮点击结果（如“打开腾讯会议 / 稍后 5 分钟 / 忽略”）
            if (!String.IsNullOrWhiteSpace(notif.ConfirmId) && notif.Actions != null && notif.Actions.Count > 0)
            {
                Task.Factory.StartNew(delegate { PollReminderCardAction(notif); });
            }
        }

        private void PollReminderCardAction(ReminderNotification notif)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(22);
            while (!shuttingDown && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(600);
                ConfirmResultInfo info;
                IslandPipeResponse resp = island.GetConfirmResult(notif.ConfirmId, out info);
                if (resp != null && resp.Ok && info != null &&
                    !String.Equals(info.Status, "pending", StringComparison.OrdinalIgnoreCase))
                {
                    if (!String.IsNullOrWhiteSpace(info.ActionId))
                    {
                        string feedback = reminderScheduler.HandleCardAction(notif, info.ActionId, launcher);
                        if (!String.IsNullOrWhiteSpace(feedback))
                        {
                            island.SetAssistantState("card", notif.Title, feedback, "", 0, 4000, currentMode == "voice", "", null, true);
                        }
                    }
                    break;
                }
            }
        }

    }
}
