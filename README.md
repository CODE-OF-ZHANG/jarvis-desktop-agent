# 贾维斯 · Windows 独立助手

[启动贾维斯](bin/DesktopAssistant.exe) · [开发计划](JARVIS_PLAN.md) · [验收记录](ACCEPTANCE.md)

贾维斯常驻在 Windows 右下角的系统托盘，用文字或语音控制音量、音乐和专注计时，管理提醒，查询本机文件与 Lume 状态。桌面外观由 Lume 管理。助手可以独立运行。

## 第一次使用

1. 登录 Windows 后，双击 `bin\DesktopAssistant.exe`。如果没看到图标，展开任务栏右下角的隐藏图标。
2. 按 **Ctrl + Alt + Space**，输入「当前音量多少」，按 Enter。看到音量数值就说明本地指令已工作。也可单击托盘图标或再次双击程序打开文字窗口。
3. 默认使用快捷键语音。按一次 **Ctrl + Alt + J**，说「开始专注一分钟」，再按一次结束录音。到期后助手会弹出提醒卡。
4. 想直接喊名字，右键托盘图标，选「语音唤醒模式（离线监听）」，等语音识别就绪后说「嘿，贾维斯，当前音量多少」。想释放麦克风，在文字窗口选「关麦，仅文字」。

右键托盘图标可切换「开机自启」。它决定当前用户登录后是否启动助手。语音模式单独保存，只有助手已运行且处于语音唤醒模式时才能直接喊名字。关闭文字窗口后助手仍在托盘运行，点击「退出助手」才会结束常驻。

| 默认快捷键 | 操作 |
| --- | --- |
| `Ctrl + Alt + Space` | 文字输入，Enter 提交，Shift + Enter 换行 |
| `Ctrl + Alt + J` | 开始或结束一次语音输入，关麦时无效 |
| `Ctrl + Alt + K` | 鼠标指向前台窗口的非敏感按钮或短文本，按需请求圈注讲解 |
| `Esc` | 收起屏幕标注 |

## 可以直接试的指令

| 想做什么 | 示例 | 使用条件 |
| --- | --- | --- |
| 音量和音乐 | 「音量调到三十」「暂停音乐」「下一首」 | 播控需要已有的 Windows 媒体会话，按歌名搜索播放尚未接入 |
| 专注和休息 | 「开始专注25分钟」「暂停专注」「继续专注」「十分钟后提醒我喝水」 | 助手退出期间无法弹卡，重新启动后可恢复专注 |
| 当天安排 | 「今天有什么安排」 | 文字窗口可设每日简报时间，勾选后保存 |
| 本地搜索 | 「把工作目录改成 D:\项目」「找一下项目目录里昨天改过的文档」 | 换成真实目录，只查文件元数据。Everything 不可用时可在小目录中限量查找 |
| 分屏 | 「把 VS Code 放左边，浏览器放右边」「撤销分屏」 | 两个应用需已打开且窗口可唯一识别 |
| 组合 | 「新建组合 开始工作：打开 VS Code；打开浏览器；开始专注25分钟」 | 先说「预览组合 开始工作」核对，再说「开始工作」执行 |
| Lume 查询 | 「Lume 开启了哪些组件」「Lume 时钟可以换成哪些样式」 | 只读本机可用数据。修改样式需明确指定目标并单次授权，真实操作未实测 |

**微信与 QQ** 只说「打开微信」会尝试恢复现有窗口，失败后可能再次启动客户端。「用 QQ 给张三发消息说收到」会先尝试准备草稿。检测到后台进程却找不到主窗口时，需先从托盘打开。核对收件人和正文后，在 15 秒内点击或说「确认发送」才会提交。取消或超时不发送，可能留下草稿。真实客户端兼容性尚未验证。

## 离线使用与数据

语音识别在本机完成。普通问答、语音合成、天气和视觉分析可能联网或计费。看屏和选区、剪贴板分析会在提交材料前单独请求同意。普通问答不提供实时网页检索。

如需禁用云端请求，先退出正在运行的助手，再在项目根目录的 PowerShell 中执行下列命令。离线启动沿用已保存的麦克风模式。

```powershell
& .\bin\DesktopAssistant.exe --offline --tray
```

- 设置、提醒、专注状态与天气缓存默认位于 `%LOCALAPPDATA%\DesktopAssistant`。密钥由 Windows 当前用户加密保存。托盘菜单可以打开数据目录。
- 本地音量、专注等指令无需模型密钥。要配置云端功能，可在项目根目录运行 `.\bin\DesktopAssistant.exe set-key`，按提示输入。视觉和天气分别附加 `--vision-key`、`--amap-key`。
- 若快捷键冲突，单击托盘图标打开文字窗口。若语音不可用，检查 Windows 麦克风权限、Python 路径、监听脚本与本地模型。运行 `.\bin\DesktopAssistant.exe status` 可核对配置，输出可能包含个人信息。

## 构建和复验

本机使用 Windows、.NET Framework 4.8 和系统 C# 编译器。运行时保留 `bin`、`listener` 和 `freefall` 三个同级目录。语音还需要 Python 3.10+、`listener\lib` 和 `listener\models`（首次克隆仓库后可运行 `.\listener\setup_listener.ps1` 自动安装依赖并下载离线模型）。Freefall 相关功能使用本机安装的 0.3.2 版。

退出助手后，从项目根目录运行。编译结果位于 `bin\DesktopAssistant.exe`。

```powershell
powershell.exe -NoProfile -File .\build.ps1 -Test
$python = if ($env:JARVIS_PYTHON_PATH) { $env:JARVIS_PYTHON_PATH.Trim().Trim('"') } else { 'python.exe' }
& $python -I -B -X utf8 .\listener\listen.py --unit-test
```

如 Python 未加入 `PATH`，请设置指向解释器的环境变量 `JARVIS_PYTHON_PATH`。要复验托盘、专注恢复和简报，在交互式 Windows 桌面执行下列脚本。测试约两分钟，临时显示窗口，使用隔离配置、离线模式并关闭麦克风。

```powershell
powershell.exe -NoProfile -File .\tests\standalone.ps1
```

## 模块目录结构

```text
jarvis-desktop-agent/
├─ build.ps1                 # 递归编译 src，-Test 只额外编译 tests/Unit，探针按需构建
├─ src/
│  ├─ App/                   # 程序入口、常驻生命周期、配置与路径探测
│  ├─ Core/                  # 共享接口、ISkillHandler/SkillRegistry、管道契约
│  ├─ Brain/                 # 大模型大脑、意图路由、上下文与情绪解析
│  ├─ Voice/                 # TTS 合成与离线语音监听宿主
│  ├─ UI/                    # 按需浮卡、托盘菜单与快捷对话框
│  ├─ Memory/                # F5 长期记忆与自定义组合指令
│  └─ Skills/                # 独立能力域（Apps / Media / Search / System / Lume / Vision / Automation）
├─ listener/                 # 离线唤醒与语音识别（lib/ 与 models/ 不入库，附 requirements.txt）
├─ freefall/                 # 窗口隔离视觉操作适配层
└─ tests/
   ├─ Unit/                  # T01–T35 单元测试
   └─ Probes/                # 交互式窗口与性能探针
```

根目录 `.gitignore` 排除了本地备份、构建产物、离线模型和助手常用数据文件。使用 `--data-dir` 时优先将个人数据放在仓库外，发布前检查待提交清单。恢复范围见[验收记录中的回退说明](ACCEPTANCE.md#改动和回退)。
