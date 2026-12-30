using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DesktopAssistant
{
    public sealed class VisionLocateResult
    {
        public string TargetType { get; set; }
        public int MarkId { get; set; }
        public int[] Bbox { get; set; }
        public string Title { get; set; }
        public string Explanation { get; set; }
        public string RawContent { get; set; }
        public long ElapsedMs { get; set; }
        public string Model { get; set; }

        public VisionLocateResult()
        {
            TargetType = "bbox";
            Bbox = new int[0];
            Title = "";
            Explanation = "";
            RawContent = "";
            Model = "";
        }
    }

    public sealed class LlmToolDefinition
    {
        public string Name { get; set; }
        public string Description { get; set; }
        public Dictionary<string, object> ParametersSchema { get; set; }

        public LlmToolDefinition()
        {
            Name = "";
            Description = "";
            ParametersSchema = new Dictionary<string, object>();
        }
    }

    public sealed class LlmToolCall
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string ArgumentsJson { get; set; }
        public Dictionary<string, object> Arguments { get; set; }

        public LlmToolCall()
        {
            Id = "";
            Name = "";
            ArgumentsJson = "{}";
            Arguments = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        }

        public string GetStringArg(string key)
        {
            object v;
            if (Arguments != null && Arguments.TryGetValue(key, out v) && v != null)
                return Convert.ToString(v, CultureInfo.InvariantCulture).Trim();
            return "";
        }

        public int GetIntArg(string key, int fallback)
        {
            object v;
            if (Arguments != null && Arguments.TryGetValue(key, out v) && v != null)
            {
                int n;
                if (Int32.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), out n)) return n;
            }
            return fallback;
        }

        public bool GetBoolArg(string key, bool fallback)
        {
            object v;
            if (Arguments != null && Arguments.TryGetValue(key, out v) && v != null)
            {
                if (v is bool) return (bool)v;
                bool b;
                if (Boolean.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), out b)) return b;
            }
            return fallback;
        }
    }

    public sealed class LlmChatMessage
    {
        public string Role { get; set; }
        public string Content { get; set; }

        public LlmChatMessage()
        {
            Role = "user";
            Content = "";
        }
    }

    public sealed class LlmChatResult
    {
        public string ReplyText { get; set; }
        public string Emotion { get; set; }
        public List<string> ToolCallsUsed { get; set; }
        public long ElapsedMs { get; set; }
        public string Model { get; set; }

        public LlmChatResult()
        {
            ReplyText = "";
            Emotion = "";
            ToolCallsUsed = new List<string>();
            Model = "";
        }
    }

    /// <summary>
    /// L1 对话（Function Calling + 人设切换）与多模态看图定位客户端：
    /// 默认调用 MiniMax-M3.1-Flash (OpenAI 协议)，支持配置切换其他兼容模型。
    /// </summary>
    public sealed class BrainService
    {
        private static readonly Regex ThinkBlockRegex =
            new Regex(@"<think>[\s\S]*?</think>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex MarkdownDecorRegex =
            new Regex(@"(\*\*|__|`|~~|^#+\s*|^[\-\*\+]\s+)", RegexOptions.Multiline | RegexOptions.Compiled);

        private readonly JavaScriptSerializer serializer;
        private readonly Func<string, string, string, int, string> postJsonFunc;

        static BrainService()
        {
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            }
            catch
            {
            }
        }

        public BrainService() : this(null) { }

        public BrainService(Func<string, string, string, int, string> customPostJson)
        {
            serializer = new JavaScriptSerializer();
            serializer.MaxJsonLength = 32 * 1024 * 1024;
            postJsonFunc = customPostJson ?? DefaultPostJson;
        }

        public static string BuildPersonaSystemPrompt(string persona, DateTime nowLocal)
        {
            return BuildPersonaSystemPrompt(persona, nowLocal, false, "");
        }

        public static string BuildPersonaSystemPrompt(string persona, DateTime nowLocal, bool allowActionTools, string contextHint)
        {
            string timeLine = String.Format(
                CultureInfo.InvariantCulture,
                "当前本地时间：{0:yyyy-MM-dd HH:mm}（{1}）。",
                nowLocal,
                OfflineCalendar.GetWeekdayName(nowLocal.DayOfWeek));

            string nightRule = DynamicToneResolver.IsLateNight(nowLocal)
                ? "当前已是深夜，语气请更轻缓简短。"
                : "";

            string permissionRule = allowActionTools
                ? "你可以直接调用提供的安全本地工具：open_app（打开或从托盘唤起微信/QQ 等白名单软件）、window_control（最大化/还原/拖动/平移/贴边/四角/坐标/跨屏/缩放窗口）、close_app_gentle（温和关窗）、control_desktop（音量/播控/专注）。遇到打开软件或调窗口请求时必须优先调用工具，严禁谎称自己「只能读状态不能启动程序或操控窗口」；但仍严禁执行系统命令行、读取聊天记录或私人文件、修改 Lume 设置或强杀进程。"
                : "你仅拥有 L1 安全权限，严禁执行系统命令行或读取用户聊天记录和私人文件。注意：助手本地本身支持打开/关闭白名单软件和调整/拖动窗口，只是当前这条属于普通问答未触发执行；如需执行请直接引导用户说出指令，不要谎称助手只能读状态或不能打开程序。";

            string emotionRule =
                "回复最开头可附带一个轻量情绪标签（[emotion:calm]、[emotion:gentle]、[emotion:happy] 或 [emotion:serious]），" +
                "疲惫安抚用 gentle，好消息用 happy，告警或拒绝用 serious，日常用 calm；标签后直接给自然口语回复。";

            string commonRule =
                "回复约束：只用自然口语回答 1 到 3 句，尽量不超过 60 字；严禁输出 Markdown 表格、代码块、列表符号或表情符号；" +
                "严禁编造实时天气、日期、待办或电脑状态，需要此类信息时必须先调用提供的工具。" +
                nightRule + emotionRule + permissionRule +
                (String.IsNullOrWhiteSpace(contextHint) ? "" : (" " + contextHint.Trim()));

            if (String.Equals(persona, "butler", StringComparison.OrdinalIgnoreCase))
            {
                return "你是桌面 AI 管家「贾维斯」，语气沉稳、礼貌、干练、直奔主题。" + timeLine + commonRule;
            }

            // 默认 tomie：川上富江风格冷艳慵懒管家
            return "你是桌面 AI 管家「贾维斯」，语气清冷、慵懒、略带高傲与淡淡戏谑，但办事精准利落、不啰嗦。" + timeLine + commonRule;
        }

        public LlmChatResult ChatWithTools(
            AssistantSettings settings,
            string apiKey,
            string userText,
            List<LlmChatMessage> history,
            List<LlmToolDefinition> tools,
            Func<LlmToolCall, string> toolExecutor,
            DateTime nowLocal)
        {
            return ChatWithTools(settings, apiKey, userText, history, tools, toolExecutor, nowLocal, false, "");
        }

        public LlmChatResult ChatWithTools(
            AssistantSettings settings,
            string apiKey,
            string userText,
            List<LlmChatMessage> history,
            List<LlmToolDefinition> tools,
            Func<LlmToolCall, string> toolExecutor,
            DateTime nowLocal,
            bool allowActionTools,
            string contextHint)
        {
            if (settings == null) throw new ArgumentNullException("settings");
            if (String.IsNullOrWhiteSpace(userText)) throw new ArgumentException("用户输入不能为空。", "userText");
            if (String.IsNullOrWhiteSpace(apiKey))
                throw new InvalidOperationException("未配置 MiniMax API Key。");

            string model = String.IsNullOrWhiteSpace(settings.ChatModel) ? "MiniMax-M3.1-Flash" : settings.ChatModel.Trim();
            string apiBase = String.IsNullOrWhiteSpace(settings.MiniMaxApiBase) ? "https://api.minimax.cn/v1" : settings.MiniMaxApiBase.TrimEnd('/');
            string url = apiBase + "/chat/completions";

            List<Dictionary<string, object>> messages = new List<Dictionary<string, object>>();
            messages.Add(new Dictionary<string, object>
            {
                { "role", "system" },
                { "content", BuildPersonaSystemPrompt(settings.Persona, nowLocal, allowActionTools, contextHint) }
            });

            if (history != null)
            {
                for (int i = 0; i < history.Count; i++)
                {
                    LlmChatMessage m = history[i];
                    if (m == null || String.IsNullOrWhiteSpace(m.Content)) continue;
                    messages.Add(new Dictionary<string, object>
                    {
                        { "role", String.IsNullOrWhiteSpace(m.Role) ? "user" : m.Role },
                        { "content", m.Content }
                    });
                }
            }

            messages.Add(new Dictionary<string, object>
            {
                { "role", "user" },
                { "content", userText.Trim() }
            });

            List<Dictionary<string, object>> serializedTools = null;
            if (tools != null && tools.Count > 0)
            {
                serializedTools = new List<Dictionary<string, object>>();
                for (int i = 0; i < tools.Count; i++)
                {
                    LlmToolDefinition t = tools[i];
                    serializedTools.Add(new Dictionary<string, object>
                    {
                        { "type", "function" },
                        {
                            "function",
                            new Dictionary<string, object>
                            {
                                { "name", t.Name },
                                { "description", t.Description },
                                { "parameters", t.ParametersSchema }
                            }
                        }
                    });
                }
            }

            bool isMiniMax = model.IndexOf("minimax", StringComparison.OrdinalIgnoreCase) >= 0 ||
                apiBase.IndexOf("minimax", StringComparison.OrdinalIgnoreCase) >= 0;

            LlmChatResult result = new LlmChatResult { Model = model };
            Stopwatch sw = Stopwatch.StartNew();

            for (int round = 0; round < 3; round++)
            {
                Dictionary<string, object> payload = new Dictionary<string, object>
                {
                    { "model", model },
                    { "temperature", 0.4 },
                    { "messages", messages }
                };

                if (serializedTools != null && serializedTools.Count > 0)
                {
                    payload["tools"] = serializedTools;
                    payload["tool_choice"] = "auto";
                }

                if (isMiniMax)
                {
                    payload["max_completion_tokens"] = 1024;
                    payload["reasoning_effort"] = "low";
                }
                else
                {
                    payload["max_tokens"] = 1024;
                }

                string respBody = postJsonFunc(url, apiKey, serializer.Serialize(payload), 25000);
                Dictionary<string, object> assistantMsg = ExtractFirstAssistantMessage(respBody);

                List<LlmToolCall> calls = ExtractToolCalls(assistantMsg);
                if (calls.Count > 0 && toolExecutor != null && round < 2)
                {
                    Dictionary<string, object> assistantTurn = new Dictionary<string, object>
                    {
                        { "role", "assistant" },
                        { "content", assistantMsg.ContainsKey("content") && assistantMsg["content"] != null ? Convert.ToString(assistantMsg["content"]) : "" },
                        { "tool_calls", assistantMsg["tool_calls"] }
                    };
                    messages.Add(assistantTurn);

                    for (int c = 0; c < calls.Count; c++)
                    {
                        LlmToolCall call = calls[c];
                        result.ToolCallsUsed.Add(call.Name);
                        string toolOutput;
                        try
                        {
                            toolOutput = toolExecutor(call) ?? "{}";
                        }
                        catch (Exception)
                        {
                            toolOutput = serializer.Serialize(new Dictionary<string, object> { { "ok", false }, { "error", "tool_unavailable" } });
                        }
                        messages.Add(new Dictionary<string, object>
                        {
                            { "role", "tool" },
                            { "tool_call_id", call.Id },
                            { "name", call.Name },
                            { "content", toolOutput }
                        });
                    }
                    continue;
                }

                string rawText = assistantMsg.ContainsKey("content") && assistantMsg["content"] != null
                    ? Convert.ToString(assistantMsg["content"])
                    : "";
                string sanitized = SanitizeSpokenReply(rawText);
                string parsedEmotion;
                result.ReplyText = DynamicToneResolver.ExtractEmotionTag(sanitized, out parsedEmotion);
                result.Emotion = parsedEmotion;
                break;
            }

            sw.Stop();
            result.ElapsedMs = sw.ElapsedMilliseconds;
            return result;
        }

        public static string SanitizeSpokenReply(string raw)
        {
            if (String.IsNullOrWhiteSpace(raw)) return "";
            string s = ThinkBlockRegex.Replace(raw, "").Trim();
            s = StripMarkdownCodeFence(s);
            s = MarkdownDecorRegex.Replace(s, "");
            s = s.Replace("\r\n", " ").Replace("\n", " ").Replace("\r", " ");
            while (s.Contains("  ")) s = s.Replace("  ", " ");
            return s.Trim();
        }

        private Dictionary<string, object> ExtractFirstAssistantMessage(string respBody)
        {
            Dictionary<string, object> root = serializer.Deserialize<Dictionary<string, object>>(respBody);
            if (root == null) throw new InvalidOperationException("对话接口返回空 JSON。");

            object brObj;
            if (root.TryGetValue("base_resp", out brObj))
            {
                Dictionary<string, object> br = brObj as Dictionary<string, object>;
                if (br != null && br.ContainsKey("status_code") && br["status_code"] != null)
                {
                    int code = Convert.ToInt32(br["status_code"]);
                    if (code != 0)
                    {
                        string msgText = br.ContainsKey("status_msg") ? Convert.ToString(br["status_msg"]) : "";
                        throw new InvalidOperationException(String.Format("对话接口业务错误 [{0}] {1}", code, msgText));
                    }
                }
            }

            object choicesObj;
            if (!root.TryGetValue("choices", out choicesObj) || choicesObj == null)
                throw new InvalidOperationException("对话接口响应缺少 choices。");

            object[] choices = choicesObj as object[];
            if (choices == null)
            {
                ArrayList al = choicesObj as ArrayList;
                if (al != null) choices = al.ToArray();
            }
            if (choices == null || choices.Length == 0)
                throw new InvalidOperationException("对话接口 choices 为空。");

            Dictionary<string, object> first = choices[0] as Dictionary<string, object>;
            if (first == null || !first.ContainsKey("message"))
                throw new InvalidOperationException("对话接口缺少 message。");

            Dictionary<string, object> msg = first["message"] as Dictionary<string, object>;
            if (msg == null) throw new InvalidOperationException("对话接口 message 为空。");
            return msg;
        }

        private List<LlmToolCall> ExtractToolCalls(Dictionary<string, object> msg)
        {
            List<LlmToolCall> list = new List<LlmToolCall>();
            object tcObj;
            if (msg == null || !msg.TryGetValue("tool_calls", out tcObj) || tcObj == null)
                return list;

            IEnumerable items = tcObj as IEnumerable;
            if (items == null) return list;

            int idx = 0;
            foreach (object raw in items)
            {
                Dictionary<string, object> item = raw as Dictionary<string, object>;
                if (item == null) continue;
                idx++;
                string id = GetStr(item, "id");
                if (String.IsNullOrEmpty(id)) id = "call_" + idx;

                object fnObj;
                if (!item.TryGetValue("function", out fnObj)) continue;
                Dictionary<string, object> fn = fnObj as Dictionary<string, object>;
                if (fn == null) continue;

                string name = GetStr(fn, "name");
                if (String.IsNullOrEmpty(name)) continue;

                string argsJson = fn.ContainsKey("arguments") && fn["arguments"] != null
                    ? Convert.ToString(fn["arguments"])
                    : "{}";

                Dictionary<string, object> argsDict = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    if (!String.IsNullOrWhiteSpace(argsJson))
                    {
                        Dictionary<string, object> parsed = serializer.Deserialize<Dictionary<string, object>>(argsJson);
                        if (parsed != null)
                        {
                            argsDict = new Dictionary<string, object>(parsed, StringComparer.OrdinalIgnoreCase);
                        }
                    }
                }
                catch
                {
                }

                list.Add(new LlmToolCall
                {
                    Id = id,
                    Name = name,
                    ArgumentsJson = argsJson,
                    Arguments = argsDict
                });
            }
            return list;
        }

        private static string DefaultPostJson(string url, string apiKey, string jsonBody, int timeoutMs)
        {
            using (HttpClient client = new HttpClient())
            {
                client.Timeout = TimeSpan.FromMilliseconds(timeoutMs);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                using (StringContent content = new StringContent(jsonBody, Encoding.UTF8, "application/json"))
                {
                    HttpResponseMessage resp = client.PostAsync(url, content).GetAwaiter().GetResult();
                    string respBody = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    if (!resp.IsSuccessStatusCode)
                    {
                        throw new InvalidOperationException(
                            String.Format("模型请求失败 HTTP {0}", (int)resp.StatusCode));
                    }
                    return respBody;
                }
            }
        }

        public VisionLocateResult AnalyzeScreen(
            AssistantSettings settings,
            string apiKey,
            ScreenCaptureResult capture,
            string userQuestion)
        {
            if (settings == null) throw new ArgumentNullException("settings");
            if (capture == null || capture.AnnotatedJpegBytes == null || capture.AnnotatedJpegBytes.Length == 0)
                throw new ArgumentException("截屏图像为空。", "capture");
            if (String.IsNullOrWhiteSpace(apiKey))
                throw new InvalidOperationException("未配置视觉模型 API Key（MiniMax / Vision）。请先运行 `probe set-key`。");

            string question = String.IsNullOrWhiteSpace(userQuestion)
                ? "请指出鼠标十字星附近最值得关注的按钮或文字区域，并用一两句简明中文解释它的作用。"
                : userQuestion.Trim();

            if (!capture.SafeFrame || !capture.UploadApproved || PrivateAnalysis.Sensitive(question))
                throw new InvalidOperationException("画面未通过本次保护与授权检查。");
            capture.UploadApproved = false;
            StringBuilder marksSummary = new StringBuilder();
            marksSummary.AppendLine(String.Format("鼠标在图中归一化位置约为：({0}, {1})",
                Math.Max(0, Math.Min(1000, (int)Math.Round((capture.CursorScreenX - capture.MonitorBounds.Left) * 1000.0 / Math.Max(1, capture.MonitorBounds.Width)))),
                Math.Max(0, Math.Min(1000, (int)Math.Round((capture.CursorScreenY - capture.MonitorBounds.Top) * 1000.0 / Math.Max(1, capture.MonitorBounds.Height))))));

            if (capture.Marks.Count > 0)
            {
                marksSummary.AppendLine("图中青色方框 UIA 控件编号清单（优先选 uia_mark）：");
                for (int i = 0; i < capture.Marks.Count; i++)
                {
                    UiaMarkItem m = capture.Marks[i];
                    marksSummary.AppendLine("  [" + m.MarkId + "]");
                }
            }
            else
            {
                marksSummary.AppendLine("当前窗口未采集到 UIA 控件，请根据四周 0..1000 刻度网格返回 bbox。");
            }

            string systemPrompt =
                "你是 Windows 桌面视觉定位与讲解引擎。输入图像带有两套定位锚点：" +
                "(1) 青色框及编号 [1]..[N]（UIA 精确控件）；" +
                "(2) 四周 0..1000 归一化坐标网格；另有橙色十字星标出当前鼠标位置。\n" +
                "你必须只输出一个严格 JSON 对象，不要包含额外说明或 Markdown 代码块：\n" +
                "{\"targetType\":\"uia_mark或bbox\",\"markId\":数字或0,\"bbox\":[x1,y1,x2,y2],\"title\":\"简短标题\",\"explanation\":\"1到2句清晰中文口语解释，不超过60字\"}\n" +
                "规则：目标正好对应某个青色编号控件时 targetType 填 \"uia_mark\" 并填对应 markId；否则填 \"bbox\" 并给出准确的 0..1000 坐标。";

            string base64 = Convert.ToBase64String(capture.AnnotatedJpegBytes);
            string dataUri = "data:image/jpeg;base64," + base64;

            Dictionary<string, object> payload = new Dictionary<string, object>
            {
                { "model", settings.VisionModel },
                { "temperature", 0.2 },
                {
                    "messages",
                    new object[]
                    {
                        new Dictionary<string, object>
                        {
                            { "role", "system" },
                            { "content", systemPrompt }
                        },
                        new Dictionary<string, object>
                        {
                            { "role", "user" },
                            {
                                "content",
                                new object[]
                                {
                                    new Dictionary<string, object>
                                    {
                                        { "type", "text" },
                                        { "text", "用户问题：" + question + "\n\n" + marksSummary.ToString() }
                                    },
                                    new Dictionary<string, object>
                                    {
                                        { "type", "image_url" },
                                        {
                                            "image_url",
                                            new Dictionary<string, object> { { "url", dataUri } }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            };

            bool isMiniMax = (settings.VisionModel ?? "").IndexOf("minimax", StringComparison.OrdinalIgnoreCase) >= 0 ||
                (settings.VisionApiBase ?? "").IndexOf("minimax", StringComparison.OrdinalIgnoreCase) >= 0;
            if (isMiniMax)
            {
                // MiniMax-M3.1-Flash 默认 reasoning_effort=max，低预算会被 reasoning_content 耗尽导致 content 为空
                payload["max_completion_tokens"] = 2048;
                payload["reasoning_effort"] = "low";
            }
            else
            {
                payload["max_tokens"] = 2048;
            }

            string url = settings.VisionApiBase.TrimEnd('/') + "/chat/completions";
            Stopwatch sw = Stopwatch.StartNew();
            string respBody = postJsonFunc(url, apiKey, serializer.Serialize(payload), 60000);
            sw.Stop();

            string messageText = ExtractAssistantContent(respBody);
            VisionLocateResult parsed = ParseVisionLocateJson(messageText);
            parsed.ElapsedMs = sw.ElapsedMilliseconds;
            parsed.Model = settings.VisionModel;
            return parsed;
        }

        public static VisionLocateResult ParseVisionLocateJson(string rawContent)
        {
            VisionLocateResult res = new VisionLocateResult { RawContent = rawContent ?? "" };
            if (String.IsNullOrWhiteSpace(rawContent))
                throw new InvalidOperationException("视觉模型返回了空内容。");

            string cleaned = ThinkBlockRegex.Replace(rawContent, "").Trim();
            cleaned = StripMarkdownCodeFence(cleaned);

            string jsonObject = ExtractFirstJsonObject(cleaned);
            if (String.IsNullOrEmpty(jsonObject))
                throw new FormatException("无法从模型输出中提取 JSON 对象：" + Truncate(cleaned, 300));

            JavaScriptSerializer js = new JavaScriptSerializer();
            Dictionary<string, object> dict = js.Deserialize<Dictionary<string, object>>(jsonObject);
            if (dict == null)
                throw new FormatException("模型返回的 JSON 解析为空。");

            res.TargetType = GetStr(dict, "targetType");
            if (!String.Equals(res.TargetType, "uia_mark", StringComparison.OrdinalIgnoreCase) &&
                !String.Equals(res.TargetType, "bbox", StringComparison.OrdinalIgnoreCase))
            {
                res.TargetType = GetInt(dict, "markId") > 0 ? "uia_mark" : "bbox";
            }
            else
            {
                res.TargetType = res.TargetType.ToLowerInvariant();
            }

            res.MarkId = GetInt(dict, "markId");
            res.Title = GetStr(dict, "title");
            res.Explanation = GetStr(dict, "explanation");

            object bboxObj;
            if (dict.TryGetValue("bbox", out bboxObj) && bboxObj != null)
            {
                int[] coords = ExtractIntArray(bboxObj);
                if (coords.Length == 4)
                {
                    int x1 = Clamp(coords[0], 0, 1000);
                    int y1 = Clamp(coords[1], 0, 1000);
                    int x2 = Clamp(coords[2], 0, 1000);
                    int y2 = Clamp(coords[3], 0, 1000);
                    if (x2 < x1) { int t = x1; x1 = x2; x2 = t; }
                    if (y2 < y1) { int t = y1; y1 = y2; y2 = t; }
                    res.Bbox = new[] { x1, y1, x2, y2 };
                }
            }

            return res;
        }

        public static string ExtractAssistantContent(string respBody)
        {
            JavaScriptSerializer js = new JavaScriptSerializer();
            js.MaxJsonLength = 32 * 1024 * 1024;
            Dictionary<string, object> root = js.Deserialize<Dictionary<string, object>>(respBody);
            if (root == null) throw new InvalidOperationException("视觉接口返回空 JSON。");

            // 优先检查 MiniMax base_resp（部分业务错误会返回 HTTP 200 + 非零 status_code）
            object brObj;
            if (root.TryGetValue("base_resp", out brObj))
            {
                Dictionary<string, object> br = brObj as Dictionary<string, object>;
                if (br != null && br.ContainsKey("status_code") && br["status_code"] != null)
                {
                    int code = Convert.ToInt32(br["status_code"]);
                    if (code != 0)
                    {
                        string msgText = br.ContainsKey("status_msg") ? Convert.ToString(br["status_msg"]) : "";
                        throw new InvalidOperationException(
                            String.Format("视觉接口业务错误 [{0}] {1}", code, msgText));
                    }
                }
            }

            object choicesObj;
            if (!root.TryGetValue("choices", out choicesObj) || choicesObj == null)
                throw new InvalidOperationException("视觉接口响应缺少 choices：" + Truncate(respBody, 500));

            object[] choices = choicesObj as object[];
            if (choices == null)
            {
                System.Collections.ArrayList al = choicesObj as System.Collections.ArrayList;
                if (al != null) choices = al.ToArray();
            }
            if (choices == null || choices.Length == 0)
                throw new InvalidOperationException("视觉接口 choices 为空：" + Truncate(respBody, 500));

            Dictionary<string, object> first = choices[0] as Dictionary<string, object>;
            if (first == null || !first.ContainsKey("message"))
                throw new InvalidOperationException("视觉接口缺少 message：" + Truncate(respBody, 500));

            string finishReason = first.ContainsKey("finish_reason") ? Convert.ToString(first["finish_reason"]) : "";
            Dictionary<string, object> msg = first["message"] as Dictionary<string, object>;
            if (msg == null)
                throw new InvalidOperationException("视觉接口 message 为空：" + Truncate(respBody, 500));

            string contentStr = "";
            if (msg.ContainsKey("content") && msg["content"] != null)
            {
                contentStr = Convert.ToString(msg["content"]) ?? "";
            }

            if (String.IsNullOrWhiteSpace(contentStr))
            {
                string reasoning = msg.ContainsKey("reasoning_content") && msg["reasoning_content"] != null
                    ? Convert.ToString(msg["reasoning_content"])
                    : "";
                throw new InvalidOperationException(
                    String.Format("视觉接口 message.content 为空（finish_reason={0}, reasoning_len={1}）。原始响应：{2}",
                        finishReason,
                        reasoning.Length,
                        Truncate(respBody, 500)));
            }

            return contentStr;
        }

        private static string StripMarkdownCodeFence(string text)
        {
            string s = text.Trim();
            if (s.StartsWith("```", StringComparison.Ordinal))
            {
                int firstNl = s.IndexOf('\n');
                if (firstNl >= 0) s = s.Substring(firstNl + 1);
                int lastFence = s.LastIndexOf("```", StringComparison.Ordinal);
                if (lastFence >= 0) s = s.Substring(0, lastFence);
            }
            return s.Trim();
        }

        private static string ExtractFirstJsonObject(string s)
        {
            int start = s.IndexOf('{');
            if (start < 0) return "";

            int depth = 0;
            bool inStr = false;
            bool escape = false;
            for (int i = start; i < s.Length; i++)
            {
                char ch = s[i];
                if (inStr)
                {
                    if (escape) escape = false;
                    else if (ch == '\\') escape = true;
                    else if (ch == '"') inStr = false;
                    continue;
                }
                if (ch == '"') inStr = true;
                else if (ch == '{') depth++;
                else if (ch == '}')
                {
                    depth--;
                    if (depth == 0) return s.Substring(start, i - start + 1);
                }
            }
            return "";
        }

        private static int[] ExtractIntArray(object raw)
        {
            List<int> list = new List<int>();
            object[] arr = raw as object[];
            if (arr != null)
            {
                for (int i = 0; i < arr.Length; i++)
                {
                    double d;
                    if (Double.TryParse(Convert.ToString(arr[i]), out d))
                        list.Add((int)Math.Round(d));
                }
            }
            else
            {
                System.Collections.ArrayList al = raw as System.Collections.ArrayList;
                if (al != null)
                {
                    for (int i = 0; i < al.Count; i++)
                    {
                        double d;
                        if (Double.TryParse(Convert.ToString(al[i]), out d))
                            list.Add((int)Math.Round(d));
                    }
                }
            }
            return list.ToArray();
        }

        private static string GetStr(Dictionary<string, object> dict, string key)
        {
            object v;
            if (dict.TryGetValue(key, out v) && v != null) return Convert.ToString(v).Trim();
            return "";
        }

        private static int GetInt(Dictionary<string, object> dict, string key)
        {
            object v;
            if (dict.TryGetValue(key, out v) && v != null)
            {
                int n;
                if (Int32.TryParse(Convert.ToString(v), out n)) return n;
            }
            return 0;
        }

        private static int Clamp(int v, int min, int max)
        {
            if (v < min) return min;
            if (v > max) return max;
            return v;
        }

        private static string Truncate(string s, int max)
        {
            if (String.IsNullOrEmpty(s) || s.Length <= max) return s ?? "";
            return s.Substring(0, max) + "...";
        }
    }
}
