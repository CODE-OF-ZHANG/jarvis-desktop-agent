using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DesktopAssistant
{
    public sealed partial class IntentRouter
    {
        private RouteResult TryLocalFastPath(string text)
        {
            string norm = text.Trim('。', '！', '!', '？', '?', '，', ',', ' ');

            // A. 人设一键切换
            if ((norm.Contains("切换") || norm.Contains("换成") || norm.Contains("改用") || norm.Contains("恢复")) &&
                (norm.Contains("干练") || norm.Contains("标准管家") || norm.Contains("正常语气") || norm.Contains("正经")))
            {
                settings.Persona = "butler";
                if (settingsStore != null) { try { settingsStore.Save(settings); } catch { } }
                return new RouteResult
                {
                    Channel = RouteChannel.LocalFastPath,
                    IntentName = "persona.butler",
                    CardTitle = "人设已切换",
                    CardSubtext = "标准干练管家",
                    ReplyText = "已切换为标准干练管家模式，后续我会保持简洁沉稳的回复风格。"
                };
            }
            if ((norm.Contains("切换") || norm.Contains("换成") || norm.Contains("改用") || norm.Contains("恢复")) &&
                (norm.Contains("富江") || norm.Contains("冷艳") || norm.Contains("慵懒")))
            {
                settings.Persona = "tomie";
                if (settingsStore != null) { try { settingsStore.Save(settings); } catch { } }
                return new RouteResult
                {
                    Channel = RouteChannel.LocalFastPath,
                    IntentName = "persona.tomie",
                    CardTitle = "人设已切换",
                    CardSubtext = "富江冷艳管家",
                    ReplyText = "还是更喜欢我原本的样子吗？行吧，那我就按平时的口吻陪你。"
                };
            }

            // B. 专注控制（支持 R1 的 1–180 分钟）
            RouteResult focusRes = TryHandleFocusFast(norm);
            if (focusRes != null) return focusRes;

            // C. 系统音量 / 静音控制
            RouteResult audioRes = TryHandleAudioFast(norm);
            if (audioRes != null) return audioRes;

            // D. 音乐播控
            RouteResult mediaRes = TryHandleMediaFast(norm);
            if (mediaRes != null) return mediaRes;

            // D2. Lume 明文数据只读快查（毫秒级、零鼠标占用、不修改 Lume 文件）
            RouteResult lumeRes = TryHandleLumeFast(norm);
            if (lumeRes != null) return lumeRes;

            // E. 离线日期 / 星期 / 时间 / 农历 / 节假日 / 二十四节气
            RouteResult calRes = TryHandleCalendarFast(norm);
            if (calRes != null) return calRes;

            // F. 白名单应用启动（只启动不读数据）
            RouteResult launchRes = TryHandleAppLaunchFast(norm);
            if (launchRes != null) return launchRes;

            // G. 白名单应用关闭与安全退出（排在停止/否定/询问/专注/静音/Lume 组件之后）
            RouteResult closeRes = TryHandleAppCloseFast(text);
            if (closeRes != null) return closeRes;

            return null;
        }

        private RouteResult TryHandleAppHotkeyConfig(string text)
        {
            if (String.IsNullOrWhiteSpace(text) || !Regex.IsMatch(text, @"热键|快捷键"))
                return null;

            string cleaned = text.Trim().TrimEnd('。', '！', '!', '？', '?', ' ');
            if (Regex.IsMatch(cleaned, @"^(?:查看|列出)?(?:所有)?(?:应用)?(?:唤起|打开|启动)?(?:热键|快捷键)$"))
            {
                if (settings.AppHotkeys == null || settings.AppHotkeys.Count == 0)
                    return Local("app.hotkey_list", "应用唤起热键", "当前未配置任何应用唤起热键。可说「记住 QQ 的唤起热键是 Ctrl+Alt+Z」进行登记。");
                List<string> lines = new List<string>();
                foreach (KeyValuePair<string, string> kv in settings.AppHotkeys)
                    lines.Add(kv.Key + "：" + kv.Value);
                return Local("app.hotkey_list", "应用唤起热键", "已登记的应用唤起热键：\r\n" + String.Join("\r\n", lines.ToArray()));
            }

            Match queryMatch = Regex.Match(cleaned, @"^(?<app>[\p{L}\p{N} ._-]{1,24}?)\s*(?:的)?(?:唤起|打开|启动)?(?:热键|快捷键)(?:是什么|是多少)$");
            if (queryMatch.Success)
            {
                string app = queryMatch.Groups["app"].Value.Trim();
                string found = AppLauncher.ResolveConfiguredAppHotkey(settings, app);
                return Local("app.hotkey_query", "应用唤起热键",
                    String.IsNullOrEmpty(found)
                        ? ("尚未登记 " + app + " 的唤起热键。可说「记住 " + app + " 的唤起热键是 Ctrl+Alt+Z」。")
                        : (app + " 的唤起热键为 " + found + "。"));
            }

            if (L2ActionParser.IsInquiry(text)) return null;

            Match clearMatch = Regex.Match(cleaned, @"^(?:请|帮我)?(?:忘记|清除|删除|取消)\s*(?<app>[\p{L}\p{N} ._-]{1,24}?)\s*(?:的)?(?:唤起|打开|启动|应用)?(?:热键|快捷键)$");
            if (clearMatch.Success)
            {
                string app = clearMatch.Groups["app"].Value.Trim();
                string removedKey = RemoveConfiguredHotkey(app);
                if (removedKey != null)
                {
                    if (settingsStore != null) { try { settingsStore.Save(settings); } catch { } }
                    return Local("app.hotkey_clear", "应用唤起热键", "已清除 " + removedKey + " 的唤起热键。");
                }
                return Local("app.hotkey_clear", "应用唤起热键", "未找到已登记的 " + app + " 唤起热键。");
            }

            Match setMatch = Regex.Match(cleaned,
                @"^(?:请|帮我)?(?:记住|设置|登记|把|将)\s*(?<app>[\p{L}\p{N} ._-]{1,24}?)\s*(?:的)?(?:唤起|打开|启动|应用)?(?:热键|快捷键)\s*(?:是|为|设为|设置成|改成|改为|=|：|:)\s*(?<hk>[A-Za-z0-9+\s]+)$",
                RegexOptions.IgnoreCase);
            if (!setMatch.Success) return null;

            string targetApp = setMatch.Groups["app"].Value.Trim();
            string rawHotkey = Regex.Replace(setMatch.Groups["hk"].Value.Trim(), @"\s*\+\s*", "+");
            rawHotkey = Regex.Replace(rawHotkey, @"\s+", "+");

            if (AssistantPaths.RestrictedName(targetApp))
            {
                return new RouteResult
                {
                    Channel = RouteChannel.SecurityBlocked,
                    IntentName = "security.block_hotkey",
                    CardTitle = "安全拦截",
                    ReplyText = "禁止为受保护组件或旧桌面模块登记唤起热键。"
                };
            }

            uint mods, vk;
            if (!GlobalHotkeyMonitor.ParseHotkey(rawHotkey, out mods, out vk) || (mods & ~0x4000u) == 0 || vk == 0)
            {
                return Local("app.hotkey_invalid", "热键格式无效", "热键格式无效，请包含至少一个修饰键（如 Ctrl+Alt+Z）。");
            }

            if (WindowActivator.IsSameHotkeyAsAny(mods & ~0x4000u, vk, new[] { settings.Hotkey, settings.TextHotkey, settings.ScreenExplainHotkey }))
            {
                return Local("app.hotkey_conflict", "热键冲突", "该热键与贾维斯自身热键冲突，请更换组合键。");
            }

            string canonicalApp = targetApp;
            if (WindowActivator.IsWeChatPersonalName(targetApp)) canonicalApp = "微信";
            else if (WindowActivator.IsQqPersonalName(targetApp)) canonicalApp = "QQ";
            else if (WindowActivator.IsTimName(targetApp)) canonicalApp = "TIM";

            string formattedHotkey = FormatHotkeyCanonical(mods & ~0x4000u, vk);
            if (settings.AppHotkeys == null)
                settings.AppHotkeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            settings.AppHotkeys[canonicalApp] = formattedHotkey;
            if (settingsStore != null) { try { settingsStore.Save(settings); } catch { } }
            if (launcher != null) launcher.BindSettings(settings);

            return Local("app.hotkey_set", "应用唤起热键", "已记住 " + canonicalApp + " 的唤起热键为 " + formattedHotkey + "，后续打开将优先通过该热键秒开。");
        }

        private string RemoveConfiguredHotkey(string app)
        {
            if (settings.AppHotkeys == null || settings.AppHotkeys.Count == 0) return null;
            string hitKey = null;
            foreach (string k in settings.AppHotkeys.Keys)
            {
                if (String.Equals(k, app, StringComparison.OrdinalIgnoreCase) ||
                    (WindowActivator.IsWeChatPersonalName(app) && WindowActivator.IsWeChatPersonalName(k)) ||
                    (WindowActivator.IsQqPersonalName(app) && WindowActivator.IsQqPersonalName(k)) ||
                    (WindowActivator.IsTimName(app) && WindowActivator.IsTimName(k)))
                {
                    hitKey = k;
                    break;
                }
            }
            if (hitKey != null) settings.AppHotkeys.Remove(hitKey);
            return hitKey;
        }

        private static string FormatHotkeyCanonical(uint coreMods, uint vk)
        {
            List<string> parts = new List<string>(5);
            if ((coreMods & 0x0002u) != 0) parts.Add("Ctrl");
            if ((coreMods & 0x0001u) != 0) parts.Add("Alt");
            if ((coreMods & 0x0004u) != 0) parts.Add("Shift");
            if ((coreMods & 0x0008u) != 0) parts.Add("Win");
            parts.Add(((System.Windows.Forms.Keys)vk).ToString());
            return String.Join("+", parts.ToArray());
        }

        private RouteResult TryHandleAppCloseFast(string rawText)
        {
            AppCloseTier tier;
            string target;
            if (!AppCloseParser.TryParse(rawText, out tier, out target))
                return null;

            AppCloseRequest req = AppCloser.ResolveRequest(rawText, tier, target, launcher);
            if (req.IsProtected)
            {
                return new RouteResult
                {
                    Channel = RouteChannel.SecurityBlocked,
                    IntentName = "security.block_protected_close",
                    CardTitle = "安全拦截",
                    CardSubtext = "受保护进程",
                    ReplyText = req.ProtectedReason
                };
            }

            if (!req.WhitelistMatched)
            {
                return new RouteResult
                {
                    Channel = RouteChannel.LocalFastPath,
                    IntentName = "app.close_unmatched",
                    CardTitle = "应用关闭",
                    CardSubtext = "未匹配白名单",
                    ReplyText = "未在白名单应用中找到可关闭的「" + target + "」，未执行关闭操作。"
                };
            }

            if (tier == AppCloseTier.GentleCloseWindow)
            {
                AppCloseResult closeRes = AppCloser.ExecuteGentleClose(req, AppCloseBackend);
                if (closeRes.Success)
                {
                    shortContext.RecordApp(req.DisplayName, AppCategoryClassifier.ClassifyText(req.DisplayName), "close", GetNowUtc());
                }
                return new RouteResult
                {
                    Channel = closeRes.Blocked ? RouteChannel.SecurityBlocked : RouteChannel.LocalFastPath,
                    IntentName = "app.close",
                    CardTitle = "关闭 " + req.DisplayName,
                    CardSubtext = closeRes.Success ? "温和关窗 (WM_CLOSE)" : (closeRes.AmbiguousWindowCount > 1 ? "多窗口需确认" : "未关闭"),
                    ReplyText = closeRes.Message
                };
            }

            // 档位 2：彻底退出（编辑器/办公文档拒绝静默强杀；其余交由常驻协调器弹 15 秒确认卡）
            if (req.IsEditorOrOffice)
            {
                return new RouteResult
                {
                    Channel = RouteChannel.SecurityBlocked,
                    IntentName = "app.force_quit_blocked_editor",
                    CardTitle = "防丢稿保护",
                    CardSubtext = req.DisplayName,
                    ReplyText = req.DisplayName + " 属于编辑器或办公文档软件，为防止丢失未保存文档，已拒绝强制结束进程。请先保存文档，或说「关闭 " + req.DisplayName + "」温和关闭窗口。"
                };
            }

            return new RouteResult
            {
                Channel = RouteChannel.AppCloseConfirm,
                IntentName = "app.force_quit",
                CardTitle = "确认彻底退出 · " + req.DisplayName,
                CardSubtext = "15 秒二次确认",
                CloseRequest = req,
                ReplyText = "彻底退出 " + req.DisplayName + " 需要通过 15 秒确认卡二次确认。"
            };
        }

        private RouteResult TryHandleFocusFast(string text)
        {
            if (!text.Contains("专注") && !text.Contains("番茄钟"))
                return null;

            if (text.Contains("暂停"))
            {
                IslandPipeResponse r = island != null ? island.FocusPause() : IslandPipeResponse.Fail("island_offline");
                return new RouteResult
                {
                    Channel = RouteChannel.LocalFastPath,
                    IntentName = "focus.pause",
                    CardTitle = "专注控制",
                    CardSubtext = r.Ok ? "已暂停" : r.Error,
                    ReplyText = r.Ok ? PersonaPick("专注先帮你按暂停了，别偷懒太久。", "已暂停当前专注计时。") : FormatIslandError(r.Error, "专注")
                };
            }
            if (text.Contains("继续") || text.Contains("恢复"))
            {
                IslandPipeResponse r = island != null ? island.FocusResume() : IslandPipeResponse.Fail("island_offline");
                return new RouteResult
                {
                    Channel = RouteChannel.LocalFastPath,
                    IntentName = "focus.resume",
                    CardTitle = "专注控制",
                    CardSubtext = r.Ok ? "已继续" : r.Error,
                    ReplyText = r.Ok ? PersonaPick("好了，专注继续。", "已恢复专注计时。") : FormatIslandError(r.Error, "专注")
                };
            }
            if (text.Contains("结束") || text.Contains("取消") || text.Contains("重置") || text.Contains("停止") || text.Contains("退出"))
            {
                IslandPipeResponse r = island != null ? island.FocusReset() : IslandPipeResponse.Fail("island_offline");
                return new RouteResult
                {
                    Channel = RouteChannel.LocalFastPath,
                    IntentName = "focus.reset",
                    CardTitle = "专注控制",
                    CardSubtext = r.Ok ? "已结束" : r.Error,
                    ReplyText = r.Ok ? PersonaPick("行，这轮专注就到这里吧。", "已结束并重置专注计时。") : FormatIslandError(r.Error, "专注")
                };
            }
            if (text.Contains("还剩") || text.Contains("剩余") || text.Contains("状态") || text.Contains("多久"))
            {
                FocusStateInfo st = null;
                IslandPipeResponse r = island != null ? island.FocusGetState(out st) : IslandPipeResponse.Fail("island_offline");
                if (!r.Ok)
                {
                    return new RouteResult
                    {
                        Channel = RouteChannel.LocalFastPath,
                        IntentName = "focus.status",
                        CardTitle = "专注状态",
                        ReplyText = FormatIslandError(r.Error, "专注")
                    };
                }
                int remMin = (int)Math.Ceiling(st.RemainingMs / 60000.0);
                string reply = st.Status == "running"
                    ? ("当前专注正在进行，还剩大约" + Math.Max(1, remMin) + "分钟。")
                    : (st.Status == "paused" ? ("专注已暂停，剩余" + Math.Max(1, remMin) + "分钟。") : "当前没有进行中的专注计时。");
                return new RouteResult
                {
                    Channel = RouteChannel.LocalFastPath,
                    IntentName = "focus.status",
                    CardTitle = "专注状态",
                    CardSubtext = st.Status,
                    ReplyText = reply
                };
            }

            if (text.Contains("开始") || text.Contains("开启") || text.Contains("启动") ||
                text.Contains("分钟") || text.Contains("小时") || text.Contains("番茄钟"))
            {
                int minutes;
                bool hasExplicit = ChineseNumeralParser.TryParseMinutes(text, out minutes);
                if (!hasExplicit)
                {
                    // 兜底捕获“专注30”这类省略单位的写法
                    int rawNum;
                    if (ChineseNumeralParser.TryParseInt(text, out rawNum))
                    {
                        minutes = rawNum;
                        hasExplicit = true;
                    }
                    else
                    {
                        minutes = 25;
                    }
                }

                if (minutes < 1 || minutes > 180)
                {
                    return new RouteResult
                    {
                        Channel = RouteChannel.LocalFastPath,
                        IntentName = "focus.invalid_minutes",
                        CardTitle = "专注时长无效",
                        CardSubtext = "支持 1–180 分钟",
                        ReplyText = "专注时长需要在 1 到 180 分钟之间，你重新说一个合理的时间吧。"
                    };
                }

                IslandPipeResponse r = island != null ? island.FocusStart(minutes) : IslandPipeResponse.Fail("island_offline");
                return new RouteResult
                {
                    Channel = RouteChannel.LocalFastPath,
                    IntentName = "focus.start",
                    CardTitle = r.Ok ? "专注已开始" : "未开始专注",
                    CardSubtext = minutes + " 分钟",
                    ReplyText = r.Ok
                        ? PersonaPick("好了，已为你开启" + minutes + "分钟专注，这期间别分心。", "已开始" + minutes + "分钟专注计时。")
                        : FormatIslandError(r.Error, "专注")
                };
            }

            return null;
        }

        private RouteResult TryHandleAudioFast(string text)
        {
            bool mentionsAudio = text.Contains("声音") || text.Contains("音量") || text.Contains("静音") ||
                text == "大声点" || text == "小声点" || text == "大声一点" || text == "小声一点";
            if (!mentionsAudio) return null;

            if (Regex.IsMatch(text, "多少|几成|当前|状态|静音了吗|静音吗|^音量$|查.*音量"))
            {
                AudioStateInfo state = null;
                var status = island == null ? IslandPipeResponse.Fail("island_offline") : island.AudioGetState(out state);
                return Local("audio.status", "系统音量", status.Ok && state != null ?
                    "音量 " + state.Percent + "%" + (state.Muted ? "，已静音。" : "，未静音。") : FormatIslandError(status.Error, "音量"));
            }

            if (text.Contains("取消静音") || text.Contains("解除静音") || text.Contains("恢复声音") ||
                text.Contains("打开声音") || text.Contains("不静音") ||
                Regex.IsMatch(text, "(?:声音|音量)(?:打开|开启|恢复)"))
            {
                IslandPipeResponse r = island != null ? island.AudioSetMute(false) : IslandPipeResponse.Fail("island_offline");
                bool rapid;
                int turn = shortContext.NextTurnNumber(GetNowUtc(), out rapid);
                return new RouteResult
                {
                    Channel = RouteChannel.LocalFastPath,
                    IntentName = "audio.unmute",
                    CardTitle = "音量控制",
                    CardSubtext = "已取消静音",
                    ReplyText = r.Ok ? DynamicToneResolver.PickNaturalAck(settings.Persona, "audio_unmute", "", nowLocalProvider(), turn, rapid) : FormatIslandError(r.Error, "音量")
                };
            }

            if (text.Contains("静音") || text.Contains("关掉声音") || text.Contains("关闭声音") || text.Contains("别出声") ||
                Regex.IsMatch(text, "(?:声音|音量)(?:关掉|关闭|关了)"))
            {
                IslandPipeResponse r = island != null ? island.AudioSetMute(true) : IslandPipeResponse.Fail("island_offline");
                bool rapid;
                int turn = shortContext.NextTurnNumber(GetNowUtc(), out rapid);
                return new RouteResult
                {
                    Channel = RouteChannel.LocalFastPath,
                    IntentName = "audio.mute",
                    CardTitle = "音量控制",
                    CardSubtext = "已静音",
                    ReplyText = r.Ok ? DynamicToneResolver.PickNaturalAck(settings.Persona, "audio_mute", "", nowLocalProvider(), turn, rapid) : FormatIslandError(r.Error, "音量")
                };
            }

            if (text.Contains("调到") || text.Contains("设成") || text.Contains("设为") ||
                text.Contains("设置成") || text.Contains("百分之"))
            {
                int pct;
                if (ChineseNumeralParser.TryParseInt(text.Replace("百分之", ""), out pct))
                {
                    pct = Math.Max(0, Math.Min(100, pct));
                    IslandPipeResponse r = island != null ? island.AudioSetVolume(pct) : IslandPipeResponse.Fail("island_offline");
                    return new RouteResult
                    {
                        Channel = RouteChannel.LocalFastPath,
                        IntentName = "audio.set",
                        CardTitle = "音量控制",
                        CardSubtext = pct + "%",
                        ReplyText = r.Ok ? ("音量已调到百分之" + pct + "。") : FormatIslandError(r.Error, "音量")
                    };
                }
            }

            if (text.Contains("大一点") || text.Contains("大点") || text.Contains("调大") ||
                text.Contains("调高") || text.Contains("高一点") || text.Contains("加") || text.Contains("大声"))
            {
                string withoutVague = text.Replace("一点点", "").Replace("一点", "").Replace("一些", "").Replace("一下", "");
                int delta;
                if (!ChineseNumeralParser.TryParseInt(withoutVague, out delta) || delta <= 0 || delta > 50)
                    delta = 10;
                IslandPipeResponse r = island != null ? island.AudioVolumeDelta(delta) : IslandPipeResponse.Fail("island_offline");
                return new RouteResult
                {
                    Channel = RouteChannel.LocalFastPath,
                    IntentName = "audio.up",
                    CardTitle = "音量调大",
                    CardSubtext = "+" + delta + "%",
                    ReplyText = r.Ok ? PersonaPick("帮你调大了一点。", "已调大音量。") : FormatIslandError(r.Error, "音量")
                };
            }

            if (text.Contains("小一点") || text.Contains("小点") || text.Contains("调小") ||
                text.Contains("调低") || text.Contains("低一点") || text.Contains("减") || text.Contains("小声"))
            {
                string withoutVague = text.Replace("一点点", "").Replace("一点", "").Replace("一些", "").Replace("一下", "");
                int delta;
                if (!ChineseNumeralParser.TryParseInt(withoutVague, out delta) || delta <= 0 || delta > 50)
                    delta = 10;
                IslandPipeResponse r = island != null ? island.AudioVolumeDelta(-delta) : IslandPipeResponse.Fail("island_offline");
                return new RouteResult
                {
                    Channel = RouteChannel.LocalFastPath,
                    IntentName = "audio.down",
                    CardTitle = "音量调小",
                    CardSubtext = "-" + delta + "%",
                    ReplyText = r.Ok ? PersonaPick("已经调轻了一些。", "已调小音量。") : FormatIslandError(r.Error, "音量")
                };
            }

            return null;
        }

        private RouteResult TryHandleMediaFast(string text)
        {
            if (text.Contains("下一首") || text.Contains("下首歌") || text.Contains("切歌") || text.Contains("换一首") || text.Contains("换首歌"))
            {
                IslandPipeResponse r = island != null ? island.MediaNext() : IslandPipeResponse.Fail("island_offline");
                bool rapid;
                int turn = shortContext.NextTurnNumber(GetNowUtc(), out rapid);
                return BuildMediaResult("media.next", "下一首", r, DynamicToneResolver.PickNaturalAck(settings.Persona, "media_next", "", nowLocalProvider(), turn, rapid));
            }

            if (text.Contains("上一首") || text.Contains("上首歌") || text.Contains("前一首"))
            {
                IslandPipeResponse r = island != null ? island.MediaPrev() : IslandPipeResponse.Fail("island_offline");
                bool rapid;
                int turn = shortContext.NextTurnNumber(GetNowUtc(), out rapid);
                return BuildMediaResult("media.prev", "上一首", r, DynamicToneResolver.PickNaturalAck(settings.Persona, "media_prev", "", nowLocalProvider(), turn, rapid));
            }

            if (text == "暂停" || text.Contains("暂停音乐") || text.Contains("暂停播放") ||
                text.Contains("停止播放") || text.Contains("停止音乐") || text.Contains("别放了"))
            {
                IslandPipeResponse r = island != null ? island.MediaPause() : IslandPipeResponse.Fail("island_offline");
                bool rapid;
                int turn = shortContext.NextTurnNumber(GetNowUtc(), out rapid);
                return BuildMediaResult("media.pause", "暂停播放", r, DynamicToneResolver.PickNaturalAck(settings.Persona, "media_pause", "", nowLocalProvider(), turn, rapid));
            }

            if (text == "播放" || text == "继续播放" || text.Contains("播放音乐") ||
                text.Contains("开始播放") || text.Contains("继续听歌") || text == "放歌")
            {
                IslandPipeResponse r = island != null ? island.MediaPlay() : IslandPipeResponse.Fail("island_offline");
                bool rapid;
                int turn = shortContext.NextTurnNumber(GetNowUtc(), out rapid);
                return BuildMediaResult("media.play", "播放音乐", r, DynamicToneResolver.PickNaturalAck(settings.Persona, "media_play", "", nowLocalProvider(), turn, rapid));
            }

            if (text.Contains("播放暂停") || text.Contains("切换播放"))
            {
                IslandPipeResponse r = island != null ? island.MediaPlayPause() : IslandPipeResponse.Fail("island_offline");
                return BuildMediaResult("media.playPause", "播控切换", r, "已切换播放状态。");
            }

            if ((text.Contains("什么歌") || text.Contains("哪首歌") || text.Contains("正在放")) &&
                (text.Contains("歌") || text.Contains("音乐") || text.Contains("放")))
            {
                MediaStateInfo m = null;
                IslandPipeResponse r = island != null ? island.MediaGetState(out m) : IslandPipeResponse.Fail("island_offline");
                if (!r.Ok)
                    return BuildMediaResult("media.state", "当前曲目", r, "");
                if (!m.HasSession || String.IsNullOrWhiteSpace(m.Title))
                {
                    return new RouteResult
                    {
                        Channel = RouteChannel.LocalFastPath,
                        IntentName = "media.state",
                        CardTitle = "当前曲目",
                        ReplyText = "目前没有正在播放的音乐会话。"
                    };
                }
                string artist = String.IsNullOrWhiteSpace(m.Artist) ? "" : ("，" + m.Artist + "唱的");
                return new RouteResult
                {
                    Channel = RouteChannel.LocalFastPath,
                    IntentName = "media.state",
                    CardTitle = m.Title,
                    CardSubtext = m.Source,
                    ReplyText = "现在放的是《" + m.Title + "》" + artist + "。"
                };
            }

            return null;
        }

        private RouteResult BuildMediaResult(string intentName, string title, IslandPipeResponse r, string okReply)
        {
            return new RouteResult
            {
                Channel = RouteChannel.LocalFastPath,
                IntentName = intentName,
                CardTitle = title,
                CardSubtext = r.Ok ? "已完成" : r.Error,
                ReplyText = r.Ok ? okReply : FormatIslandError(r.Error, "音乐")
            };
        }

        private RouteResult TryHandleLumeFast(string text)
        {
            if (lumeReader == null || String.IsNullOrWhiteSpace(text)) return null;
            string lower = text.ToLowerInvariant();
            DateTime now = nowLocalProvider();

            bool mentionsLume = lower.Contains("lume");
            bool asksCountdown = text.Contains("倒数日") && (mentionsLume || text.Contains("桌面") || text.Contains("组件"));
            if (asksCountdown)
            {
                string reply = lumeReader.BuildCountdownSummary(now);
                return new RouteResult
                {
                    Channel = RouteChannel.LocalFastPath,
                    IntentName = "lume.countdown",
                    CardTitle = "Lume 倒数日",
                    CardSubtext = "只读本地数据",
                    ReplyText = reply
                };
            }

            if (mentionsLume && (text.Contains("待办") || lower.Contains("todo")))
                return Local("lume.todos", "Lume 待办", Briefing.Tasks(now, lumeReader.ReadSnapshot(now), false, true));
            if (text.Contains("时钟") && Regex.IsMatch(text, "样式|风格|换成|可选|下载"))
            {
                var snap = lumeReader.ReadSnapshot(now, false);
                return Local("lume.styles", "时钟样式", "当前 " + (snap.ClockStyle.Length == 0 ? "未知" : snap.ClockStyle) +
                    "。本地配置 " + (snap.ClockAvailableStyles.Count == 0 ? "不可用" : String.Join("、", snap.ClockAvailableStyles)) +
                    "。在线列表未查询。");
            }
            if (mentionsLume && Regex.IsMatch(lower, "组件|主题|样式|状态|时钟|灵动岛|dock|哪些|菜单栏|日历|天气|性能|频谱|黄历"))
                return Local("lume.status", "Lume 桌面状态", lumeReader.BuildStatusSummary(lumeReader.ReadSnapshot(now, false)));
            return null;
        }

        private RouteResult TryHandleCalendarFast(string text)
        {
            DateTime now = nowLocalProvider();

            // 节气查询（须置于“下一个节”节日判断之前，避免“下一个节气”被节日匹配截走）
            if (text.Contains("节气"))
            {
                return new RouteResult
                {
                    Channel = RouteChannel.LocalFastPath,
                    IntentName = "calendar.solar_term",
                    CardTitle = "二十四节气",
                    ReplyText = OfflineCalendar.GetSolarTermSummary(now.Date)
                };
            }

            // 节日倒计时
            if (text.Contains("还有几天") || text.Contains("多少天") || text.Contains("倒计时") ||
                text.Contains("下一个节") || text.Contains("最近什么节") || text.Contains("最近一个节"))
            {
                string canon;
                DateTime? target = OfflineCalendar.GetNextHolidayDate(now.Date, text, out canon);
                if (target.HasValue)
                {
                    int days = (target.Value - now.Date).Days;
                    string reply = days == 0
                        ? ("今天就是" + canon + "，节日愉快。")
                        : String.Format("距离{0}（{1}年{2}月{3}日）还有{4}天。",
                            canon, target.Value.Year, target.Value.Month, target.Value.Day, days);
                    return new RouteResult
                    {
                        Channel = RouteChannel.LocalFastPath,
                        IntentName = "calendar.holiday_countdown",
                        CardTitle = canon + "倒计时",
                        CardSubtext = days + " 天",
                        ReplyText = reply
                    };
                }

                if (text.Contains("节") || text.Contains("放假"))
                {
                    string upcoming = OfflineCalendar.GetNextUpcomingHolidaySummary(now.Date);
                    if (!String.IsNullOrEmpty(upcoming))
                    {
                        return new RouteResult
                        {
                            Channel = RouteChannel.LocalFastPath,
                            IntentName = "calendar.next_holiday",
                            CardTitle = "近期节日",
                            ReplyText = upcoming
                        };
                    }
                }
            }

            // 农历查询
            if (text.Contains("农历") || text.Contains("阴历") || text.Contains("初几"))
            {
                string lunar = OfflineCalendar.GetLunarDateText(now.Date);
                return new RouteResult
                {
                    Channel = RouteChannel.LocalFastPath,
                    IntentName = "calendar.lunar",
                    CardTitle = "今日农历",
                    CardSubtext = lunar,
                    ReplyText = "今天是农历" + lunar + "。"
                };
            }

            // 星期 / 几号 / 日期
            if (text.Contains("星期几") || text.Contains("周几") || text.Contains("礼拜几") ||
                text.Contains("今天几号") || text.Contains("今天多少号") || text.Contains("今天什么日子") ||
                text.Contains("今天日期"))
            {
                string summary = OfflineCalendar.GetCalendarSummary(now);
                return new RouteResult
                {
                    Channel = RouteChannel.LocalFastPath,
                    IntentName = "calendar.date",
                    CardTitle = now.ToString("MM月dd日 ") + OfflineCalendar.GetWeekdayName(now.DayOfWeek),
                    CardSubtext = OfflineCalendar.GetLunarDateText(now.Date),
                    ReplyText = summary
                };
            }

            // 当前时间
            if (text.Contains("现在几点") || text == "几点了" || text.Contains("当前时间"))
            {
                string hm = now.ToString("HH点mm分", CultureInfo.InvariantCulture);
                return new RouteResult
                {
                    Channel = RouteChannel.LocalFastPath,
                    IntentName = "calendar.time",
                    CardTitle = now.ToString("HH:mm", CultureInfo.InvariantCulture),
                    CardSubtext = OfflineCalendar.GetWeekdayName(now.DayOfWeek),
                    ReplyText = "现在是" + hm + "。"
                };
            }

            return null;
        }

        private RouteResult TryHandleAppLaunchFast(string text)
        {
            if (launcher == null) return null;
            if (!AppLauncher.IsLaunchPhrase(text)) return null;

            string cleaned = AppLauncher.CleanVoiceIntentPrefix(text);
            if (AssistantPaths.RestrictedName(cleaned))
            {
                return new RouteResult
                {
                    Channel = RouteChannel.SecurityBlocked,
                    IntentName = "app.launch_blocked",
                    CardTitle = "安全拦截",
                    CardSubtext = "受保护项",
                    ReplyText = "拒绝启动受保护组件或旧桌面模块。"
                };
            }

            AppLaunchResult res = launcher.LaunchByQuery(text, false, customAppStarter);
            if (!res.Success && res.Entry == null)
            {
                // 仅在已核验白名单内尝试高置信度拼音/拼写容错（唯一命中直达，多候选反问不盲启）
                WhitelistFuzzyMatchResult fuzzy = launcher.FindFuzzyWhitelistMatch(text);
                if (fuzzy.IsUnique)
                {
                    res = launcher.LaunchByQuery("打开 " + fuzzy.UniqueMatch.Title, false, customAppStarter);
                }
                else if (fuzzy.IsAmbiguous)
                {
                    List<string> names = new List<string>();
                    for (int i = 0; i < fuzzy.AmbiguousCandidates.Count; i++)
                        names.Add(fuzzy.AmbiguousCandidates[i].Title);
                    shortContext.SetSlot(SlotKind.AwaitingFuzzyAppConfirm, "", "app", names, GetNowUtc());
                    return new RouteResult
                    {
                        Channel = RouteChannel.LocalFastPath,
                        IntentName = "app.launch_ambiguous",
                        CardTitle = "请确认应用",
                        CardSubtext = "白名单多候选",
                        WantsFollowUpListen = true,
                        ReplyText = "找到多个相近的应用：" + String.Join("、", names.ToArray()) + "，你想打开哪一个？"
                    };
                }
            }

            if (res.Success && res.Entry != null)
            {
                shortContext.RecordApp(res.Entry.Title, res.Entry.AppCategory, "open", GetNowUtc());
                bool rapid;
                int turn = shortContext.NextTurnNumber(GetNowUtc(), out rapid);
                string ack = DynamicToneResolver.PickNaturalAck(settings.Persona, "open_app", res.Entry.Title, nowLocalProvider(), turn, rapid);
                return new RouteResult
                {
                    Channel = RouteChannel.LocalFastPath,
                    IntentName = "app.launch",
                    CardTitle = "打开 " + res.Entry.Title,
                    CardSubtext = "白名单启动",
                    ReplyText = String.IsNullOrEmpty(ack) ? res.Message : ack
                };
            }

            return new RouteResult
            {
                Channel = RouteChannel.LocalFastPath,
                IntentName = "app.launch",
                CardTitle = res.Entry != null ? ("打开 " + res.Entry.Title) : "应用启动",
                CardSubtext = res.Entry != null ? "需从托盘打开" : "未在白名单",
                ReplyText = res.Message
            };
        }

        private void RecordWindowContextIfApplicable(string text, RouteResult res)
        {
            if (res == null || res.IntentName != "local.windows" || res.Channel == RouteChannel.SecurityBlocked)
                return;
            SingleWindowCommand cmd;
            if (WindowSplit.TryParseSingleCommand(text, out cmd) && cmd != null && !String.IsNullOrWhiteSpace(cmd.TargetApp))
            {
                string target = cmd.TargetApp.Split('#')[0].Trim();
                if (!String.IsNullOrEmpty(target) && !AssistantPaths.RestrictedName(target))
                    shortContext.RecordApp(target, AppCategoryClassifier.ClassifyText(target), "window", GetNowUtc());
            }
        }

    }
}
