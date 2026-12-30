using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace DesktopAssistant
{
    public sealed partial class IntentRouter
    {
        private RouteResult TryHandleActiveSlotCancellation(string text)
        {
            ActiveSlotState slot = shortContext.PeekActiveSlot(GetNowUtc());
            if (slot == null) return null;

            string t = text.Trim().TrimEnd('。', '！', '!', '？', '?', ' ');
            bool wantsStop = Regex.IsMatch(t, @"算了|不听了|不用了|不要了|不选了|算了吧|不开了|取消");
            if (!wantsStop) return null;

            shortContext.ClearSlot();
            if (slot.Kind == SlotKind.AwaitingMusicMood && !String.IsNullOrWhiteSpace(slot.TargetApp) &&
                Regex.IsMatch(t, @"关|收起|退"))
            {
                RouteResult closeRes = TryHandleAppCloseFast("关闭 " + slot.TargetApp);
                string suffix = closeRes != null ? closeRes.ReplyText : ("已关闭 " + slot.TargetApp + " 窗口。");
                return new RouteResult
                {
                    Channel = RouteChannel.LocalFastPath,
                    IntentName = "slot.cancel_and_close",
                    CardTitle = "已取消听歌",
                    CardSubtext = slot.TargetApp,
                    ReplyText = "好，不听了。" + suffix
                };
            }

            return new RouteResult
            {
                Channel = RouteChannel.LocalFastPath,
                IntentName = "slot.cancelled",
                CardTitle = "已取消",
                ReplyText = slot.Kind == SlotKind.AwaitingMusicMood ? "好，那先不听了。" : "好的，已取消选择。"
            };
        }

        private RouteResult TryHandleActiveSlotContinuation(string text, bool allowLlm, bool offlineMode)
        {
            ActiveSlotState slot = shortContext.PeekActiveSlot(GetNowUtc());
            if (slot == null) return null;
            if (L2ActionParser.IsInquiry(text)) return null;

            string t = text.Trim().TrimEnd('。', '！', '!', '？', '?', ' ');
            if (slot.Kind == SlotKind.AwaitingAppChoice || slot.Kind == SlotKind.AwaitingFuzzyAppConfirm)
            {
                string chosen = MatchCandidateFromSlotReply(t, slot.Candidates);
                if (String.IsNullOrEmpty(chosen))
                {
                    // 用户转而问了别的事，自动退出追问态以免卡死后续指令
                    shortContext.ClearSlot();
                    return null;
                }

                shortContext.ClearSlot();
                bool rememberDefault = slot.Category == "music" && Regex.IsMatch(t, @"以后|默认|都用|都开");
                if (rememberDefault && features != null)
                {
                    features.TryHandleNaturalPreferencePhrase("以后听歌默认开 " + chosen);
                }

                RouteResult launchRes = TryHandleAppLaunchFast("打开 " + chosen);
                if (slot.Category == "music" && launchRes != null && launchRes.Channel != RouteChannel.SecurityBlocked)
                {
                    shortContext.SetSlot(SlotKind.AwaitingMusicMood, chosen, "music", null, GetNowUtc());
                    launchRes.WantsFollowUpListen = true;
                    launchRes.ReplyText = (rememberDefault ? ("已记住以后默认用" + chosen + "，") : "") +
                        "已打开" + chosen + "，今天想听什么歌或什么风格？";
                }
                return launchRes;
            }

            if (slot.Kind == SlotKind.AwaitingMusicMood)
            {
                // 追问期间直接说「关了吧」「关掉」立即收起音乐窗口并退出追问
                if (Regex.IsMatch(t, @"^(?:请|帮我)?(?:把它?)?(?:关了|关掉|关闭|收起)(?:吧|一下)?$"))
                {
                    shortContext.ClearSlot();
                    RouteResult closeRes = TryHandleAppCloseFast("关闭 " + slot.TargetApp);
                    return closeRes ?? Local("slot.music_closed", "已关闭", "已为你收起 " + slot.TargetApp + "。");
                }

                // 追问期间微调音量/播控（如「声音太大了」「小声一点」），保持追问态不打断
                if (Regex.IsMatch(t, @"声音|音量|大声|小声|静音|暂停|下一首|上一首"))
                {
                    RouteResult audioAdj = TryHandleAudioFast(t) ?? TryHandleMediaFast(t);
                    if (audioAdj != null)
                    {
                        audioAdj.WantsFollowUpListen = true;
                        return audioAdj;
                    }
                }

                // 用户明确切换做别的事（如打开/关闭其他应用、查天气/时间/待办）时退出追问让主路由处理
                if (AppLauncher.IsLaunchPhrase(t) || WindowSplit.IsCommand(t) ||
                    Regex.IsMatch(t, @"天气|下雨|几点|星期几|农历|待办|提醒|专注|Lume", RegexOptions.IgnoreCase))
                {
                    shortContext.ClearSlot();
                    return null;
                }

                shortContext.ClearSlot();
                string appLabel = String.IsNullOrWhiteSpace(slot.TargetApp) ? "音乐软件" : slot.TargetApp;
                string searchQ = MusicSearchCoordinator.BuildSearchQueryFromMood(t);
                string emo = MusicSearchCoordinator.InferMusicEmotion(t);
                if (offlineMode)
                {
                    return new RouteResult
                    {
                        Channel = RouteChannel.LocalFastPath,
                        IntentName = "music.mood_selected",
                        CardTitle = "音乐推荐 · " + appLabel,
                        CardSubtext = "离线模式 · 请手动点播",
                        ReplyEmotion = emo,
                        ReplyText = String.Format("收到，想听「{0}」。当前为离线模式，未启动云端视觉搜播，{1}已为你打开，可直接在搜索栏点播。", t, appLabel)
                    };
                }
                return new RouteResult
                {
                    Channel = RouteChannel.MusicSearchAction,
                    IntentName = "music.mood_selected",
                    CardTitle = "窗口隔离搜播 · " + appLabel,
                    CardSubtext = searchQ,
                    ReplyEmotion = emo,
                    MusicRequest = new MusicSearchRequest
                    {
                        RawCommand = text,
                        TargetApp = appLabel,
                        SearchQuery = searchQ,
                        Mood = t,
                        ReplyEmotion = emo
                    },
                    ReplyText = String.Format("收到，准备在 {0} 窗口内为你搜索播放「{1}」。", appLabel, searchQ)
                };
            }

            return null;
        }

        private static string MatchCandidateFromSlotReply(string reply, List<string> candidates)
        {
            if (String.IsNullOrWhiteSpace(reply) || candidates == null || candidates.Count == 0)
                return "";
            if (Regex.IsMatch(reply, @"第一个|第1个|前一个|^1$")) return candidates[0];
            if (candidates.Count >= 2 && Regex.IsMatch(reply, @"第二个|第2个|后一个|^2$")) return candidates[1];
            if (candidates.Count >= 3 && Regex.IsMatch(reply, @"第三个|第3个|^3$")) return candidates[2];
            if (candidates.Count >= 4 && Regex.IsMatch(reply, @"第四个|第4个|^4$")) return candidates[3];

            string normReply = reply.Replace(" ", "").ToLowerInvariant();
            string pyReply = WhitelistFuzzyMatcher.ToPinyinKey(reply);
            for (int i = 0; i < candidates.Count; i++)
            {
                string cand = candidates[i];
                string normCand = cand.Replace(" ", "").ToLowerInvariant();
                if (normReply.Contains(normCand) || normCand.Contains(normReply))
                    return cand;
                string pyCand = WhitelistFuzzyMatcher.ToPinyinKey(cand);
                if (!String.IsNullOrEmpty(pyCand) && !String.IsNullOrEmpty(pyReply) &&
                    (pyReply.Contains(pyCand) || pyCand.Contains(pyReply)))
                    return cand;
            }
            return "";
        }

        private RouteResult TryHandleSafeCompoundFast(string text, Action<string> onEffectCompleted, CancellationToken cancellationToken)
        {
            List<string> steps;
            bool blocked;
            string blockReason;
            if (!SceneAndCompoundPlanner.TrySplitAndValidateCompound(text, out steps, out blocked, out blockReason))
                return null;

            if (blocked)
            {
                return new RouteResult
                {
                    Channel = RouteChannel.SecurityBlocked,
                    IntentName = "security.block_compound",
                    CardTitle = "安全拦截",
                    CardSubtext = "复合指令整句校验",
                    ReplyEmotion = "serious",
                    ReplyText = blockReason
                };
            }

            List<string> replies = new List<string>();
            for (int i = 0; i < steps.Count; i++)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return BuildCancelledResult(replies);
                }

                string step = steps[i];
                string rewritten, resolvedApp;
                if (shortContext.TryResolveCoreference(step, GetNowUtc(), out rewritten, out resolvedApp))
                    step = rewritten;

                RouteResult sub = ExecuteSingleSafeAtomicStep(step);
                if (sub != null && sub.Channel == RouteChannel.SecurityBlocked)
                {
                    return sub;
                }
                if (sub != null && !String.IsNullOrWhiteSpace(sub.ReplyText))
                {
                    string effectText = sub.ReplyText.TrimEnd('。');
                    replies.Add(effectText);
                    if (onEffectCompleted != null)
                    {
                        try { onEffectCompleted(effectText); } catch { }
                    }
                }
                if (cancellationToken.IsCancellationRequested)
                {
                    return BuildCancelledResult(replies);
                }
            }

            if (replies.Count == 0) return null;
            return new RouteResult
            {
                Channel = RouteChannel.LocalFastPath,
                IntentName = "compound.executed",
                CardTitle = "复合指令完成",
                CardSubtext = steps.Count + " 项动作",
                ReplyText = String.Join("；", replies.ToArray()) + "。",
                CompletedEffects = replies
            };
        }

        private RouteResult ExecuteSingleSafeAtomicStep(string step)
        {
            if (WindowSplit.IsCommand(step))
            {
                RouteResult wr = features.TryRoute(step);
                if (wr != null)
                {
                    RecordWindowContextIfApplicable(step, wr);
                    return wr;
                }
            }
            RouteResult r = TryHandleFocusFast(step) ?? TryHandleAudioFast(step) ?? TryHandleMediaFast(step);
            if (r != null) return r;
            if (AppLauncher.IsLaunchPhrase(step)) return TryHandleAppLaunchFast(step);
            RouteResult closeRes = TryHandleAppCloseFast(step);
            if (closeRes != null && closeRes.Channel != RouteChannel.AppCloseConfirm) return closeRes;
            return null;
        }

        private RouteResult TryHandleSystemStatusFast(string text)
        {
            string requestedDrive;
            PcStatusQueryKind kind = SystemStatusService.ParseQuery(text, out requestedDrive);
            if (kind == PcStatusQueryKind.None) return null;

            bool includeGpu = kind == PcStatusQueryKind.GpuTemp || kind == PcStatusQueryKind.Overview || kind == PcStatusQueryKind.DiagnosticLag;
            ISystemStatusProbe probe = SystemStatusProbe ?? NativeSystemStatusProbe.Instance;
            PcStatusSnapshot snap = probe.Capture(nowLocalProvider(), includeGpu);
            string reply = SystemStatusService.FormatReply(snap, kind, requestedDrive);
            string spoken = SystemStatusService.FormatSpokenReply(snap, kind, requestedDrive);

            string title = kind == PcStatusQueryKind.DiskSpace ? "磁盘剩余空间" :
                kind == PcStatusQueryKind.DiagnosticLag ? "电脑卡顿诊断" :
                kind == PcStatusQueryKind.GpuTemp ? "显卡温度" :
                kind == PcStatusQueryKind.Network ? "网络状态" :
                kind == PcStatusQueryKind.CpuMemory ? "CPU 与内存" :
                kind == PcStatusQueryKind.RunningApps ? "运行中应用" : "电脑运行状态";

            return new RouteResult
            {
                Channel = RouteChannel.LocalFastPath,
                IntentName = "system.status",
                CardTitle = title,
                CardSubtext = "Windows 本机只读采样",
                ReplyText = reply,
                SpokenText = spoken
            };
        }

        private RouteResult TryHandleWebSearchFast(string text, bool allowLlm, bool offlineMode, Action<string, string> progress)
        {
            string query;
            if (!WebSearchService.TryParseWebSearchQuery(text, out query)) return null;

            WebSearchService svc = new WebSearchService(WebSearchTransport ?? HttpWebSearchTransport.Instance, brain);
            string apiKey = allowLlm && !offlineMode && settingsStore != null ? settingsStore.ResolveMiniMaxApiKey() : "";
            WebSearchOutcome outcome = svc.SearchAndSynthesize(
                query, settings, apiKey, allowLlm, offlineMode, nowLocalProvider(), progress);

            return new RouteResult
            {
                Channel = outcome.SensitiveBlocked ? RouteChannel.SecurityBlocked :
                          outcome.OfflineBlocked ? RouteChannel.OfflineFallback : RouteChannel.LocalFastPath,
                IntentName = "web.search",
                CardTitle = outcome.SensitiveBlocked || outcome.OfflineBlocked ? "联网搜索" : "联网搜索 · " + query,
                CardSubtext = outcome.Subtext,
                ReplyEmotion = outcome.SensitiveBlocked ? "serious" : "calm",
                ReplyText = outcome.ReplyText,
                SpokenText = outcome.SpokenSummary
            };
        }

        private RouteResult TryHandleSceneFast(string text, bool offlineMode, Action<string> onEffectCompleted, CancellationToken cancellationToken)
        {
            string musicMoodHint;
            JarvisSceneKind kind = SceneAndCompoundPlanner.DetectScene(text, out musicMoodHint);
            if (kind == JarvisSceneKind.None) return null;

            if (kind == JarvisSceneKind.CodingWork)
            {
                List<string> done = new List<string>();
                Action<string> recordDone = delegate (string eff)
                {
                    done.Add(eff);
                    if (onEffectCompleted != null) { try { onEffectCompleted(eff); } catch { } }
                };
                if (launcher != null)
                {
                    if (cancellationToken.IsCancellationRequested) return BuildCancelledResult(done);
                    List<WhitelistAppEntry> devs = launcher.FindWhitelistByCategory("dev");
                    if (devs.Count > 0)
                    {
                        AppLaunchResult rDev = launcher.LaunchByQuery("打开 " + devs[0].Title, false, customAppStarter);
                        if (rDev.Success) { recordDone("已打开 " + devs[0].Title); shortContext.RecordApp(devs[0].Title, "dev", "open", GetNowUtc()); }
                    }
                    if (cancellationToken.IsCancellationRequested) return BuildCancelledResult(done);
                    List<WhitelistAppEntry> browsers = launcher.FindWhitelistByCategory("browser");
                    if (browsers.Count > 0)
                    {
                        AppLaunchResult rBr = launcher.LaunchByQuery("打开 " + browsers[0].Title, false, customAppStarter);
                        if (rBr.Success) recordDone("已打开 " + browsers[0].Title);
                    }
                }
                if (cancellationToken.IsCancellationRequested) return BuildCancelledResult(done);
                if (island != null)
                {
                    if (island.AudioSetVolume(25).Ok) recordDone("音量调至 25%");
                    if (cancellationToken.IsCancellationRequested) return BuildCancelledResult(done);
                    FocusStateInfo fSt;
                    if (!island.FocusGetState(out fSt).Ok || fSt == null || fSt.Status != "running")
                    {
                        if (island.FocusStart(25).Ok) recordDone("已开启 25 分钟专注");
                    }
                }
                string stylePref = features != null ? features.TryReadPreference("写代码音乐偏好") : "";
                string summary = done.Count > 0 ? String.Join("，", done.ToArray()) + "。" : "已为你切换至专注编程状态。";
                if (!String.IsNullOrEmpty(stylePref))
                    summary += "（记得你写代码爱听" + stylePref + "，需要的话随时叫我放歌。）";
                return new RouteResult
                {
                    Channel = RouteChannel.LocalFastPath,
                    IntentName = "scene.coding",
                    CardTitle = "写代码模式",
                    CardSubtext = "专注工作",
                    ReplyEmotion = "calm",
                    ReplyText = summary,
                    CompletedEffects = done
                };
            }

            if (kind == JarvisSceneKind.Meeting)
            {
                List<string> done = new List<string>();
                Action<string> recordDone = delegate (string eff)
                {
                    done.Add(eff);
                    if (onEffectCompleted != null) { try { onEffectCompleted(eff); } catch { } }
                };
                if (launcher != null)
                {
                    if (cancellationToken.IsCancellationRequested) return BuildCancelledResult(done);
                    List<WhitelistAppEntry> meetings = launcher.FindWhitelistByCategory("meeting");
                    if (meetings.Count > 0)
                    {
                        AppLaunchResult rMtg = launcher.LaunchByQuery("打开 " + meetings[0].Title, false, customAppStarter);
                        if (rMtg.Success) { recordDone("已打开 " + meetings[0].Title); shortContext.RecordApp(meetings[0].Title, "meeting", "open", GetNowUtc()); }
                    }
                }
                if (cancellationToken.IsCancellationRequested) return BuildCancelledResult(done);
                if (island != null)
                {
                    island.AudioSetMute(false);
                    if (island.AudioSetVolume(50).Ok) recordDone("音量调至 50%");
                }
                if (cancellationToken.IsCancellationRequested) return BuildCancelledResult(done);
                meetingDndUntilUtc = GetNowUtc().AddMinutes(60);
                recordDone("已开启 60 分钟会议静默免打扰");
                return new RouteResult
                {
                    Channel = RouteChannel.LocalFastPath,
                    IntentName = "scene.meeting",
                    CardTitle = "会议模式",
                    CardSubtext = "普通提醒静默",
                    ReplyEmotion = "calm",
                    ReplyText = String.Join("，", done.ToArray()) + "。",
                    CompletedEffects = done
                };
            }

            if (kind == JarvisSceneKind.RelaxBreak)
            {
                List<string> done = new List<string>();
                Action<string> recordDone = delegate (string eff)
                {
                    done.Add(eff);
                    if (onEffectCompleted != null) { try { onEffectCompleted(eff); } catch { } }
                };
                IAppCloseBackend closeBackend = AppCloseBackend ?? NativeAppCloseBackend.Instance;
                foreach (string workApp in new[] { "VS Code", "记事本" })
                {
                    if (cancellationToken.IsCancellationRequested) return BuildCancelledResult(done);
                    AppCloseRequest req = AppCloser.ResolveRequest("关闭 " + workApp, AppCloseTier.GentleCloseWindow, workApp, launcher);
                    if (req != null && !req.IsProtected && closeBackend != null)
                    {
                        var vis = closeBackend.FindVisibleMainWindows(req.ProcessNames);
                        if (vis != null && vis.Count == 1)
                        {
                            AppCloseResult cr = AppCloser.ExecuteGentleClose(req, closeBackend);
                            if (cr.Success) recordDone("已温和收起 " + req.DisplayName);
                        }
                    }
                }

                if (cancellationToken.IsCancellationRequested) return BuildCancelledResult(done);
                string openedMusic = TryOpenPreferredOrUniqueMusicApp();
                if (!String.IsNullOrEmpty(openedMusic))
                {
                    recordDone("已打开 " + openedMusic);
                    shortContext.SetSlot(SlotKind.AwaitingMusicMood, openedMusic, "music", null, GetNowUtc());
                    return new RouteResult
                    {
                        Channel = RouteChannel.LocalFastPath,
                        IntentName = "scene.relax",
                        CardTitle = "休息模式",
                        CardSubtext = openedMusic,
                        ReplyEmotion = "happy",
                        WantsFollowUpListen = true,
                        ReplyText = String.Join("，", done.ToArray()) + "，辛苦了，想听点什么歌放松一下？",
                        CompletedEffects = done
                    };
                }

                return new RouteResult
                {
                    Channel = RouteChannel.LocalFastPath,
                    IntentName = "scene.relax",
                    CardTitle = "休息模式",
                    CardSubtext = "放松片刻",
                    ReplyEmotion = "happy",
                    ReplyText = (done.Count > 0 ? String.Join("，", done.ToArray()) + "。" : "") + "辛苦了，先离开屏幕放松几分钟吧。",
                    CompletedEffects = done
                };
            }

            if (kind == JarvisSceneKind.MusicDiscovery)
            {
                return HandleMusicDiscoveryIntent(musicMoodHint, text, offlineMode);
            }

            return null;
        }

        private string TryOpenPreferredOrUniqueMusicApp()
        {
            if (launcher == null) return "";
            string prefApp = features != null ? features.TryReadPreference("默认音乐软件") : "";
            if (!String.IsNullOrEmpty(prefApp) && !AssistantPaths.RestrictedName(prefApp))
            {
                AppLaunchResult rPref = launcher.LaunchByQuery("打开 " + prefApp, false, customAppStarter);
                if (rPref.Success && rPref.Entry != null)
                {
                    shortContext.RecordApp(rPref.Entry.Title, "music", "open", GetNowUtc());
                    return rPref.Entry.Title;
                }
            }
            List<WhitelistAppEntry> players = launcher.FindWhitelistByCategory("music");
            if (players.Count == 1)
            {
                AppLaunchResult rOnly = launcher.LaunchByQuery("打开 " + players[0].Title, false, customAppStarter);
                if (rOnly.Success && rOnly.Entry != null)
                {
                    shortContext.RecordApp(rOnly.Entry.Title, "music", "open", GetNowUtc());
                    return rOnly.Entry.Title;
                }
            }
            return "";
        }

        private RouteResult HandleMusicDiscoveryIntent(string moodHint, string rawText, bool offlineMode)
        {
            if (launcher != null)
            {
                string prefApp = features != null ? features.TryReadPreference("默认音乐软件") : "";
                if (!String.IsNullOrEmpty(prefApp) && !AssistantPaths.RestrictedName(prefApp))
                {
                    AppLaunchResult rPref = launcher.LaunchByQuery("打开 " + prefApp, false, customAppStarter);
                    if (rPref.Success && rPref.Entry != null)
                    {
                        shortContext.RecordApp(rPref.Entry.Title, "music", "open", GetNowUtc());
                        if (String.IsNullOrWhiteSpace(moodHint))
                        {
                            shortContext.SetSlot(SlotKind.AwaitingMusicMood, rPref.Entry.Title, "music", null, GetNowUtc());
                            return new RouteResult
                            {
                                Channel = RouteChannel.LocalFastPath,
                                IntentName = "music.open_and_ask",
                                CardTitle = "听歌 · " + rPref.Entry.Title,
                                CardSubtext = "偏好默认播放器",
                                WantsFollowUpListen = true,
                                ReplyText = "已按你的习惯打开" + rPref.Entry.Title + "，今天想听什么歌或什么风格？"
                            };
                        }
                        return BuildMoodLaunchResult(rPref.Entry.Title, moodHint, rawText, offlineMode);
                    }
                    if (rPref.Entry != null)
                    {
                        return Local("music.open_failed", "打开 " + rPref.Entry.Title, rPref.Message);
                    }
                }

                List<WhitelistAppEntry> players = launcher.FindWhitelistByCategory("music");
                if (players.Count == 1)
                {
                    AppLaunchResult rOne = launcher.LaunchByQuery("打开 " + players[0].Title, false, customAppStarter);
                    if (rOne.Success && rOne.Entry != null)
                    {
                        shortContext.RecordApp(rOne.Entry.Title, "music", "open", GetNowUtc());
                        if (String.IsNullOrWhiteSpace(moodHint))
                        {
                            shortContext.SetSlot(SlotKind.AwaitingMusicMood, rOne.Entry.Title, "music", null, GetNowUtc());
                            return new RouteResult
                            {
                                Channel = RouteChannel.LocalFastPath,
                                IntentName = "music.open_and_ask",
                                CardTitle = "听歌 · " + rOne.Entry.Title,
                                CardSubtext = "已打开音乐软件",
                                WantsFollowUpListen = true,
                                ReplyText = "已为你打开" + rOne.Entry.Title + "，今天想听什么歌或什么风格？"
                            };
                        }
                        return BuildMoodLaunchResult(rOne.Entry.Title, moodHint, rawText, offlineMode);
                    }
                    return Local("music.open_failed", "打开 " + players[0].Title,
                        String.IsNullOrWhiteSpace(rOne.Message) ? ("未能打开 " + players[0].Title + "，请先从托盘点开它后再试。") : rOne.Message);
                }
                else if (players.Count > 1)
                {
                    List<string> names = new List<string>();
                    for (int i = 0; i < players.Count && i < 4; i++) names.Add(players[i].Title);
                    shortContext.SetSlot(SlotKind.AwaitingAppChoice, "", "music", names, GetNowUtc());
                    return new RouteResult
                    {
                        Channel = RouteChannel.LocalFastPath,
                        IntentName = "music.choose_app",
                        CardTitle = "选择音乐软件",
                        CardSubtext = "检测到多个播放器",
                        WantsFollowUpListen = true,
                        ReplyText = "你电脑上装了" + String.Join("、", names.ToArray()) + "，想打开哪一个？（也可以说「以后听歌默认开 " + names[0] + "」）"
                    };
                }
            }

            // 未发现音乐白名单应用时，退回到 SMTC 尝试恢复播放
            IslandPipeResponse mediaRes = island != null ? island.MediaPlay() : IslandPipeResponse.Fail("island_offline");
            if (mediaRes != null && mediaRes.Ok)
            {
                return BuildMediaResult("media.play", "播放音乐", mediaRes, "已为你恢复当前音乐播放。");
            }
            return Local("music.not_found", "未找到音乐软件", "暂未在白名单中找到已安装的音乐软件，请先安装或告诉我具体软件名。");
        }

        private static RouteResult BuildMoodLaunchResult(string appTitle, string moodHint, string rawText, bool offlineMode)
        {
            string searchQ = MusicSearchCoordinator.BuildSearchQueryFromMood(moodHint);
            string emo = MusicSearchCoordinator.InferMusicEmotion(moodHint);
            if (offlineMode)
            {
                return new RouteResult
                {
                    Channel = RouteChannel.LocalFastPath,
                    IntentName = "music.open_with_mood",
                    CardTitle = "听歌 · " + appTitle,
                    CardSubtext = "离线模式 · 请手动点播",
                    ReplyEmotion = emo,
                    ReplyText = "已为你打开" + appTitle + "，当前处于离线模式，未启动云端视觉搜播，请在窗口中搜索「" + searchQ + "」。"
                };
            }
            return new RouteResult
            {
                Channel = RouteChannel.MusicSearchAction,
                IntentName = "music.open_with_mood",
                CardTitle = "窗口隔离搜播 · " + appTitle,
                CardSubtext = searchQ,
                ReplyEmotion = emo,
                MusicRequest = new MusicSearchRequest
                {
                    RawCommand = rawText,
                    TargetApp = appTitle,
                    SearchQuery = searchQ,
                    Mood = moodHint,
                    ReplyEmotion = emo
                },
                ReplyText = "已为你打开" + appTitle + "，准备在隔离窗口内搜索播放「" + searchQ + "」。"
            };
        }

        private RouteResult TryDetectL2Notice(string text)
        {
            bool isScreenExplain =
                (text.Contains("屏幕") && (text.Contains("看看") || text.Contains("看下") || text.Contains("看一下") ||
                    text.Contains("解释") || text.Contains("画圈") || text.Contains("按钮") || text.Contains("翻译") ||
                    text.Contains("是什么") || text.Contains("啥意思") || text.Contains("什么意思") || text.Contains("指的"))) ||
                text.Contains("解释一下这个按钮") || text.Contains("解释这个按钮") || text.Contains("这个按钮是什么") ||
                text.Contains("解释一下这段英文") || text.Contains("这段英文什么意思") || text.Contains("这段外语什么意思") ||
                text.Contains("看看这个报错") || text.Contains("这个报错怎么回事") || text.Contains("鼠标指的");

            if (isScreenExplain)
            {
                if (!settings.EnableL2ScreenExplain)
                {
                    return new RouteResult
                    {
                        Channel = RouteChannel.L2Notice,
                        IntentName = "l2a.disabled",
                        CardTitle = "L2-A 按需看屏已关闭",
                        CardSubtext = "未截取屏幕",
                        ReplyText = "L2-A 按需看屏讲解当前已在设置中关闭，如需使用请在托盘菜单开启。"
                    };
                }

                return new RouteResult
                {
                    Channel = RouteChannel.L2ScreenExplain,
                    IntentName = "l2a.screen_explain",
                    CardTitle = "L2-A 按需看屏",
                    CardSubtext = "正在查看当前屏幕…",
                    ScreenQuestion = text,
                    ReplyText = ""
                };
            }

            L2ActionRequest sendReq;
            if (L2ActionParser.TryParseSendMessage(text, out sendReq))
            {
                string riskReason;
                ActionRiskLevel risk = HighRiskActionGuard.Classify(sendReq, out riskReason);
                if (risk == ActionRiskLevel.Forbidden)
                {
                    return new RouteResult
                    {
                        Channel = RouteChannel.SecurityBlocked,
                        IntentName = "l2b.forbidden",
                        CardTitle = "安全拦截",
                        CardSubtext = "高危禁区",
                        ReplyText = "安全拦截：" + riskReason
                    };
                }

                if (!settings.EnableL2ActionAgent)
                {
                    return new RouteResult
                    {
                        Channel = RouteChannel.L2Notice,
                        IntentName = "l2b.disabled",
                        CardTitle = "L2-B 代操作已关闭",
                        CardSubtext = "未执行任何操作",
                        ReplyText = "L2-B 跨软件代操作当前处于关闭状态，请在托盘菜单开启后再试。"
                    };
                }

                return new RouteResult
                {
                    Channel = RouteChannel.L2ActionRequest,
                    IntentName = "l2b.send_message",
                    CardTitle = "L2-B 草稿准备",
                    CardSubtext = sendReq.TargetApp + " → " + sendReq.Recipient,
                    ActionRequest = sendReq,
                    ReplyText = ""
                };
            }

            if (Regex.IsMatch(text, @"发\s*(?:微信|WeChat|QQ)|发消息给|帮我给", RegexOptions.IgnoreCase) &&
                (text.Contains("说") || text.Contains("发")))
            {
                return new RouteResult
                {
                    Channel = RouteChannel.L2Notice,
                    IntentName = "l2b.incomplete_args",
                    CardTitle = "L2-B 跨软件代操作",
                    CardSubtext = "需明确收件人与正文",
                    ReplyText = "请说清楚要发给谁、用什么软件以及具体内容，例如「帮我给张三发微信说我晚十分钟到」。"
                };
            }

            L2ActionRequest directReq;
            if (L2ActionParser.TryParseDirectDesktopTask(text, out directReq))
            {
                string riskReason;
                ActionRiskLevel risk = HighRiskActionGuard.Classify(directReq, out riskReason);
                if (risk == ActionRiskLevel.Forbidden)
                {
                    return new RouteResult
                    {
                        Channel = RouteChannel.SecurityBlocked,
                        IntentName = "l2b.forbidden",
                        CardTitle = "安全拦截",
                        CardSubtext = "高危禁区",
                        ReplyText = "安全拦截：" + riskReason
                    };
                }

                if (!settings.EnableL2ActionAgent)
                {
                    return new RouteResult
                    {
                        Channel = RouteChannel.L2Notice,
                        IntentName = "l2b.disabled",
                        CardTitle = "L2-B 代操作已关闭",
                        CardSubtext = "未执行任何操作",
                        ReplyText = "L2-B 跨软件与 Lume 代操作当前处于关闭状态，请在托盘菜单开启后再试。"
                    };
                }

                return new RouteResult
                {
                    Channel = RouteChannel.L2ActionRequest,
                    IntentName = directReq.ActionType == "lume_control" ? "l2b.lume_control" : "l2b.ui_workflow",
                    CardTitle = directReq.ActionType == "lume_control" ? "Lume 界面操控" : "Freefall 桌面操作",
                    CardSubtext = directReq.ExecutionMode == "background" ? "后台模式（不占鼠标）" : "视觉驱动（动鼠标暂停 / Esc×2 急停）",
                    ActionRequest = directReq,
                    ReplyText = directReq.ActionType == "lume_control" ? "Lume 默认只读。请打开 Lume 设置，选择" +
                        directReq.Component + "，再调整开关或选择所需样式。未执行操作。" : ""
                };
            }

            return null;
        }

    }
}
