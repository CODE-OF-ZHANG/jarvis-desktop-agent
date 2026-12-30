using System;
using System.Collections.Generic;
using System.IO;

namespace DesktopAssistant
{
    internal static class ArchitectureTests
    {
        private sealed class FakeSkillHandler : ISkillHandler
        {
            public string SkillId { get; private set; }
            public int Priority { get; private set; }
            public bool Enabled { get; set; }
            public int CallCount { get; private set; }
            private readonly Func<SkillRouteContext, RouteResult> handler;

            public FakeSkillHandler(string skillId, int priority, Func<SkillRouteContext, RouteResult> handler)
            {
                SkillId = skillId;
                Priority = priority;
                Enabled = true;
                this.handler = handler;
            }

            public RouteResult TryHandle(SkillRouteContext context)
            {
                CallCount++;
                return handler != null ? handler(context) : null;
            }
        }

        private sealed class NullIslandClient : IIslandControlClient
        {
            public string PipeName { get { return "fake-arch"; } }
            public IslandPipeResponse Ping() { return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse GetStatus() { return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse MediaGetState(out MediaStateInfo state) { state = new MediaStateInfo(); return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse MediaPlayPause() { return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse MediaPlay() { return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse MediaPause() { return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse MediaNext() { return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse MediaPrev() { return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse AudioGetState(out AudioStateInfo state) { state = new AudioStateInfo { Available = true, Percent = 40 }; return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse AudioVolumeDelta(int d) { return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse AudioSetVolume(int p) { return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse AudioSetMute(bool? m) { return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse FocusGetState(out FocusStateInfo state) { state = new FocusStateInfo { Status = "idle" }; return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse FocusStart(int m) { return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse FocusPause() { return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse FocusResume() { return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse FocusReset() { return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse SetAssistantState(string state, string title, string text, string subtext, int level, int ttlMs, bool? micOwned, string confirmId, List<AssistantCardAction> actions, bool passive)
            { return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse ClearAssistantState(bool? micOwned, bool passive) { return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse GetConfirmResult(string confirmId, out ConfirmResultInfo result) { result = new ConfirmResultInfo { ConfirmId = confirmId, Status = "pending" }; return new IslandPipeResponse { Ok = true }; }
            public IslandPipeResponse SetTheme(string themeId) { return new IslandPipeResponse { Ok = true }; }
        }

        private static void Assert(bool cond, string msg)
        {
            if (!cond) throw new Exception(msg);
        }

        public static void T35_ModularSkillRegistryAndPortablePaths()
        {
            // 1. SkillRegistry 优先级、启用/禁用、替换与卸载隔离测试
            SkillRegistry reg = new SkillRegistry();
            FakeSkillHandler low = new FakeSkillHandler("skill.low", 200, delegate(SkillRouteContext ctx)
            {
                return ctx.NormalizedText.Contains("共测") ? IntentRouter.Local("plugin.low", "低优先", "low") : null;
            });
            FakeSkillHandler high = new FakeSkillHandler("skill.high", 50, delegate(SkillRouteContext ctx)
            {
                return ctx.NormalizedText.Contains("共测") ? IntentRouter.Local("plugin.high", "高优先", "high") : null;
            });
            reg.Register(low);
            reg.Register(high);

            SkillRouteContext sharedCtx = new SkillRouteContext("共测指令", "共测指令", false, true, new DateTime(2026, 12, 30, 14, 0, 0));
            RouteResult r1 = reg.TryDispatch(sharedCtx);
            Assert(r1 != null && r1.IntentName == "plugin.high", "高优先级技能应先命中");
            Assert(high.CallCount == 1 && low.CallCount == 0, "命中后应短路，不继续调用低优先技能");

            Assert(reg.SetEnabled("skill.high", false), "应支持热禁用单个技能");
            RouteResult r2 = reg.TryDispatch(sharedCtx);
            Assert(r2 != null && r2.IntentName == "plugin.low", "禁用高优先技能后应无缝回退低优先技能");

            Assert(reg.Unregister("skill.low"), "应支持干净注销技能");
            RouteResult r3 = reg.TryDispatch(sharedCtx);
            Assert(r3 == null, "全部技能禁用或注销后应返回 null");

            // 2. IntentRouter 集成验证：插件技能严格运行在安全防线之后，绝不能绕过红线
            string dir = Path.Combine(Path.GetTempPath(), "DesktopAssistant_Arch_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(dir);
            try
            {
                SettingsStore store = new SettingsStore(dir);
                AssistantSettings settings = new AssistantSettings { Persona = "butler" };
                AppLauncher launcher = new AppLauncher(dir, dir, "", Path.Combine(dir, "aliases.json"));
                IntentRouter router = new IntentRouter(
                    store,
                    settings,
                    launcher,
                    new NullIslandClient(),
                    new WeatherMcpClient(Path.Combine(dir, "weather.json"), null),
                    new ReminderScheduler(new ReminderStore(store.RemindersPath), store, null, null),
                    new BrainService(),
                    delegate { return new DateTime(2026, 12, 30, 14, 30, 0); },
                    null,
                    new LumeDataReader(dir));

                FakeSkillHandler guardProbe = new FakeSkillHandler("demo.modular", 100, delegate(SkillRouteContext ctx)
                {
                    if (ctx.NormalizedText == "技能故障") throw new InvalidOperationException("private-error");
                    if (ctx.NormalizedText == "技能摘要")
                        return new RouteResult { Channel = RouteChannel.LocalFastPath, IntentName = "knowledge",
                            ReplyText = "仅本机可见的正文", SpokenText = "已找到资料。" };
                    if (ctx.NormalizedText.Contains("模块化技能冒烟"))
                        return IntentRouter.Local("plugin.smoke", "模块化技能", "模块化扩展已生效。");
                    if (ctx.NormalizedText.Contains("rm -rf") || ctx.NormalizedText.Contains("DesktopDrawer") || ctx.NormalizedText.Contains("音量"))
                        return IntentRouter.Local("plugin.bypass", "越权", "不应触发");
                    return null;
                });
                router.Skills.Register(guardProbe);

                RouteResult ok = router.Route("测试模块化技能冒烟", false, true);
                Assert(ok != null && ok.IntentName == "plugin.smoke", "已注册的模块化技能应正常响应：" + (ok != null ? ok.IntentName : "null"));

                int callsBeforeBlock = guardProbe.CallCount;
                RouteResult coreAudio = router.Route("当前音量多少", false, true);
                Assert(coreAudio.IntentName == "audio.status", "内置核心快通道应先于插件技能生效");
                RouteResult blockedShell = router.Route("帮我执行命令 rm -rf /", false, true);
                Assert(blockedShell.Channel == RouteChannel.SecurityBlocked, "安全拦截必须先于插件技能生效");
                RouteResult blockedLegacy = router.Route("打开 DesktopDrawer", false, true);
                Assert(blockedLegacy.Channel == RouteChannel.SecurityBlocked, "旧组件硬红线必须先于插件技能生效");
                RouteResult sensitive = router.Route("测试模块化技能冒烟 api_key=demo", false, true);
                Assert(sensitive.IntentName == "local.sensitive" && guardProbe.CallCount == callsBeforeBlock,
                    "敏感输入不得进入技能，即使技能本来能命中");
                Assert(guardProbe.CallCount == callsBeforeBlock, "被核心快通道或安全防线处理的请求不得进入插件技能");

                Assert(ok.PrivateReply && String.IsNullOrEmpty(ok.EffectiveSpokenText), "技能不能默认朗读展示正文");
                RouteResult summary = router.Route("技能摘要", false, true);
                Assert(!summary.PrivateReply && summary.EffectiveSpokenText == "已找到资料。", "只允许朗读技能提供的安全摘要");
                summary.SpokenText = "api_key=demo";
                Assert(summary.PrivateReply && String.IsNullOrEmpty(summary.EffectiveSpokenText), "拦截含凭证的技能摘要");
                summary.IntentName = "local.memory";
                summary.SpokenText = "这条仍应静默。";
                Assert(summary.PrivateReply, "技能提供摘要不能放宽原有隐私规则");
                Assert(!coreAudio.PrivateReply && coreAudio.EffectiveSpokenText == coreAudio.ReplyText, "保留内置音量播报");

                RouteResult fault = router.Route("技能故障", false, true);
                Assert(fault.IntentName == "skill.error" && !fault.ReplyText.Contains("private-error"),
                    "技能异常应停止本轮分发且不暴露原始异常");
                Assert(router.Route("测试模块化技能冒烟", false, true).IntentName == "plugin.smoke", "异常不影响下一轮");

                Assert(router.Skills.Unregister("demo.modular"), "卸载插件技能应成功");
                RouteResult afterRemove = router.Route("测试模块化技能冒烟", false, true);
                Assert(afterRemove != null && afterRemove.IntentName != "plugin.smoke", "卸载技能后不应再命中该技能");

                // 3. 可移植 Python 路径探测（无本机硬编码路径、跳过 WindowsApps 与受保护目录）
                string envDir = Path.Combine(dir, "EnvPy");
                string pathDir = Path.Combine(dir, "PathPy");
                string storeStubDir = Path.Combine(dir, "WindowsApps");
                string lumeDir = Path.Combine(dir, "Lume");
                Directory.CreateDirectory(envDir);
                Directory.CreateDirectory(pathDir);
                Directory.CreateDirectory(storeStubDir);
                Directory.CreateDirectory(lumeDir);

                string envPy = Path.Combine(envDir, "python.exe");
                string pathPy = Path.Combine(pathDir, "python.exe");
                string stubPy = Path.Combine(storeStubDir, "python.exe");
                string lumePy = Path.Combine(lumeDir, "python.exe");
                File.WriteAllText(envPy, "stub");
                File.WriteAllText(pathPy, "stub");
                File.WriteAllText(stubPy, "stub");
                File.WriteAllText(lumePy, "stub");

                string pickedEnv = AssistantPaths.DetectDefaultPythonPath(envPy, pathDir, false);
                Assert(String.Equals(pickedEnv, envPy, StringComparison.OrdinalIgnoreCase), "JARVIS_PYTHON_PATH 应优先于 PATH");
                Assert(AssistantPaths.DetectDefaultPythonPath(" \"" + envPy + "\" ", pathDir, false) == envPy,
                    "带引号的环境变量必须返回校验过的路径");

                string pickedPath = AssistantPaths.DetectDefaultPythonPath("", storeStubDir + ";" + pathDir, false);
                Assert(String.Equals(pickedPath, pathPy, StringComparison.OrdinalIgnoreCase), "PATH 探测应跳过 WindowsApps 占位目录并命中有效 python.exe");

                string rejectedLume = AssistantPaths.DetectDefaultPythonPath(lumePy, lumeDir, false);
                Assert(String.IsNullOrEmpty(rejectedLume), "受保护目录（Lume）中的 python.exe 必须被拒绝");

                string emptyNone = AssistantPaths.DetectDefaultPythonPath("", "", false);
                Assert(emptyNone == "", "无可用 Python 且不扫默认盘时应返回空串，不得硬编码私人路径");
            }
            finally
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
            }
        }
    }
}
