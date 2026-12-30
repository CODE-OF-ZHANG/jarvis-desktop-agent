# Run in an interactive Windows PowerShell session after build.ps1 -Test.
$ErrorActionPreference = 'Stop'
$base = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $base 'bin\DesktopAssistant.exe'
$data = Join-Path $base ('obj\standalone-' + [Guid]::NewGuid().ToString('N'))
$state = Join-Path $data 'focus.json'
$previous = @(Get-Process -Name DesktopAssistant -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Id)
$legacyNames = 'DesktopDrawer', 'DesktopIsland', 'DesktopDock', 'DesktopHud', 'DesktopSuite'
$legacy = @(Get-Process -Name $legacyNames -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Id)
$assembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($exe))
if (!$assembly.GetType('DesktopAssistant.FocusPipe') -or
    !$assembly.GetType('DesktopAssistant.Program').GetMethod('ControlLocal', [Reflection.BindingFlags]'Static,NonPublic')) {
    throw '请先构建独立版。'
}
$assembly.GetType('DesktopAssistant.AssistantPaths').GetMethod('RequireWritable').Invoke($null, [string[]]@($data))
if (!('DesktopAssistant.StandaloneProbe' -as [type])) {
    Add-Type -Path (Join-Path $PSScriptRoot 'Probes\StandaloneProbe.cs') -ReferencedAssemblies WindowsBase,UIAutomationClient,UIAutomationTypes
}
New-Item -ItemType Directory -Path $data | Out-Null
$settings = Join-Path $data 'settings.json'
@{
    WakeMode = 'off'; MuteTts = $true; FallbackSystemTts = $false; EnableSoundEffects = $false
    RemindersEnabled = $false; EnableL2ScreenExplain = $false; EnableL2ActionAgent = $false
} | ConvertTo-Json | Set-Content -Encoding UTF8 -LiteralPath $settings
Write-Host "隔离目录 $data，已有助手 $($previous.Count)，已有旧进程 $($legacy.Count)"

function Start-ProbeTray {
    Start-Process -FilePath $exe -WindowStyle Hidden -PassThru -ArgumentList "--data-dir `"$data`" --offline --tray"
}
function Invoke-ProbeCli {
    $output = & $exe --data-dir $data @args
    if ($LASTEXITCODE -ne 0) { throw "CLI 失败，退出码 $LASTEXITCODE，子命令 $($args[0])" }
    return ($output -join "`n")
}
function Wait-TextDialog([bool]$open) {
    for ($i = 0; $i -lt 50; $i++) {
        if ($tray.HasExited) { throw '常驻实例提前退出。' }
        if ([DesktopAssistant.StandaloneProbe]::IsOpen($tray.Id) -eq $open) { return }
        Start-Sleep -Milliseconds 100
    }
    throw '文字窗口状态未按预期变化。'
}
function Open-ProbeDialog {
    $second = Start-ProbeTray
    if (!$second.WaitForExit(5000)) {
        $second.Kill()
        throw '相同目录的第二实例未退出。'
    }
    if ($second.ExitCode -ne 0) { throw '二次启动失败。' }
    Wait-TextDialog $true
}
function Stop-ProbeTray {
    if (!$tray -or $tray.HasExited) { return }
    try {
        if (![DesktopAssistant.StandaloneProbe]::IsOpen($tray.Id)) { Open-ProbeDialog }
        [void][DesktopAssistant.StandaloneProbe]::Exit($tray.Id)
    } finally {
        if (!$tray.WaitForExit(5000)) {
            # Only the process object returned by our own Start-Process.
            $tray.Kill()
            throw '测试实例退出失败，已仅回收本次测试实例。'
        }
    }
    if ($tray.ExitCode -ne 0) { throw '常驻实例退出码异常。' }
}
function Wait-ProbeFocus([string]$expected) {
    for ($i = 0; $i -lt 10; $i++) {
        if ($tray.HasExited) { throw '常驻实例未就绪。' }
        $result = & $exe --data-dir $data island focus status
        if ($LASTEXITCODE -eq 0 -and ($result -join ' ') -match "status=$expected, remainingMs=(\d+)") {
            return [long]$Matches[1]
        }
        Start-Sleep -Milliseconds 200
    }
    throw "专注状态不是 $expected"
}
function Test-ProbeOffline {
    $output = & $exe --data-dir $data island focus start 1
    if ($LASTEXITCODE -eq 0 -or ($output -join ' ') -notmatch 'assistant_offline|先启动') {
        throw '无实例时未明确拒绝启动专注。'
    }
}
function Get-ProbeRound { Get-Content -Raw -Encoding UTF8 -LiteralPath $state | ConvertFrom-Json }

$tray = $null
try {
    Test-ProbeOffline
    $tray = Start-ProbeTray
    [void](Wait-ProbeFocus idle)
    if (![DesktopAssistant.StandaloneProbe]::IsIdle($tray.Id)) { throw '空闲有可见窗口。' }
    Open-ProbeDialog
    if ((Get-Content -Raw -Encoding UTF8 -LiteralPath $settings | ConvertFrom-Json).WakeMode -ne 'off') { throw '关麦模式改变。' }
    [void][DesktopAssistant.StandaloneProbe]::CloseText($tray.Id)
    Wait-TextDialog $false
    if ([DesktopAssistant.StandaloneProbe]::TriggerText($tray.Id)) {
        Wait-TextDialog $true
        [void][DesktopAssistant.StandaloneProbe]::CloseText($tray.Id)
        Wait-TextDialog $false
        Write-Host 'V1 定向 WM_HOTKEY 已打开文本指令窗口（未注入全局按键）。'
    } else { Write-Warning '未发现本次实例的文字热键窗口，热键冲突或未注册。' }
    Write-Host 'V1 空闲无可见窗口，关麦后二启可打开文字指令。'

    [void](Invoke-ProbeCli ask '开始专注1分钟' --offline --no-llm --no-tts)
    [void](Invoke-ProbeCli ask '专注还剩多久' --offline --no-llm --no-tts)
    $remaining = Wait-ProbeFocus running
    if ($remaining -le 0 -or $remaining -gt 60000) { throw '一分钟专注的剩余时间异常。' }
    [void](Invoke-ProbeCli ask '暂停专注' --offline --no-llm --no-tts)
    $paused = Wait-ProbeFocus paused
    $round = (Get-ProbeRound).Instance
    Stop-ProbeTray
    Test-ProbeOffline
    $tray = Start-ProbeTray
    if ((Wait-ProbeFocus paused) -ne $paused -or (Get-ProbeRound).Instance -ne $round) { throw '暂停跨重启丢时或换轮。' }
    [void](Invoke-ProbeCli ask '继续专注' --offline --no-llm --no-tts)
    [void](Wait-ProbeFocus running)
    Write-Host "V2/V16 独立 CLI 查询 $remaining ms，暂停重启后仍为 $paused ms，已继续。"

    # Delta zero writes back the exact endpoint scalar, avoiding percent rounding and unmute.
    $missing = @()
    try {
        $before = Invoke-ProbeCli island audio status
        [void](Invoke-ProbeCli island audio delta 0)
        if ($before -ne (Invoke-ProbeCli island audio status)) { throw '设备、音量或静音状态已改变。' }
        Write-Host 'V2 音量同值写入后读数一致。'
    } catch { $missing += 'CoreAudio'; Write-Warning $_.Exception.Message }
    try {
        $media = Invoke-ProbeCli island media status
        Write-Host "V2 播放器查询成功，在播 $($media -match 'playing=True')，未切歌。"
    } catch { $missing += 'SMTC'; Write-Warning $_.Exception.Message }
    $expiry = [DateTime]::UtcNow.AddSeconds(65)
    while ([DateTime]::UtcNow -lt $expiry -and !(Get-ProbeRound).FinishedNotified) { Start-Sleep -Milliseconds 250 }
    $finished = Get-ProbeRound
    if ($finished.Status -ne 'finished' -or $finished.Instance -ne $round) { throw '专注未正常到期。' }
    if (!$finished.FinishedNotified) { Write-Warning '提醒尚未展示，请检查锁屏、全屏或其他免打扰状态。' }
    Start-Sleep -Milliseconds 1000
    $visible = [DesktopAssistant.StandaloneProbe]::HasCompletion($tray.Id)
    [void](Wait-ProbeFocus finished)
    Stop-ProbeTray
    # Do not put real Lume tasks on screen in a probe.
    $reader = [Activator]::CreateInstance($assembly.GetType('DesktopAssistant.LumeDataReader'))
    $activeDir = $reader.ResolveActiveDataDirectory()
    $canBrief = $false
    if ($activeDir) {
        $tasks = Join-Path $activeDir 'Widgets\todo-data\local'
        $canBrief = (Test-Path -LiteralPath $tasks -PathType Container) -and !(Get-ChildItem -LiteralPath $tasks -Force)
    }
    if ($canBrief) {
        $cfg = Get-Content -Raw -Encoding UTF8 -LiteralPath $settings | ConvertFrom-Json
        $cfg | Add-Member -NotePropertyName BriefingTime -NotePropertyValue '00:00' -Force
        $cfg | ConvertTo-Json | Set-Content -Encoding UTF8 -LiteralPath $settings
    }
    $tray = Start-ProbeTray
    [void](Wait-ProbeFocus finished)
    Start-Sleep -Milliseconds 1200
    if ($finished.FinishedNotified -and ((Get-ProbeRound).Revision -ne $finished.Revision -or [DesktopAssistant.StandaloneProbe]::HasCompletion($tray.Id))) {
        throw '重启后重复到期。'
    }
    Write-Host "V16 到期已持久化，通知已确认 $($finished.FinishedNotified)，到期浮卡可见 $visible。"
    if ($canBrief) {
        $stamp = Join-Path $data 'briefing-day.txt'
        $until = [DateTime]::UtcNow.AddSeconds(32)
        while (!(Test-Path -LiteralPath $stamp) -and [DateTime]::UtcNow -lt $until) { Start-Sleep -Milliseconds 250 }
        if (!(Test-Path -LiteralPath $stamp) -or (Get-Content -LiteralPath $stamp) -ne (Get-Date -Format yyyyMMdd)) {
            throw '没有收到今日简报，请检查锁屏、全屏等免打扰状态。'
        }
        $shown = (Get-Item -LiteralPath $stamp).LastWriteTimeUtc
        Stop-ProbeTray
        $tray = Start-ProbeTray
        [void](Wait-ProbeFocus finished)
        Start-Sleep -Seconds 17
        if ((Get-Item -LiteralPath $stamp).LastWriteTimeUtc -ne $shown -or ![DesktopAssistant.StandaloneProbe]::IsIdle($tray.Id)) {
            throw '同日重启后出现重复简报或未收起的窗口。'
        }
        Write-Host 'V11 离线定时简报已展示，同日重启后未重复。'
    } else { Write-Warning 'V11 跳过真实定时简报，未确认 Lume 待办目录为空。' }
    if ((Invoke-ProbeCli ask '新建组合 计时验收：开始专注2分钟；暂停专注' --offline --no-llm --no-tts) -notmatch '已保存' -or
        (Invoke-ProbeCli ask '预览组合 计时验收' --offline --no-llm --no-tts) -notmatch '暂停专注' -or
        (Invoke-ProbeCli ask '计时验收' --offline --no-llm --no-tts) -notmatch '已完成' -or
        (Wait-ProbeFocus paused) -le 60000 -or (Get-ProbeRound).Instance -eq $round) {
        throw 'V9 组合未在到期后按顺序开始并暂停新一轮。'
    }
    $round = (Get-ProbeRound).Instance
    [void](Invoke-ProbeCli ask '计时验收' --offline --no-llm --no-tts)
    if ((Get-ProbeRound).Instance -ne $round) { throw 'V9 重复触发改变了专注轮次。' }
    [void](Invoke-ProbeCli island focus reset)
    [void](Wait-ProbeFocus idle)
    if ((Invoke-ProbeCli ask '编辑组合 计时验收：开始专注3分钟' --offline --no-llm --no-tts) -notmatch '已保存' -or
        (Invoke-ProbeCli ask '删除组合 计时验收' --offline --no-llm --no-tts) -notmatch '已删除') { throw 'V9 编辑或删除失败。' }
    Write-Host 'V9 多进程组合预览、执行、暂停、防重、编辑与删除通过。'
} finally { Stop-ProbeTray }
Test-ProbeOffline
if (Get-Process -Name $legacyNames -ErrorAction SilentlyContinue | Where-Object { $legacy -notcontains $_.Id }) {
    throw '检测到新增旧组件进程，需检查来源。'
}
Write-Host '验收结束，本次测试实例与管道均已退出。'
if ($missing.Count) { throw "V2 部分未通过 $($missing -join '、')" }
