param([switch] $Test, [switch] $WindowTest, [switch] $Measure)
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    $framework = Join-Path ([Runtime.InteropServices.RuntimeEnvironment]::GetRuntimeDirectory()) 'csc.exe'
    if (-not (Test-Path -LiteralPath $framework)) {
        $framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    }
    $fxDir = Split-Path $framework
    $wpf = Join-Path $fxDir 'WPF'
    New-Item -ItemType Directory -Path bin, obj -Force | Out-Null

    $manifest = if (Test-Path -LiteralPath 'src\App\app.manifest') { 'src\App\app.manifest' } else { 'src\app.manifest' }
    $srcFiles = @(Get-ChildItem -Path src -Recurse -Filter '*.cs' | Sort-Object FullName | ForEach-Object { $_.FullName })
    if ($srcFiles.Count -eq 0) { throw 'No C# source files found under src\.' }

    $flags = @(
        '/nologo',
        '/codepage:65001',
        '/optimize+',
        "/win32manifest:$manifest",
        "/lib:$wpf;$fxDir",
        '/r:WindowsBase.dll,PresentationCore.dll,PresentationFramework.dll,System.Xaml.dll',
        '/r:UIAutomationClient.dll,UIAutomationTypes.dll',
        '/r:System.Windows.Forms.dll,System.Drawing.dll,System.Core.dll,System.Xml.dll,System.Xml.Linq.dll',
        '/r:System.Web.Extensions.dll,System.Security.dll,System.Net.Http.dll,System.Runtime.WindowsRuntime.dll'
    )

    & $framework @flags /target:exe /main:DesktopAssistant.Program /out:bin\DesktopAssistant.exe @srcFiles
    if ($LASTEXITCODE) { throw 'DesktopAssistant build failed.' }
    Write-Host "Built bin\DesktopAssistant.exe ($($srcFiles.Count) source files)"

    if ($Test) {
        $testFiles = @(Get-ChildItem -Path tests\Unit -Recurse -Filter '*.cs' -File | Sort-Object FullName | ForEach-Object { $_.FullName })
        & $framework @flags /target:exe /main:DesktopAssistant.Tests /out:obj\Tests.exe @srcFiles @testFiles
        if ($LASTEXITCODE) { throw 'DesktopAssistant tests build failed.' }
        & .\obj\Tests.exe
        if ($LASTEXITCODE) { throw 'DesktopAssistant tests failed.' }
    }
    $probes = @()
    if ($WindowTest) { $probes += 'CardAcceptance', 'FeatureAcceptance' }
    if ($Measure) { $probes += 'RouteTiming' }
    foreach ($probe in $probes) {
        $probeFile = Join-Path 'tests\Probes' "$probe.cs"
        if (-not (Test-Path -LiteralPath $probeFile -PathType Leaf)) { throw "Probe source not found: $probeFile" }
        & $framework @flags /target:exe "/main:DesktopAssistant.$probe" "/out:obj\$probe.exe" @srcFiles $probeFile
        if ($LASTEXITCODE) { throw "Build failed: $probe" }
        & ".\obj\$probe.exe"
        if ($LASTEXITCODE) { throw "Probe failed: $probe" }
    }
} finally {
    Pop-Location
}
