param(
    [string] $PythonPath = '',
    [switch] $SkipPip,
    [switch] $SkipModels,
    [switch] $SkipSelfTest
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
$baseDir = $PSScriptRoot
$libDir = Join-Path $baseDir 'lib'
$modelsDir = Join-Path $baseDir 'models'

if ([string]::IsNullOrWhiteSpace($PythonPath)) {
    if (-not [string]::IsNullOrWhiteSpace($env:JARVIS_PYTHON_PATH) -and (Test-Path -LiteralPath $env:JARVIS_PYTHON_PATH)) {
        $PythonPath = $env:JARVIS_PYTHON_PATH
    } else {
        $candidates = @(Get-Command python -All -ErrorAction SilentlyContinue | Where-Object { $_.Source -and $_.Source -notmatch '\\WindowsApps\\' } | Select-Object -ExpandProperty Source)
        if ($candidates.Count -gt 0) {
            $PythonPath = $candidates[0]
        }
    }
}

function Download-File([string] $Url, [string] $OutFile) {
    $curl = Get-Command curl.exe -ErrorAction SilentlyContinue
    if ($curl) {
        & $curl.Source -fL --retry 3 --connect-timeout 20 -o $OutFile $Url
        if ($LASTEXITCODE -eq 0 -and (Test-Path -LiteralPath $OutFile)) { return }
    }
    Invoke-WebRequest -Uri $Url -OutFile $OutFile -UseBasicParsing
}

if ([string]::IsNullOrWhiteSpace($PythonPath) -or -not (Test-Path -LiteralPath $PythonPath)) {
    throw "未找到可用 Python，请传入 -PythonPath <路径> 或设置 JARVIS_PYTHON_PATH 环境变量：$PythonPath"
}

New-Item -ItemType Directory -Path $libDir, $modelsDir -Force | Out-Null

if (-not $SkipPip) {
    Write-Host "[1/2] 正在隔离安装 requirements.txt 到 $libDir ..."
    $reqFile = Join-Path $baseDir 'requirements.txt'
    if (Test-Path -LiteralPath $reqFile) {
        & $PythonPath -m pip install --upgrade --target $libDir -r $reqFile
    } else {
        & $PythonPath -m pip install --upgrade --target $libDir sherpa-onnx sounddevice numpy
    }
    if ($LASTEXITCODE) { throw 'pip 隔离安装失败' }
}

if (-not $SkipModels) {
    $vadUrl = 'https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/silero_vad.onnx'
    $vadPath = Join-Path $modelsDir 'silero_vad.onnx'
    if (-not (Test-Path -LiteralPath $vadPath)) {
        Write-Host "[2/2] 正在下载 silero_vad.onnx ..."
        Download-File $vadUrl $vadPath
    } else {
        Write-Host "[2/2] silero_vad.onnx 已存在，跳过下载。"
    }

    $paraDir = Join-Path $modelsDir 'sherpa-onnx-paraformer-zh-small-2024-03-09'
    $paraTokens = Join-Path $paraDir 'tokens.txt'
    if (-not (Test-Path -LiteralPath $paraTokens)) {
        $archiveUrl = 'https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-paraformer-zh-small-2024-03-09.tar.bz2'
        $archivePath = Join-Path $modelsDir 'sherpa-onnx-paraformer-zh-small-2024-03-09.tar.bz2'
        Write-Host "[2/2] 正在下载 Paraformer 中文离线小模型 ..."
        Download-File $archiveUrl $archivePath
        Write-Host "[2/2] 正在解压 Paraformer 模型 ..."
        & $PythonPath -c "import tarfile, sys; tf = tarfile.open(sys.argv[1], 'r:bz2'); tf.extractall(sys.argv[2]); tf.close()" $archivePath $modelsDir
        if ($LASTEXITCODE) { throw '解压 Paraformer 模型失败' }
        Remove-Item -LiteralPath $archivePath -Force -ErrorAction SilentlyContinue
    } else {
        Write-Host "[2/2] Paraformer 中文小模型已存在，跳过下载。"
    }
}

if (-not $SkipSelfTest) {
    Write-Host '[自检] 运行 listen.py --self-test ...'
    & $PythonPath (Join-Path $baseDir 'listen.py') --self-test
    if ($LASTEXITCODE) { throw 'listen.py --self-test 失败' }
}
Write-Host 'DesktopAssistant 独立离线语音环境安装步骤完成。'
