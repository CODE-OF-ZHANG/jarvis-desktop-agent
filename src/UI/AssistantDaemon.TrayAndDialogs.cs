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
        private void BuildTrayIcon()
        {
            trayMenu = new ContextMenuStrip();

            menuStatusHeader = new ToolStripMenuItem("贾维斯 · 初始化中") { Enabled = false };
            trayMenu.Items.Add(menuStatusHeader);
            trayMenu.Items.Add(new ToolStripSeparator());

            menuModeVoice = new ToolStripMenuItem("语音唤醒模式（离线监听）", null, delegate { SwitchMode("voice", true); });
            menuModeHotkey = new ToolStripMenuItem("快捷键模式（" + settings.Hotkey + "）", null, delegate { SwitchMode("hotkey", true); });
            menuModeOff = new ToolStripMenuItem("彻底关闭模式（释放麦克风）", null, delegate { SwitchMode("off", true); });
            trayMenu.Items.Add(menuModeVoice);
            trayMenu.Items.Add(menuModeHotkey);
            trayMenu.Items.Add(menuModeOff);
            trayMenu.Items.Add(new ToolStripSeparator());

            trayMenu.Items.Add("文本指令对话...", null, delegate { ShowQuickCommandDialog(); });
            trayMenu.Items.Add("按需看屏画圈讲解 (" + settings.ScreenExplainHotkey + ")", null, delegate
            {
                Task.Factory.StartNew(delegate
                {
                    // 等待托盘菜单收起后再截屏，避免截到菜单本身
                    Thread.Sleep(550);
                    ExecuteScreenExplainPipeline("请解释鼠标附近最值得关注的按钮或文字区域。", true);
                });
            });
            trayMenu.Items.Add("待办与提醒...", null, delegate { ShowRemindersDialog(); });

            ToolStripMenuItem personaMenu = new ToolStripMenuItem("管家语气人设");
            menuPersonaTomie = new ToolStripMenuItem("川上富江（冷艳慵懒）", null, delegate { SetPersona("tomie"); });
            menuPersonaButler = new ToolStripMenuItem("标准干练管家", null, delegate { SetPersona("butler"); });
            personaMenu.DropDownItems.Add(menuPersonaTomie);
            personaMenu.DropDownItems.Add(menuPersonaButler);
            trayMenu.Items.Add(personaMenu);

            menuMuteTts = new ToolStripMenuItem("静音语音播报", null, delegate
            {
                settings.MuteTts = !settings.MuteTts;
                if (settings.MuteTts) turnCoordinator.StopSpeakingOnly("tray_mute");
                SaveSettingsQuiet();
                RefreshTrayStatus();
            });
            trayMenu.Items.Add(menuMuteTts);

            menuReminders = new ToolStripMenuItem("启用主动关怀与提醒", null, delegate
            {
                settings.RemindersEnabled = !settings.RemindersEnabled;
                SaveSettingsQuiet();
                RefreshTrayStatus();
            });
            trayMenu.Items.Add(menuReminders);

            menuL2ScreenExplain = new ToolStripMenuItem("启用 L2-A 按需看屏讲解", null, delegate
            {
                settings.EnableL2ScreenExplain = !settings.EnableL2ScreenExplain;
                SaveSettingsQuiet();
                RefreshTrayStatus();
            });
            trayMenu.Items.Add(menuL2ScreenExplain);

            menuL2ActionAgent = new ToolStripMenuItem("启用 L2-B 跨软件代操作（强制二次确认）", null, delegate
            {
                settings.EnableL2ActionAgent = !settings.EnableL2ActionAgent;
                if (!settings.EnableL2ActionAgent) StopActions();
                SaveSettingsQuiet();
                RefreshTrayStatus();
            });
            trayMenu.Items.Add(menuL2ActionAgent);

            menuAutoStart = new ToolStripMenuItem("开机自启", null, delegate { ToggleAutoStart(); });
            trayMenu.Items.Add(menuAutoStart);

            trayMenu.Items.Add("打开数据目录", null, delegate
            {
                try
                {
                    AssistantPaths.RequireWritable(settingsStore.DataDirectory);
                    Directory.CreateDirectory(settingsStore.DataDirectory);
                    Process.Start(new ProcessStartInfo("explorer.exe", "\"" + settingsStore.DataDirectory + "\"") { UseShellExecute = true });
                }
                catch { }
            });

            trayMenu.Items.Add(new ToolStripSeparator());
            trayMenu.Items.Add("退出贾维斯", null, delegate { RequestExit(); });

            trayMenu.Opening += delegate { RefreshTrayStatus(); };

            trayIcon = new NotifyIcon();
            trayIcon.ContextMenuStrip = trayMenu;
            trayIcon.MouseClick += delegate (object s, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left)
                    ShowQuickCommandDialog();
            };
            UpdateTrayIconAppearance();
            trayIcon.Visible = true;
        }


        private void RefreshTrayStatus()
        {
            InvokeUi(delegate
            {
                if (menuStatusHeader != null)
                    menuStatusHeader.Text = "贾维斯 · " + GetModeLabel(currentMode);
                if (menuModeVoice != null) menuModeVoice.Checked = currentMode == "voice";
                if (menuModeHotkey != null) menuModeHotkey.Checked = currentMode == "hotkey";
                if (menuModeOff != null) menuModeOff.Checked = currentMode == "off";
                if (menuPersonaTomie != null) menuPersonaTomie.Checked = settings.Persona != "butler";
                if (menuPersonaButler != null) menuPersonaButler.Checked = settings.Persona == "butler";
                if (menuMuteTts != null) menuMuteTts.Checked = settings.MuteTts;
                if (menuReminders != null) menuReminders.Checked = settings.RemindersEnabled;
                if (menuL2ScreenExplain != null) menuL2ScreenExplain.Checked = settings.EnableL2ScreenExplain;
                if (menuL2ActionAgent != null) menuL2ActionAgent.Checked = settings.EnableL2ActionAgent;
                if (menuAutoStart != null) menuAutoStart.Checked = IsAutoStartEnabled();
                if (trayIcon != null)
                {
                    string tip = "贾维斯 AI 管家 - " + GetModeLabel(currentMode);
                    trayIcon.Text = tip.Length > 60 ? tip.Substring(0, 60) : tip;
                }
            });
        }

        private void UpdateTrayIconAppearance()
        {
            InvokeUi(delegate
            {
                if (trayIcon == null) return;
                Icon nextIcon = CreateOrbIcon(currentMode);
                Icon prev = currentTrayIcon;
                currentTrayIcon = nextIcon;
                trayIcon.Icon = nextIcon;
                if (prev != null)
                {
                    try { prev.Dispose(); } catch { }
                }
            });
        }

        private static Icon CreateOrbIcon(string mode)
        {
            Color ringColor = Color.FromArgb(226, 75, 94); // crimson-obsidian (voice)
            Color coreColor = Color.FromArgb(230, 237, 242);
            if (mode == "hotkey")
            {
                ringColor = Color.FromArgb(108, 172, 228);
            }
            else if (mode == "off")
            {
                ringColor = Color.FromArgb(108, 114, 126);
                coreColor = Color.FromArgb(130, 136, 148);
            }

            using (Bitmap bmp = new Bitmap(32, 32))
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);

                using (SolidBrush bg = new SolidBrush(Color.FromArgb(245, 18, 19, 24)))
                {
                    g.FillEllipse(bg, 2, 2, 28, 28);
                }
                using (Pen ring = new Pen(ringColor, 3.0f))
                {
                    g.DrawEllipse(ring, 3.5f, 3.5f, 25f, 25f);
                }
                using (SolidBrush core = new SolidBrush(coreColor))
                {
                    g.FillEllipse(core, 11, 11, 10, 10);
                }

                IntPtr hIcon = bmp.GetHicon();
                try
                {
                    return (Icon)Icon.FromHandle(hIcon).Clone();
                }
                finally
                {
                    DestroyIcon(hIcon);
                }
            }
        }

        private void ShowQuickCommandDialog()
        {
            if (activeCommandDialog != null && !activeCommandDialog.IsDisposed)
            {
                activeCommandDialog.Activate();
                return;
            }

            router.Analysis.RememberSource();
            Form dlg = new Form
            {
                Text = "贾维斯 · 文本指令",
                AutoScaleMode = AutoScaleMode.Dpi,
                AutoScaleDimensions = new SizeF(96, 96),
                ClientSize = new Size(590, 464),
                KeyPreview = true,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterScreen,
                MaximizeBox = false,
                MinimizeBox = false,
                TopMost = true,
                BackColor = Color.FromArgb(22, 23, 28),
                ForeColor = Color.FromArgb(230, 237, 242)
            };
            activeCommandDialog = dlg;

            Label lbl = new Label
            {
                Text = "输入指令，或输入「组合帮助」「记忆帮助」查看用法。Shift + Enter 换行。",
                Left = 14,
                Top = 12,
                Width = 568,
                ForeColor = Color.FromArgb(185, 194, 204)
            };

            TextBox input = new TextBox
            {
                Left = 14,
                Top = 36,
                Width = 475,
                Height = 58,
                Multiline = true,
                ScrollBars = ScrollBars.Vertical,
                BackColor = Color.FromArgb(34, 36, 44),
                ForeColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle
            };

            Button sendBtn = new Button
            {
                Text = "发送",
                Left = 504,
                Top = 36,
                Width = 72,
                Height = 26,
                BackColor = Color.FromArgb(226, 75, 94),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat
            };

            RichTextBox output = new RichTextBox
            {
                Left = 14,
                Top = 104,
                Width = 562,
                Height = 197,
                Text = "今天有什么安排？    电脑现在卡在哪里    D 盘还剩多少空间\r\n上网查一下…    我想听个音乐    开始专注 25 分钟\r\n\r\n语音识别在本机完成。普通问答、联网检索整理与视觉搜播可能联网计费。\r\n看屏和材料分析会单独征求同意。Lume 默认只读。结果中的公开网址可直接点击打开。",
                Multiline = true,
                ReadOnly = true,
                DetectUrls = true,
                WordWrap = true,
                ScrollBars = RichTextBoxScrollBars.Vertical,
                BackColor = Color.FromArgb(16, 17, 21),
                ForeColor = Color.FromArgb(230, 237, 242),
                BorderStyle = BorderStyle.FixedSingle
            };
            output.LinkClicked += delegate (object sender, LinkClickedEventArgs e)
            {
                if (e != null && WebSearchService.IsSafePublicHttpUrl(e.LinkText))
                {
                    try { Process.Start(new ProcessStartInfo(e.LinkText) { UseShellExecute = true }); }
                    catch { }
                }
            };

            var stop = new Button { Text = "停止", Left = 504, Top = 68, Width = 72, Height = 26, FlatStyle = FlatStyle.Flat };
            stop.Click += delegate
            {
                InterruptOutcome outcome = StopActions();
                output.Text = !String.IsNullOrWhiteSpace(outcome.Summary) ? outcome.Summary : "已请求停止。";
                sendBtn.Enabled = true;
                input.Focus();
            };
            dlg.KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Escape) { stop.PerformClick(); e.SuppressKeyPress = true; }
            };
            var modes = new ComboBox { Left = 14, Top = 316, Width = 164, DropDownStyle = ComboBoxStyle.DropDownList };
            modes.Items.AddRange(new object[] { "快捷键 · " + settings.Hotkey, "语音唤醒", "关麦，仅文字" });
            modes.SelectedIndex = currentMode == "voice" ? 1 : currentMode == "off" ? 2 : 0;
            modes.SelectionChangeCommitted += delegate { SwitchMode(new[] { "hotkey", "voice", "off" }[modes.SelectedIndex], true); };
            var reminders = new Button { Text = "待办与提醒", Left = 190, Top = 314, Width = 110, Height = 27, FlatStyle = FlatStyle.Flat };
            reminders.Click += delegate { ShowRemindersDialog(); };
            var exit = new Button { Text = "退出助手", Left = 476, Top = 314, Width = 100, Height = 27, FlatStyle = FlatStyle.Flat };
            exit.Click += delegate { dlg.Close(); RequestExit(); };
            var briefing = new CheckBox { Left = 14, Top = 352, Width = 110, Text = "每日简报", Checked = !String.IsNullOrEmpty(settings.BriefingTime) };
            var at = new DateTimePicker { Left = 126, Top = 352, Width = 94, ShowUpDown = true, Format = DateTimePickerFormat.Custom, CustomFormat = "HH:mm" };
            TimeSpan time;
            at.Value = DateTime.Today.Add(DailyBriefing.ParseTime(settings.BriefingTime, out time) ? time : TimeSpan.FromHours(8));
            var read = new CheckBox { Left = 14, Top = 385, Width = 554, Text = "朗读简报、待办与消息全文（优先本机语音）", Checked = settings.ReadPrivateAloud };
            var cloud = new CheckBox { Left = 14, Top = 415, Width = 554, Text = "本机语音不可用时，允许将全文提交至云端语音合成（可能计费）", Checked = settings.AllowPrivateCloudSpeech };
            var save = new Button { Left = 238, Top = 350, Width = 145, Height = 27, Text = "保存简报和朗读设置", FlatStyle = FlatStyle.Flat };
            save.Click += delegate
            {
                settings.BriefingTime = briefing.Checked ? at.Value.ToString("HH:mm") : "";
                settings.ReadPrivateAloud = read.Checked;
                settings.AllowPrivateCloudSpeech = read.Checked && cloud.Checked;
                cloud.Checked = settings.AllowPrivateCloudSpeech;
                output.Text = settingsStore.Save(settings).Saved ? "已保存。" : "设置保存失败，请检查数据目录及原配置。";
            };
            dlg.Controls.AddRange(new Control[] { modes, reminders, stop, briefing, at, read, cloud, save });
            dlg.Controls.Add(exit);

            Action submit = delegate
            {
                string q = (input.Text ?? "").Trim();
                if (String.IsNullOrEmpty(q)) return;
                input.Text = "";
                VoiceInterruptKind directInterrupt = VoiceInterruptMatcher.Classify(q, settings.WakeWords);
                if (directInterrupt == VoiceInterruptKind.StopSpeech)
                {
                    InterruptOutcome stopOut = turnCoordinator.StopSpeakingOnly("dialog");
                    output.Text = stopOut.Summary;
                    sendBtn.Enabled = true;
                    input.Focus();
                    return;
                }
                if (directInterrupt == VoiceInterruptKind.CancelTask)
                {
                    InterruptOutcome cancelOut = turnCoordinator.CancelActiveTask("dialog", false);
                    output.Text = cancelOut.Summary;
                    sendBtn.Enabled = true;
                    input.Focus();
                    return;
                }
                output.Text = "正在处理…";
                sendBtn.Enabled = false;
                IntPtr textSource = dlg.Handle;

                Task.Factory.StartNew(delegate
                {
                    if (actionCoordinator.HasPendingConfirmation)
                    {
                        ConfirmationDecision dec;
                        if (actionCoordinator.SubmitTextDecision(q, out dec, textSource))
                        {
                            InvokeUi(delegate
                            {
                                if (!dlg.IsDisposed)
                                {
                                    output.Text = dec == ConfirmationDecision.Confirm ? "[L2-B] 已收到确认发送指令。" : "[L2-B] 已取消发送。";
                                    sendBtn.Enabled = true;
                                    input.Focus();
                                }
                            });
                            return;
                        }
                    }

                    if (appCloseCoordinator.HasPendingConfirmation)
                    {
                        ConfirmationDecision dec;
                        if (appCloseCoordinator.SubmitTextDecision(q, out dec))
                        {
                            InvokeUi(delegate
                            {
                                if (!dlg.IsDisposed)
                                {
                                    output.Text = dec == ConfirmationDecision.Confirm ? "[应用退出] 已收到确认退出指令。" : "[应用退出] 已取消彻底退出。";
                                    sendBtn.Enabled = true;
                                    input.Focus();
                                }
                            });
                            return;
                        }
                    }

                    if (sessionLocked || localBridge.IsBusyCard || actionCoordinator.HasPendingConfirmation || appCloseCoordinator.HasPendingConfirmation)
                    {
                        InvokeUi(delegate { if (!dlg.IsDisposed) { output.Text = "请先完成或取消当前确认。"; sendBtn.Enabled = true; } });
                        return;
                    }

                    // 切换新任务前先无锁打断上一轮播报与流式请求
                    turnCoordinator.CancelPreviousTurnForSwitch();

                    TurnExecutionResult turnRes;
                    List<string> liveLog = new List<string>();
                    lock (turnLock)
                    {
                        busyProcessing = true;
                        visualListeningActive = false;
                        try
                        {
                            turnRes = turnCoordinator.ExecuteTurn(
                                q,
                                true,
                                delegate (string stageTitle, string stageDetail)
                                {
                                    liveLog.Add("• [" + stageTitle + "] " + stageDetail);
                                    string logSnap = String.Join("\r\n", liveLog.ToArray());
                                    InvokeUi(delegate
                                    {
                                        if (!dlg.IsDisposed) output.Text = logSnap;
                                    });
                                },
                                delegate (string streamedSoFar)
                                {
                                    InvokeUi(delegate
                                    {
                                        if (!dlg.IsDisposed) output.Text = "[流式回复中]\r\n" + streamedSoFar;
                                    });
                                });
                        }
                        catch
                        {
                            turnRes = new TurnExecutionResult
                            {
                                RouteResult = IntentRouter.Local("local.error", "未完成", "无法处理本次请求，请检查数据目录或权限。")
                            };
                        }
                        finally
                        {
                            busyProcessing = false;
                        }
                    }

                    if (sessionLocked || shuttingDown || dlg.IsDisposed) return;

                    if (turnRes.TaskCancelled)
                    {
                        InvokeUi(delegate
                        {
                            if (!dlg.IsDisposed)
                            {
                                output.Text = turnRes.CancelSummary;
                                sendBtn.Enabled = true;
                                input.Focus();
                            }
                        });
                        return;
                    }

                    RouteResult r = turnRes.RouteResult ?? IntentRouter.Local("local.error", "未完成", "无法处理本次请求。");
                    if (r.Channel == RouteChannel.L2ScreenExplain)
                    {
                        InvokeUi(delegate { if (!dlg.IsDisposed) dlg.Hide(); });
                        Thread.Sleep(220);
                        string explainReply = ExecuteScreenExplainPipeline(r.ScreenQuestion, true);
                        InvokeUi(delegate
                        {
                            if (!dlg.IsDisposed)
                            {
                                dlg.Show();
                                output.Text = "[L2ScreenExplain]\r\n" + explainReply;
                                sendBtn.Enabled = true;
                                input.Focus();
                            }
                        });
                        return;
                    }

                    if (r.Channel == RouteChannel.L2ActionRequest && r.ActionRequest != null)
                    {
                        InvokeUi(delegate
                        {
                            if (!dlg.IsDisposed)
                            {
                                output.Text = r.ActionRequest.ActionType != "send_message"
                                    ? "正在核对操作条件，请查看浮卡。"
                                    : "[L2-B 两段式确认] 正在填入草稿并推送右下角确认卡（可在 15 秒内点按钮或输入「确认发送 / 取消」）...";
                                sendBtn.Enabled = true;
                                input.Focus();
                            }
                        });
                        string actReply = ExecuteL2ActionPipeline(r.ActionRequest, true);
                        InvokeUi(delegate
                        {
                            if (!dlg.IsDisposed)
                            {
                                output.Text = "[L2-B 结果]\r\n" + actReply;
                                sendBtn.Enabled = true;
                                input.Focus();
                            }
                        });
                        return;
                    }

                    if (r.Channel == RouteChannel.AppCloseConfirm && r.CloseRequest != null)
                    {
                        InvokeUi(delegate
                        {
                            if (!dlg.IsDisposed)
                            {
                                output.Text = "[彻底退出确认] 已推送右下角 15 秒确认卡（可点击「确认退出」或输入「确认退出 / 取消」）...";
                                sendBtn.Enabled = true;
                                input.Focus();
                            }
                        });
                        string quitReply = ExecuteAppCloseConfirmPipeline(r.CloseRequest, true);
                        InvokeUi(delegate
                        {
                            if (!dlg.IsDisposed)
                            {
                                output.Text = "[彻底退出结果]\r\n" + quitReply;
                                sendBtn.Enabled = true;
                                input.Focus();
                            }
                        });
                        return;
                    }

                    if (r.Channel == RouteChannel.MusicSearchAction && r.MusicRequest != null)
                    {
                        InvokeUi(delegate { if (!dlg.IsDisposed) dlg.Hide(); });
                        Thread.Sleep(220);
                        string musicReply = ExecuteMusicSearchPipeline(r.MusicRequest, true);
                        InvokeUi(delegate
                        {
                            if (!dlg.IsDisposed)
                            {
                                dlg.Show();
                                output.Text = "[窗口隔离音乐搜播]\r\n" + musicReply;
                                sendBtn.Enabled = true;
                                input.Focus();
                            }
                        });
                        return;
                    }

                    InvokeUi(delegate
                    {
                        if (!dlg.IsDisposed)
                        {
                            string processHeader = liveLog.Count > 0 ? (String.Join("\r\n", liveLog.ToArray()) + "\r\n\r\n") : "";
                            string voiceNote = !String.IsNullOrEmpty(turnRes.VoiceError) ? ("\r\n[语音提示] " + turnRes.VoiceError) : "";
                            output.Text = String.Format("{0}[{1} | {2}ms]\r\n{3}{4}", processHeader, r.Channel, r.ElapsedMs, r.ReplyText, voiceNote);
                            sendBtn.Enabled = true;
                            input.Focus();
                        }
                    });
                });
            };

            sendBtn.Click += delegate { submit(); };
            input.KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Enter && !e.Shift)
                {
                    e.SuppressKeyPress = true;
                    if (sendBtn.Enabled || actionCoordinator.HasPendingConfirmation || appCloseCoordinator.HasPendingConfirmation) submit();
                }
            };
            dlg.FormClosed += delegate { activeCommandDialog = null; };

            dlg.Controls.Add(lbl);
            dlg.Controls.Add(input);
            dlg.Controls.Add(sendBtn);
            dlg.Controls.Add(output);
            dlg.Show();
            input.Focus();
        }

        private void ShowRemindersDialog()
        {
            Form dlg = new Form
            {
                Text = "贾维斯 · 待办与定时提醒",
                Width = 500,
                Height = 360,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterScreen,
                MaximizeBox = false,
                MinimizeBox = false,
                BackColor = Color.FromArgb(22, 23, 28),
                ForeColor = Color.FromArgb(230, 237, 242)
            };

            ListBox listBox = new ListBox
            {
                Left = 14,
                Top = 14,
                Width = 456,
                Height = 200,
                BackColor = Color.FromArgb(16, 17, 21),
                ForeColor = Color.FromArgb(230, 237, 242),
                BorderStyle = BorderStyle.FixedSingle
            };

            List<ReminderItem> currentItems = new List<ReminderItem>();
            Action reload = delegate
            {
                currentItems = reminderStore.ListItems(false);
                listBox.Items.Clear();
                for (int i = 0; i < currentItems.Count; i++)
                {
                    ReminderItem it = currentItems[i];
                    string tag = it.Kind == "meeting" ? "[会议]" : "[待办]";
                    string due = String.IsNullOrEmpty(it.DueAtLocal) ? "无定时" : it.DueAtLocal.Replace("T", " ");
                    listBox.Items.Add(String.Format("{0} {1}  ({2})", tag, it.Title, due));
                }
            };

            TextBox titleBox = new TextBox
            {
                Left = 14,
                Top = 226,
                Width = 230,
                BackColor = Color.FromArgb(34, 36, 44),
                ForeColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle
            };
            NumericUpDown minBox = new NumericUpDown
            {
                Left = 252,
                Top = 226,
                Width = 68,
                Minimum = 1,
                Maximum = 1440,
                Value = 15
            };
            CheckBox meetingChk = new CheckBox
            {
                Text = "会议",
                Left = 328,
                Top = 228,
                Width = 56,
                ForeColor = Color.FromArgb(220, 224, 230)
            };
            Button addBtn = new Button
            {
                Text = "新增(分后)",
                Left = 388,
                Top = 224,
                Width = 82,
                Height = 26,
                BackColor = Color.FromArgb(226, 75, 94),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat
            };

            Button doneBtn = new Button
            {
                Text = "标记已完成",
                Left = 14,
                Top = 268,
                Width = 100,
                Height = 28,
                BackColor = Color.FromArgb(44, 48, 58),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat
            };
            Button closeBtn = new Button
            {
                Text = "关闭",
                Left = 390,
                Top = 268,
                Width = 80,
                Height = 28,
                BackColor = Color.FromArgb(44, 48, 58),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat
            };

            addBtn.Click += delegate
            {
                string t = (titleBox.Text ?? "").Trim();
                if (String.IsNullOrEmpty(t)) return;
                DateTime now = DateTime.Now;
                reminderStore.AddItem(t, meetingChk.Checked ? "meeting" : "todo", now.AddMinutes((int)minBox.Value), meetingChk.Checked ? "腾讯会议" : "", now);
                titleBox.Text = "";
                reload();
            };

            doneBtn.Click += delegate
            {
                int idx = listBox.SelectedIndex;
                if (idx >= 0 && idx < currentItems.Count)
                {
                    reminderStore.MarkCompleted(currentItems[idx].Id);
                    reload();
                }
            };

            closeBtn.Click += delegate { dlg.Close(); };

            dlg.Controls.Add(listBox);
            dlg.Controls.Add(titleBox);
            dlg.Controls.Add(minBox);
            dlg.Controls.Add(meetingChk);
            dlg.Controls.Add(addBtn);
            dlg.Controls.Add(doneBtn);
            dlg.Controls.Add(closeBtn);
            reload();
            dlg.Show();
        }

    }
}
