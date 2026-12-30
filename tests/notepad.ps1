$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$assistant = Join-Path $root 'bin\DesktopAssistant.exe'
$work = Join-Path $root ('obj\notepad-' + [guid]::NewGuid().ToString('N'))
if (-not (Test-Path -LiteralPath $assistant)) { throw 'Build DesktopAssistant first.' }
if (@(Get-Process -Name notepad -ErrorAction SilentlyContinue).Count) {
    Write-Output 'SKIP V6: Existing Notepad process. No activation or input.'
    exit 3
}

Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes,WindowsBase,System.Windows.Forms
$references = @([System.Windows.Automation.AutomationElement].Assembly.Location,
                [System.Windows.Automation.ControlType].Assembly.Location,
                [System.Windows.Rect].Assembly.Location)
Add-Type -ReferencedAssemblies $references -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
public static class NotepadProbe {
    delegate bool Callback(IntPtr hwnd, IntPtr arg);
    [DllImport("user32.dll")] static extern bool EnumWindows(Callback callback, IntPtr arg);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int id);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr hwnd, StringBuilder buffer, int size);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr hwnd, StringBuilder buffer, int size);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hwnd, int msg, IntPtr wp, IntPtr lp);
    [DllImport("user32.dll")] public static extern bool ShowWindowAsync(IntPtr hwnd, int command);
    public static IntPtr Unique(int id, bool blank) {
        IntPtr found = IntPtr.Zero;
        int count = 0;
        EnumWindows(delegate(IntPtr hwnd, IntPtr arg) {
            int owner;
            GetWindowThreadProcessId(hwnd, out owner);
            if (owner != id) return true;
            var buffer = new StringBuilder(256);
            GetClassName(hwnd, buffer, buffer.Capacity);
            if (!buffer.ToString().Equals("Notepad", StringComparison.OrdinalIgnoreCase)) return true;
            ++count;
            GetWindowText(hwnd, buffer, buffer.Capacity);
            if (!blank || System.Text.RegularExpressions.Regex.IsMatch(buffer.ToString(),
                @"^(无标题|未命名|Untitled)(?:\s*[-–—]\s*(?:记事本|Notepad))?$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase)) found = hwnd;
            return true;
        }, IntPtr.Zero);
        return count == 1 ? found : IntPtr.Zero;
    }
    public static string Read(IntPtr window, int id) {
        if (Unique(id,false) != window) throw new Exception("Target window changed.");
        var root = AutomationElement.FromHandle(window);
        var prop = AutomationElement.ControlTypeProperty;
        var tabs = root.FindAll(TreeScope.Descendants, new PropertyCondition(prop,ControlType.TabItem));
        var editors = root.FindAll(TreeScope.Descendants,new OrCondition(
            new PropertyCondition(prop,ControlType.Document),new PropertyCondition(prop,ControlType.Edit)));
        if (tabs.Count > 1 || editors.Count != 1 || editors[0].Current.IsPassword ||
            editors[0].Current.ProcessId != id) throw new Exception("Cannot verify a single empty editor.");
        object value;
        if (editors[0].TryGetCurrentPattern(ValuePattern.Pattern,out value)) return ((ValuePattern)value).Current.Value;
        if (editors[0].TryGetCurrentPattern(TextPattern.Pattern,out value)) return ((TextPattern)value).DocumentRange.GetText(128);
        throw new Exception("No readable UI Automation text pattern.");
    }
}
'@

$exe = Join-Path $env:WINDIR 'notepad.exe'
if (!(Test-Path -LiteralPath $exe)) { $exe = Join-Path $env:WINDIR 'System32\notepad.exe' }
if (@(Get-Process -Name notepad -ErrorAction SilentlyContinue).Count) { throw 'Notepad started before the probe.' }
$owned = Start-Process -FilePath $exe -WindowStyle Hidden -PassThru
$launched = [DateTime]::Now
Write-Host "V6 launcher PID $($owned.Id)"
if ($owned.WaitForExit(800)) {
    # Windows may relay the request through an activation shim. Do not attach by name.
    $child = @(Get-CimInstance Win32_Process -Filter "Name='Notepad.exe' AND ParentProcessId=$($owned.Id)")
    if ($child.Count -ne 1 -or $child[0].CreationDate -lt $launched.AddSeconds(-2) -or
        $child[0].ExecutablePath -notlike "$env:ProgramFiles\WindowsApps\Microsoft.WindowsNotepad_*\Notepad\Notepad.exe") {
        Write-Output 'SKIP V6: shim exited without a verifiable Notepad child. No input.'
        exit 3
    }
    $owned = Get-Process -Id $child[0].ProcessId
}
$started = $owned.StartTime
$window = [IntPtr]::Zero
$isolated = $false
$line = 'JarvisV6-' + [guid]::NewGuid().ToString('N')
$previous = $env:DESKTOPASSISTANT_TEST_NOTEPAD_PID
try {
    for ($attempt = 0; $attempt -lt 70 -and -not $owned.HasExited; ++$attempt) {
        $window = [NotepadProbe]::Unique($owned.Id, $false)
        if ($window -ne [IntPtr]::Zero) { break }
        Start-Sleep -Milliseconds 100
    }
    if ($window -eq [IntPtr]::Zero -or $owned.HasExited -or @(Get-Process -Name notepad).Count -ne 1) {
        throw 'SKIP V6: No unique new untitled Notepad window for the owned PID. No input or cleanup on unverified windows.'
    }
    # A packaged editor may restore a previous document. Never show or read it.
    Start-Sleep -Milliseconds 1000
    if ([NotepadProbe]::Unique($owned.Id, $true) -ne $window) {
        Write-Output 'SKIP V6: not a verified untitled window. No input.'
        exit 3
    }
    [void][NotepadProbe]::ShowWindowAsync($window, 4) # SW_SHOWNOACTIVATE
    for ($attempt = 0; $attempt -lt 45; ++$attempt) {
        Start-Sleep -Milliseconds 120
        if ([NotepadProbe]::Unique($owned.Id, $true) -eq $window) { break }
    }
    Start-Sleep -Milliseconds 500
    if ([NotepadProbe]::Unique($owned.Id, $true) -ne $window -or
        [NotepadProbe]::Read($window,$owned.Id) -cne '') { throw 'SKIP V6: New editor was not empty.' }
    $isolated = $true
    $env:DESKTOPASSISTANT_TEST_NOTEPAD_PID = [string]$owned.Id
    $question = '在记事本里写一行' + $line
    $foreground = [NotepadProbe]::GetForegroundWindow()
    $cursor = [System.Windows.Forms.Cursor]::Position
    & $assistant --data-dir $work freefall test --dry-run --background notepad $question
    if ($LASTEXITCODE -ne 0 -or [NotepadProbe]::Read($window,$owned.Id) -cne '') {
        throw 'Dry-run failed or modified the empty editor.'
    }
    & $assistant --data-dir $work freefall test --live --background notepad $question
    if ($LASTEXITCODE -ne 0) { throw 'Background operation failed.' }
    $actual = [NotepadProbe]::Read($window,$owned.Id)
    if ($actual -cne $line -and $actual -cne ($line + [char]13)) { throw 'Expected exactly one synthetic line.' }
    if ($foreground -ne [NotepadProbe]::GetForegroundWindow() -or $cursor -ne [System.Windows.Forms.Cursor]::Position) {
        throw 'Foreground window or cursor moved during the probe.'
    }
    Write-Output 'PASS V6: dry-run zero input, one verified line, same foreground and cursor, no save.'
} finally {
    $env:DESKTOPASSISTANT_TEST_NOTEPAD_PID = $previous
    if (!$isolated -and !$owned.HasExited -and $window -ne [IntPtr]::Zero -and
        $owned.StartTime -eq $started -and [NotepadProbe]::Unique($owned.Id, $false) -eq $window -and
        ![NotepadProbe]::IsWindowVisible($window)) {
        # Ask only our untouched probe to close normally. Never acknowledge save prompts.
        [void][NotepadProbe]::PostMessage($window, 0x10, [IntPtr]::Zero, [IntPtr]::Zero)
        [void]$owned.WaitForExit(2500)
    }
    if ($isolated -and -not $owned.HasExited -and $owned.StartTime -eq $started -and
        @(Get-Process -Name notepad -ErrorAction SilentlyContinue).Count -eq 1 -and
        [NotepadProbe]::Unique($owned.Id, $false) -eq $window) {
        $remaining = [NotepadProbe]::Read($window,$owned.Id)
        if ($remaining -ceq '' -or $remaining -ceq $line -or $remaining -ceq ($line + [char]13)) {
            Stop-Process -InputObject $owned -ErrorAction Stop
            [void]$owned.WaitForExit(2500)
        } else { Write-Warning 'Editor changed. Leaving the application open.' }
    }
    $owned.Dispose()
}
