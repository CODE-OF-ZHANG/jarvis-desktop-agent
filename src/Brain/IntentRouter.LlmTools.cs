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
        internal static bool ShouldEnableSafeActionTools(string userText)
        {
            if (String.IsNullOrWhiteSpace(userText)) return false;
            if (L2ActionParser.IsNegated(userText) || L2ActionParser.IsInquiry(userText)) return false;
            string forbidden;
            if (HighRiskActionGuard.IsForbiddenText(userText, out forbidden)) return false;
            if (AssistantPaths.RestrictedName(userText)) return false;

            // 一般知识问答（如「为什么天空是蓝色」「明天上海会下雨吗」）严禁放开动作工具；
            // 仅当用户表达明确桌面/声音/播控/专注/窗口/应用/提醒相关模糊意图时才按需开放安全 L1 动作工具。
            return Regex.IsMatch(userText,
                @"太吵|太响|太轻|听不见|静音|声音|音量|切歌|换首歌|放首歌|听歌|音乐|专注|番茄钟|窗口|最大化|最小化|还原|居中|放左边|放右边|放大|缩小|拖动|拖拽|移动|挪|移到|左上角|右上角|左下角|右下角|副屏|主屏|坐标|打开|打不开|启动|开一下|叫出来|切到|点开|关掉|关闭|收起|帮我记|提醒|软件列表|装了哪些",
                RegexOptions.IgnoreCase);
        }

        private RouteResult RunLlmSmartPath(string userText, string apiKey, Action<string, string> onSpokenSentence, CancellationToken cancellationToken)
        {
            DateTime now = nowLocalProvider();
            List<LlmChatMessage> snapshotHistory = GetRecentHistorySnapshot();
            List<LlmToolDefinition> tools = BuildL1Tools();
            bool allowActionTools = ShouldEnableSafeActionTools(userText);
            if (!allowActionTools)
            {
                // 一般问答严禁模型自行发起操作（守住 StandaloneTests 边界）
                tools.RemoveAll(delegate (LlmToolDefinition t)
                {
                    return t.Name == "control_desktop" || t.Name == "add_reminder" ||
                           t.Name == "open_app" || t.Name == "window_control" || t.Name == "close_app_gentle";
                });
            }

            string contextHint = shortContext.BuildSafePromptHint(GetNowUtc());
            Func<LlmToolCall, string> execTool = delegate (LlmToolCall call)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!tools.Exists(delegate (LlmToolDefinition t) { return t.Name == call.Name; }))
                    return serializer.Serialize(new { ok = false, error = "blocked" });
                return ExecuteL1Tool(call, now);
            };

            LlmChatResult chat = (onSpokenSentence != null || cancellationToken.CanBeCanceled)
                ? brain.ChatWithToolsStreaming(
                    settings, apiKey, userText, snapshotHistory, tools, execTool,
                    now, allowActionTools, contextHint, onSpokenSentence, cancellationToken)
                : brain.ChatWithTools(
                    settings, apiKey, userText, snapshotHistory, tools, execTool,
                    now, allowActionTools, contextHint);

            if (String.IsNullOrWhiteSpace(chat.ReplyText))
                return null;

            AppendHistory(userText, chat.ReplyText);
            return new RouteResult
            {
                Channel = RouteChannel.LlmSmartPath,
                IntentName = chat.ToolCallsUsed.Count > 0 ? ("llm." + String.Join(",", chat.ToolCallsUsed.ToArray())) : "llm.chat",
                CardTitle = "贾维斯",
                CardSubtext = chat.ToolCallsUsed.Count > 0 ? ("工具：" + String.Join(" / ", chat.ToolCallsUsed.ToArray())) : chat.Model,
                ReplyEmotion = chat.Emotion,
                ReplyText = chat.ReplyText,
                UsedStreaming = chat.UsedStreaming,
                StreamingFallback = chat.StreamingFallback,
                FirstSentenceLatencyMs = chat.FirstSentenceLatencyMs,
                ToolsUsed = chat.ToolCallsUsed
            };
        }

        private List<LlmToolDefinition> BuildL1Tools()
        {
            List<LlmToolDefinition> list = new List<LlmToolDefinition>();

            list.Add(new LlmToolDefinition
            {
                Name = "get_weather",
                Description = "查询高德天气。默认查用户配置的常驻城市并使用共享缓存；传入其他城市名时临时查询且不改默认城市。",
                ParametersSchema = new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties",
                        new Dictionary<string, object>
                        {
                            { "city", new Dictionary<string, object> { { "type", "string" }, { "description", "城市名，留空则查默认城市" } } },
                            { "day", new Dictionary<string, object> { { "type", "string" }, { "description", "today | tomorrow | day_after | forecast" } } }
                        }
                    }
                }
            });

            list.Add(new LlmToolDefinition
            {
                Name = "list_todos",
                Description = "查询今天和近期未完成的待办事项与会议提醒列表。",
                ParametersSchema = new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties",
                        new Dictionary<string, object>
                        {
                            { "include_completed", new Dictionary<string, object> { { "type", "boolean" }, { "description", "是否包含已完成项" } } }
                        }
                    }
                }
            });

            list.Add(new LlmToolDefinition
            {
                Name = "add_reminder",
                Description = "新增一条本地待办或会议定时提醒（只允许新增，不可删除旧任务）。",
                ParametersSchema = new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties",
                        new Dictionary<string, object>
                        {
                            { "title", new Dictionary<string, object> { { "type", "string" }, { "description", "提醒标题" } } },
                            { "due_time_iso", new Dictionary<string, object> { { "type", "string" }, { "description", "本地到期时间 yyyy-MM-ddTHH:mm:ss（可选）" } } },
                            { "delay_minutes", new Dictionary<string, object> { { "type", "integer" }, { "description", "多少分钟后提醒（可选）" } } },
                            { "kind", new Dictionary<string, object> { { "type", "string" }, { "description", "todo 或 meeting" } } },
                            { "app_to_open", new Dictionary<string, object> { { "type", "string" }, { "description", "会议建议启动的白名单软件，如腾讯会议" } } }
                        }
                    },
                    { "required", new[] { "title" } }
                }
            });

            list.Add(new LlmToolDefinition
            {
                Name = "get_calendar_info",
                Description = "查询离线公历、星期、农历、节气与指定节日倒计时。",
                ParametersSchema = new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties",
                        new Dictionary<string, object>
                        {
                            { "holiday", new Dictionary<string, object> { { "type", "string" }, { "description", "可选节日名称，如春节、国庆" } } }
                        }
                    }
                }
            });

            list.Add(new LlmToolDefinition
            {
                Name = "get_desktop_status",
                Description = "查询当前媒体播放、系统音量、专注状态与当前连续久坐分钟数。",
                ParametersSchema = new Dictionary<string, object>
                {
                    { "type", "object" },
                    { "properties", new Dictionary<string, object>() }
                }
            });

            list.Add(new LlmToolDefinition
            {
                Name = "get_pc_health",
                Description = "按需只读查询本机电脑运行状态：CPU、内存占用、磁盘剩余空间、网络状态、高内存运行中应用和可读取的显卡温度。",
                ParametersSchema = new Dictionary<string, object>
                {
                    { "type", "object" },
                    { "properties", new Dictionary<string, object>() }
                }
            });

            list.Add(new LlmToolDefinition
            {
                Name = "get_lume_info",
                Description = "只读查询本机 Lume 桌面美化软件的当前主题、已开启组件与样式（时钟/日历/灵动岛/Dock/黄历/音乐）、Lume 倒数日与 Lume 待办。",
                ParametersSchema = new Dictionary<string, object>
                {
                    { "type", "object" },
                    { "properties", new Dictionary<string, object>() }
                }
            });

            list.Add(new LlmToolDefinition
            {
                Name = "control_desktop",
                Description = "执行受限 L1 桌面控制：media_play/media_pause/media_next/media_prev/audio_mute/audio_unmute/volume_up/volume_down/volume_set/focus_start/launch_app。",
                ParametersSchema = new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties",
                        new Dictionary<string, object>
                        {
                            { "action", new Dictionary<string, object> { { "type", "string" }, { "description", "动作名" } } },
                            { "value", new Dictionary<string, object> { { "type", "string" }, { "description", "可选参数（如分钟数、音量百分比或白名单软件名）" } } }
                        }
                    },
                    { "required", new[] { "action" } }
                }
            });

            list.Add(new LlmToolDefinition
            {
                Name = "open_app",
                Description = "打开或从系统托盘安全唤起指定白名单桌面应用（如微信、QQ、Chrome、VS Code、QQ音乐、记事本等），严禁启动 Lume、旧桌面组件或命令行脚本。",
                ParametersSchema = new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties",
                        new Dictionary<string, object>
                        {
                            { "app", new Dictionary<string, object> { { "type", "string" }, { "description", "白名单应用名称，如 微信、QQ、Chrome" } } }
                        }
                    },
                    { "required", new[] { "app" } }
                }
            });

            list.Add(new LlmToolDefinition
            {
                Name = "window_control",
                Description = "安全调整或拖动普通白名单应用窗口：支持 maximize/minimize/restore/snap_left/snap_right/snap_top/snap_bottom/center/grow/shrink/move_left/move_right/move_up/move_down/corner_tl/corner_tr/corner_bl/corner_br/next_screen/primary_screen/move_to/resize/undo，严禁操作 Lume 或系统进程。",
                ParametersSchema = new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties",
                        new Dictionary<string, object>
                        {
                            { "app", new Dictionary<string, object> { { "type", "string" }, { "description", "目标白名单应用名" } } },
                            { "operation", new Dictionary<string, object> { { "type", "string" }, { "description", "操作类型" } } },
                            { "x", new Dictionary<string, object> { { "type", "integer" }, { "description", "可选：像素距离、目标 X 坐标或目标宽度" } } },
                            { "y", new Dictionary<string, object> { { "type", "integer" }, { "description", "可选：目标 Y 坐标或目标高度" } } }
                        }
                    },
                    { "required", new[] { "operation" } }
                }
            });

            list.Add(new LlmToolDefinition
            {
                Name = "close_app_gentle",
                Description = "温和关闭指定白名单应用的可见主窗口（仅发 WM_CLOSE，绝不强杀，严禁关闭 Lume/旧组件/系统进程）。",
                ParametersSchema = new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties",
                        new Dictionary<string, object>
                        {
                            { "app", new Dictionary<string, object> { { "type", "string" }, { "description", "目标白名单应用名" } } }
                        }
                    },
                    { "required", new[] { "app" } }
                }
            });

            list.Add(new LlmToolDefinition
            {
                Name = "list_installed_apps",
                Description = "按类别列出本机白名单内已安装的应用名（不含敏感路径）：music/chat/browser/dev/office/meeting/all。",
                ParametersSchema = new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties",
                        new Dictionary<string, object>
                        {
                            { "category", new Dictionary<string, object> { { "type", "string" }, { "description", "类别名或 all" } } }
                        }
                    }
                }
            });

            return list;
        }

        private string ExecuteL1Tool(LlmToolCall call, DateTime nowLocal)
        {
            string name = (call.Name ?? "").Trim().ToLowerInvariant();
            if (name == "get_weather")
            {
                string city = call.GetStringArg("city");
                string day = call.GetStringArg("day");
                string amapKey = settingsStore != null ? settingsStore.ResolveAmapApiKey() : "";
                WeatherQueryResult w = weatherClient != null
                    ? weatherClient.QueryWeather(settings, amapKey, city, day, false, false)
                    : new WeatherQueryResult { Success = false, ErrorMessage = "天气服务未初始化" };
                return serializer.Serialize(new Dictionary<string, object>
                {
                    { "ok", w.Success },
                    { "city", w.City },
                    { "isDefaultCity", w.IsDefaultCity },
                    { "fromCache", w.FromCache },
                    { "offlineFallback", w.OfflineFallback },
                    { "updatedAt", w.UpdatedAtLocal },
                    { "summary", w.SpokenSummary },
                    { "error", w.ErrorMessage }
                });
            }

            if (name == "list_todos")
            {
                bool includeDone = call.GetBoolArg("include_completed", false);
                List<ReminderItem> items = reminderScheduler != null
                    ? reminderScheduler.Store.ListItems(includeDone)
                    : new List<ReminderItem>();
                LumeSnapshot snap = lumeReader.ReadSnapshot(nowLocal);
                return serializer.Serialize(new { ok = true, jarvis = items.Count,
                    lume = includeDone ? snap.Todos.Count : snap.Pending.Count, lumeState = snap.TodoStatus });
            }

            if (name == "get_lume_info")
            {
                LumeSnapshot snap = lumeReader != null ? lumeReader.ReadSnapshot(nowLocal) : new LumeSnapshot();
                return serializer.Serialize(new Dictionary<string, object>
                {
                    { "ok", snap.Available },
                    { "uiTheme", snap.UiTheme },
                    { "components", snap.Components },
                    { "countdownDays", snap.Countdown != null && snap.Countdown.TargetDate.HasValue ? (int?)snap.Countdown.DaysRemaining : null },
                    { "clockStyle", snap.ClockStyle },
                    { "clockStyles", snap.ClockAvailableStyles },
                    { "calendarTheme", snap.CalendarTheme },
                    { "islandMaterial", snap.DynamicIslandMaterial },
                    { "todoCount", snap.Pending.Count }
                });
            }

            if (name == "add_reminder")
            {
                string title = call.GetStringArg("title");
                string dueIso = call.GetStringArg("due_time_iso");
                int delayMin = call.GetIntArg("delay_minutes", 0);
                string kind = call.GetStringArg("kind");
                string appHint = call.GetStringArg("app_to_open");

                DateTime? due = null;
                DateTime parsed;
                if (!String.IsNullOrWhiteSpace(dueIso) && ReminderScheduler.TryParseLocalTime(dueIso, out parsed))
                    due = parsed;
                else if (delayMin > 0)
                    due = nowLocal.AddMinutes(delayMin);

                if (String.IsNullOrWhiteSpace(kind) && (title.Contains("会") || title.Contains("meeting")))
                    kind = "meeting";

                ReminderItem added = reminderScheduler.Store.AddItem(title, kind, due, appHint, nowLocal);
                return serializer.Serialize(new Dictionary<string, object>
                {
                    { "ok", true },
                    { "id", added.Id },
                    { "kind", added.Kind },
                    { "dueAtLocal", added.DueAtLocal }
                });
            }

            if (name == "get_calendar_info")
            {
                string holiday = call.GetStringArg("holiday");
                string holidayText = "";
                if (!String.IsNullOrWhiteSpace(holiday))
                {
                    string canon;
                    DateTime? dt = OfflineCalendar.GetNextHolidayDate(nowLocal.Date, holiday, out canon);
                    if (dt.HasValue)
                        holidayText = canon + "在" + dt.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "，还有" + (dt.Value - nowLocal.Date).Days + "天";
                }
                return serializer.Serialize(new Dictionary<string, object>
                {
                    { "ok", true },
                    { "summary", OfflineCalendar.GetCalendarSummary(nowLocal) },
                    { "solarTerm", OfflineCalendar.GetSolarTermSummary(nowLocal.Date) },
                    { "nextHoliday", OfflineCalendar.GetNextUpcomingHolidaySummary(nowLocal.Date) },
                    { "requestedHoliday", holidayText }
                });
            }

            if (name == "get_pc_health")
            {
                ISystemStatusProbe probe = SystemStatusProbe ?? NativeSystemStatusProbe.Instance;
                PcStatusSnapshot snap = probe.Capture(nowLocal, true);
                return serializer.Serialize(SystemStatusService.ToToolPayload(snap));
            }

            if (name == "get_desktop_status")
            {
                MediaStateInfo m = null;
                AudioStateInfo a = null;
                FocusStateInfo f = null;
                if (island != null)
                {
                    island.MediaGetState(out m);
                    island.AudioGetState(out a);
                    island.FocusGetState(out f);
                }
                return serializer.Serialize(new Dictionary<string, object>
                {
                    { "ok", true },
                    { "sittingMinutes", reminderScheduler != null ? (reminderScheduler.ActiveContinuousSeconds / 60) : 0 },
                    { "mediaPlaying", m != null && m.IsPlaying },
                    { "volumePercent", a != null ? a.Percent : 0 },
                    { "muted", a != null && a.Muted },
                    { "focusStatus", f != null ? f.Status : "unknown" }
                });
            }

            if (name == "control_desktop")
            {
                string action = call.GetStringArg("action").ToLowerInvariant();
                string value = call.GetStringArg("value");
                string denied;
                if (HighRiskActionGuard.IsForbiddenText(value, out denied) || AssistantPaths.RestrictedName(value) ||
                    (action == "focus_start" && !Regex.IsMatch(value ?? "", @"^\d{0,3}$")))
                    return serializer.Serialize(new { ok = false, error = "blocked" });
                RouteResult r = null;
                if (action == "media_play") r = TryHandleMediaFast("播放音乐");
                else if (action == "media_pause") r = TryHandleMediaFast("暂停音乐");
                else if (action == "media_next") r = TryHandleMediaFast("下一首");
                else if (action == "media_prev") r = TryHandleMediaFast("上一首");
                else if (action == "audio_mute") r = TryHandleAudioFast("静音");
                else if (action == "audio_unmute") r = TryHandleAudioFast("取消静音");
                else if (action == "volume_up") r = TryHandleAudioFast("声音大一点");
                else if (action == "volume_down") r = TryHandleAudioFast("声音小一点");
                else if (action == "volume_set" && Regex.IsMatch(value ?? "", @"^\d{1,3}$")) r = TryHandleAudioFast("音量调到" + value);
                else if (action == "focus_start") r = TryHandleFocusFast("开始专注" + (String.IsNullOrEmpty(value) ? "25" : value) + "分钟");
                else if (action == "launch_app" && !String.IsNullOrEmpty(value)) r = TryHandleAppLaunchFast("打开" + value);

                return serializer.Serialize(new Dictionary<string, object>
                {
                    { "ok", r != null && r.Channel != RouteChannel.SecurityBlocked },
                    { "message", r != null ? r.ReplyText : "不支持的 L1 控制动作" }
                });
            }

            if (name == "open_app")
            {
                string app = call.GetStringArg("app");
                string denied;
                if (String.IsNullOrWhiteSpace(app) || HighRiskActionGuard.IsForbiddenText(app, out denied) ||
                    AssistantPaths.RestrictedName(app))
                    return serializer.Serialize(new { ok = false, error = "blocked" });
                RouteResult r = TryHandleAppLaunchFast("打开 " + app);
                return serializer.Serialize(new
                {
                    ok = r != null && r.Channel != RouteChannel.SecurityBlocked && r.CardSubtext == "白名单启动",
                    message = r != null ? r.ReplyText : "未在白名单中找到该应用"
                });
            }

            if (name == "window_control")
            {
                string app = call.GetStringArg("app");
                string op = call.GetStringArg("operation").ToLowerInvariant();
                int xArg = call.GetIntArg("x", 0);
                int yArg = call.GetIntArg("y", 0);
                if (!String.IsNullOrEmpty(app) && (AssistantPaths.RestrictedName(app) || !WindowSplit.Allowed(app)))
                    return serializer.Serialize(new { ok = false, error = "blocked" });
                string cmdText = "";
                if (op == "undo") cmdText = "撤销窗口调整";
                else if (!String.IsNullOrEmpty(app))
                {
                    if (op == "maximize") cmdText = "把 " + app + " 最大化";
                    else if (op == "minimize") cmdText = "把 " + app + " 最小化";
                    else if (op == "restore") cmdText = "把 " + app + " 还原";
                    else if (op == "snap_left") cmdText = "把 " + app + " 放左边";
                    else if (op == "snap_right") cmdText = "把 " + app + " 放右边";
                    else if (op == "snap_top") cmdText = "把 " + app + " 放上半屏";
                    else if (op == "snap_bottom") cmdText = "把 " + app + " 放下半屏";
                    else if (op == "center") cmdText = "把 " + app + " 居中";
                    else if (op == "grow") cmdText = "把 " + app + " 放大一点";
                    else if (op == "shrink") cmdText = "把 " + app + " 缩小一点";
                    else if (op == "move_left") cmdText = "把 " + app + " 往左移" + (xArg > 0 ? (" " + xArg + " 像素") : "一点");
                    else if (op == "move_right") cmdText = "把 " + app + " 往右移" + (xArg > 0 ? (" " + xArg + " 像素") : "一点");
                    else if (op == "move_up") cmdText = "把 " + app + " 往上移" + (xArg > 0 ? (" " + xArg + " 像素") : "一点");
                    else if (op == "move_down") cmdText = "把 " + app + " 往下移" + (xArg > 0 ? (" " + xArg + " 像素") : "一点");
                    else if (op == "corner_tl") cmdText = "把 " + app + " 放到左上角";
                    else if (op == "corner_tr") cmdText = "把 " + app + " 放到右上角";
                    else if (op == "corner_bl") cmdText = "把 " + app + " 放到左下角";
                    else if (op == "corner_br") cmdText = "把 " + app + " 放到右下角";
                    else if (op == "next_screen") cmdText = "把 " + app + " 移到副屏";
                    else if (op == "primary_screen") cmdText = "把 " + app + " 移到主屏";
                    else if (op == "move_to") cmdText = String.Format("把 {0} 移到坐标 {1} {2}", app, xArg, yArg);
                    else if (op == "resize" && xArg >= 240 && yArg >= 180) cmdText = String.Format("把 {0} 调成 {1}x{2}", app, xArg, yArg);
                }
                if (String.IsNullOrEmpty(cmdText))
                    return serializer.Serialize(new { ok = false, error = "invalid_operation" });
                RouteResult wr = features.TryRoute(cmdText);
                RecordWindowContextIfApplicable(cmdText, wr);
                return serializer.Serialize(new
                {
                    ok = wr != null && wr.Channel != RouteChannel.SecurityBlocked,
                    message = wr != null ? wr.ReplyText : "窗口操作失败"
                });
            }

            if (name == "close_app_gentle")
            {
                string app = call.GetStringArg("app");
                string protReason;
                if (String.IsNullOrWhiteSpace(app) || AssistantPaths.RestrictedName(app) ||
                    AppCloser.IsProtectedTarget(app, "", "", out protReason))
                    return serializer.Serialize(new { ok = false, error = "blocked" });
                RouteResult cr = TryHandleAppCloseFast("关闭 " + app);
                return serializer.Serialize(new
                {
                    ok = cr != null && cr.Channel == RouteChannel.LocalFastPath,
                    message = cr != null ? cr.ReplyText : "未匹配可关闭应用"
                });
            }

            if (name == "list_installed_apps")
            {
                string cat = call.GetStringArg("category").ToLowerInvariant();
                List<string> titles = new List<string>();
                if (launcher != null)
                {
                    List<WhitelistAppEntry> entries = (String.IsNullOrEmpty(cat) || cat == "all")
                        ? launcher.DiscoverWhitelist()
                        : launcher.FindWhitelistByCategory(cat);
                    for (int i = 0; i < entries.Count && titles.Count < 20; i++)
                    {
                        if (!AssistantPaths.RestrictedName(entries[i].Title) && !titles.Contains(entries[i].Title))
                            titles.Add(entries[i].Title);
                    }
                }
                return serializer.Serialize(new { ok = true, category = String.IsNullOrEmpty(cat) ? "all" : cat, apps = titles });
            }

            return serializer.Serialize(new Dictionary<string, object> { { "ok", false }, { "error", "unknown_tool" } });
        }

        private RouteResult TryOfflineFallback(string text, bool offlineOnly)
        {
            DateTime now = nowLocalProvider();

            // 1. 天气查询兜底（支持默认城市共享缓存 & 外地城市）
            if (!text.Contains("提醒我") && !text.Contains("待办") && (text.Contains("天气") || text.Contains("下雨") || text.Contains("下雪") ||
                text.Contains("气温") || text.Contains("温度") || text.Contains("冷不冷") || text.Contains("热不热")))
            {
                string city = ExtractCityFromWeatherQuery(text);
                string dayHint = "today";
                if (text.Contains("后天")) dayHint = "day_after";
                else if (text.Contains("明天") || text.Contains("明日")) dayHint = text.Contains("雨") ? "rain_tomorrow" : "tomorrow";
                else if (text.Contains("未来") || text.Contains("预报")) dayHint = "forecast";

                string amapKey = settingsStore != null ? settingsStore.ResolveAmapApiKey() : "";
                WeatherQueryResult w = weatherClient != null
                    ? weatherClient.QueryWeather(settings, amapKey, city, dayHint, false, offlineOnly)
                    : new WeatherQueryResult { Success = false, SpokenSummary = "天气服务未初始化。" };

                return new RouteResult
                {
                    Channel = RouteChannel.OfflineFallback,
                    IntentName = "weather.fallback",
                    CardTitle = (String.IsNullOrEmpty(w.City) ? settings.DefaultCity : w.City) + "天气",
                    CardSubtext = w.OfflineFallback ? ("离线缓存 · " + w.UpdatedAtLocal) : (w.FromCache ? "共享缓存" : "高德实时"),
                    ReplyText = w.SpokenSummary
                };
            }

            // 2. 创建定时提醒兜底（如“提醒我十分钟后喝水”“提醒我下午三点开会”）
            if (text.Contains("提醒我") || text.StartsWith("提醒", StringComparison.Ordinal))
            {
                if (reminderScheduler != null)
                {
                    DateTime? due;
                    string title;
                    string kind;
                    if (TryParseSimpleReminder(text, now, out due, out title, out kind))
                    {
                        ReminderItem added = reminderScheduler.Store.AddItem(title, kind, due, kind == "meeting" ? "腾讯会议" : "", now);
                        string timeText = due.HasValue ? due.Value.ToString("HH点mm分", CultureInfo.InvariantCulture) : "稍后";
                        return new RouteResult
                        {
                            Channel = RouteChannel.OfflineFallback,
                            IntentName = "reminder.add_fallback",
                            CardTitle = "已设提醒",
                            CardSubtext = timeText + " · " + added.Title,
                            ReplyText = PersonaPick("记下了，" + timeText + "提醒你" + added.Title + "。", "已添加提醒：" + timeText + " " + added.Title + "。")
                        };
                    }
                }
            }

            // 3. 待办查询兜底（如“今天还有什么没做”“待办有哪些”）
            if (text.Contains("待办") || text.Contains("没做") || text.Contains("日程") ||
                text.Contains("提醒列表") || text.Contains("今天有什么事") || text.Contains("今天安排"))
            {
                var result = Local("todo.list_fallback", "待办清单", Briefing.Tasks(now, lumeReader.ReadSnapshot(now), false, false));
                result.Channel = RouteChannel.OfflineFallback;
                return result;
            }

            return new RouteResult
            {
                Channel = RouteChannel.OfflineFallback,
                IntentName = "unmatched_offline",
                CardTitle = "贾维斯（离线）",
                CardSubtext = "本地模式",
                ReplyText = "当前未连接云端大脑，本地可以直接帮你打开软件、控音乐音量专注、查日期天气和待办提醒。"
            };
        }

        public static string ExtractCityFromWeatherQuery(string text)
        {
            if (String.IsNullOrWhiteSpace(text)) return "";
            string s = text.Trim();
            // 去掉常见时间/疑问词前后缀，抽取显式城市名
            Match m = Regex.Match(s, @"(?:今天|明天|明日|后天|查一下|查询|看看)?\s*([\u4e00-\u9fa5]{2,5}?)(?:市)?(?:的)?(?:今天|明天|明日|后天)?(?:天气|会下雨|下雨|下雪|气温|温度|冷不冷|热不热)");
            if (m.Success)
            {
                string cand = m.Groups[1].Value.Trim();
                string[] stopWords = new[] { "今天", "明天", "明日", "后天", "现在", "今天晚上", "外面", "本地", "这里", "最近", "未来", "帮我查", "帮我看", "请问", "一下" };
                for (int i = 0; i < stopWords.Length; i++)
                {
                    if (cand.Equals(stopWords[i], StringComparison.Ordinal) || cand.Contains("帮我") || cand.Contains("请问"))
                        return "";
                }
                if (cand.Length >= 2) return cand;
            }
            return "";
        }

        public static bool TryParseSimpleReminder(string text, DateTime nowLocal, out DateTime? dueLocal, out string title, out string kind)
        {
            dueLocal = null;
            title = "";
            kind = "todo";

            string body = Regex.Replace(text, @"^(?:帮我|请)?提醒我?", "").Trim();
            body = Regex.Replace(body, @"^(.{1,12}后)\s*提醒我", "$1");
            if (String.IsNullOrEmpty(body)) return false;

            // 1. 相对时间：十分钟后 / 半小时后 / 1小时后
            Match rel = Regex.Match(body, @"^(?:过)?([零〇一二两三四五六七八九十百\d半个]+(?:小时|钟头|分钟|分))(?:之)?后\s*(.+)$");
            if (rel.Success)
            {
                int mins;
                if (ChineseNumeralParser.TryParseMinutes(rel.Groups[1].Value, out mins) && mins > 0)
                {
                    dueLocal = nowLocal.AddMinutes(mins);
                    title = rel.Groups[2].Value.Trim('去', '要', '。', '！', ' ');
                }
            }

            // 2. 当天具体时刻：下午三点开会 / 15点30分提交报告 / 明早9点起床
            if (!dueLocal.HasValue)
            {
                Match abs = Regex.Match(body, @"^(明天|明日|今天)?\s*(上午|早上|早晨|中午|下午|晚上|今晚)?\s*([零〇一二两三四五六七八九十\d]{1,3})\s*(?:点|时)(?:半|([零〇一二两三四五六七八九十\d]{1,3})\s*分?)?\s*(.+)$");
                if (abs.Success)
                {
                    int hour;
                    if (ChineseNumeralParser.TryParseInt(abs.Groups[3].Value, out hour) && hour >= 0 && hour <= 23)
                    {
                        string period = abs.Groups[2].Value;
                        if ((period == "下午" || period == "晚上" || period == "今晚") && hour < 12)
                            hour += 12;
                        else if (period == "中午" && hour < 11)
                            hour += 12;

                        int minute = 0;
                        if (abs.Value.Contains("点半") || abs.Value.Contains("时半"))
                            minute = 30;
                        else if (abs.Groups[4].Success && !String.IsNullOrWhiteSpace(abs.Groups[4].Value))
                            ChineseNumeralParser.TryParseInt(abs.Groups[4].Value, out minute);
                        minute = Math.Max(0, Math.Min(59, minute));

                        DateTime baseDay = nowLocal.Date;
                        if (abs.Groups[1].Value == "明天" || abs.Groups[1].Value == "明日")
                            baseDay = baseDay.AddDays(1);
                        DateTime candidate = baseDay.AddHours(hour).AddMinutes(minute);
                        if (candidate <= nowLocal && String.IsNullOrEmpty(abs.Groups[1].Value))
                            candidate = candidate.AddDays(1);

                        dueLocal = candidate;
                        title = abs.Groups[5].Value.Trim('去', '要', '。', '！', ' ');
                    }
                }
            }

            if (String.IsNullOrWhiteSpace(title))
            {
                title = body.Trim('。', '！', ' ');
            }

            if (title.Contains("开会") || title.Contains("会议") || title.Contains("腾讯会议"))
                kind = "meeting";

            return !String.IsNullOrWhiteSpace(title);
        }

    }
}
