param([switch] $Run, [string] $EverythingPath = $env:EVERYTHING_EXE)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$client = Join-Path $root 'bin\DesktopAssistant.exe'
if (-not $EverythingPath) {
    $EverythingPath = (Get-Command Everything.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1).Source
}
if (-not $EverythingPath) { $EverythingPath = Join-Path $env:ProgramFiles 'Everything\Everything.exe' }
if (-not (Test-Path -LiteralPath $EverythingPath -PathType Leaf)) {
    throw 'Everything.exe not found. Pass -EverythingPath or set EVERYTHING_EXE.'
}
$everything = (Get-Item -LiteralPath $EverythingPath).FullName
$obj = Join-Path $root 'obj'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$source = Join-Path $PSScriptRoot 'Probes\EverythingAcceptance.cs'
if (-not (Test-Path -LiteralPath $client -PathType Leaf)) { throw 'Build DesktopAssistant first.' }
if (-not (Test-Path -LiteralPath $compiler -PathType Leaf)) { throw 'Missing .NET Framework x64 compiler.' }
$pin = [regex]::Match([IO.File]::ReadAllText($source), 'KnownBinary = "([0-9A-F]{64})"').Groups[1].Value
if ((Get-FileHash -LiteralPath $everything -Algorithm SHA256).Hash -cne $pin) { throw 'Unverified Everything executable.' }
if (-not $Run) {
    Write-Output 'PASS V10 read-only preflight: client and compiler present, pinned Everything 1.4.1.1032 file matched. No launch or IPC test.'
    return
}
if (-not (Test-Path -LiteralPath $obj)) { New-Item -ItemType Directory -Path $obj | Out-Null }
for ($dir = Get-Item -LiteralPath $obj; $dir; $dir = $dir.Parent) {
    if ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Linked test directory.' }
}

function Get-EverythingState {
    # Metadata only. Do not open any existing index or settings file.
    foreach ($folder in @((Split-Path -Parent $everything), "$env:APPDATA\Everything", "$env:LOCALAPPDATA\Everything")) {
        foreach ($name in 'Everything.ini','Everything.db') {
            $file = Get-Item -LiteralPath (Join-Path $folder $name) -ErrorAction SilentlyContinue
            if ($file) { "$($file.FullName)|$($file.Length)|$($file.LastWriteTimeUtc.Ticks)" }
        }
    }
}

$probe = Join-Path $obj ('EverythingAcceptance-' + [guid]::NewGuid().ToString('N') + '.exe')
try {
    & $compiler /nologo /platform:x64 /codepage:65001 /define:EVERYTHING_ACCEPTANCE "/out:$probe" $source
    if ($LASTEXITCODE) { throw 'V10 probe compilation failed.' }
    $before = (Get-EverythingState) -join "`n"
    try {
        & $probe $client $everything
        if ($LASTEXITCODE) { throw "V10 IPC probe failed ($LASTEXITCODE)." }
    } finally {
        if ($before -cne ((Get-EverythingState) -join "`n")) { throw 'Existing Everything INI or DB metadata changed.' }
        Write-Output 'PASS V10 existing INI/DB metadata unchanged.'
    }
} finally {
    if (Test-Path -LiteralPath $probe -PathType Leaf) { Remove-Item -LiteralPath $probe }
}
