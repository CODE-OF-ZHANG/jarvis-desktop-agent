# Run in an interactive Windows session after building DesktopAssistant.
# An active user playback session or an ambiguous test target returns 2.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $root 'bin\DesktopAssistant.exe'
$probe = Join-Path $root ('obj\media-' + [Guid]::NewGuid().ToString('N'))
$assembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($exe))
$assembly.GetType('DesktopAssistant.AssistantPaths').GetMethod('RequireWritable').Invoke($null, [string[]]@($probe))
New-Item -ItemType Directory -Path $probe | Out-Null
$source = Join-Path $probe 'MediaAcceptance.cs'
$test = Join-Path $probe 'MediaAcceptance.exe'
$fx = Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319'
$metadata = Join-Path $env:windir 'System32\WinMetadata'
@'
using System;
using System.Reflection;
using System.Threading;
using Windows.Foundation;
using Windows.Media;
using Windows.Media.Playback;
using Windows.Media.Control;

class MediaAcceptance
{
    static T Wait<T>(IAsyncOperation<T> op)
    {
        var info = (IAsyncInfo)op;
        for(int i=0; i<100 && info.Status==AsyncStatus.Started; i++) Thread.Sleep(20);
        if(info.Status!=AsyncStatus.Completed) throw new InvalidOperationException("WinRT call unavailable");
        return op.GetResults();
    }

    static string title = "Jarvis-test-" + Guid.NewGuid().ToString("N");
    static int events;
    static bool IsPlaying(GlobalSystemMediaTransportControlsSession s)
    {
        return s.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
    }

    static int Main(string[] args)
    {
        try { return Check(args[0]); }
        catch(Exception e) { Console.WriteLine("V2: "+e.GetBaseException().GetType().Name+" 0x"+e.GetBaseException().HResult.ToString("X")); return 1; }
    }

    static int Check(string path)
    {
        var manager = Wait(GlobalSystemMediaTransportControlsSessionManager.RequestAsync());
        foreach(var s in manager.GetSessions())
            if(IsPlaying(s)) { Console.WriteLine("SKIP: active user session"); return 2; }
        var type = Assembly.LoadFrom(path).GetType("DesktopAssistant.LocalSmtcMediaBackend", true);
        var backend = Activator.CreateInstance(type, true);
        var pick = type.GetMethod("PickPreferredSession",BindingFlags.NonPublic|BindingFlags.Instance);
        using(var player = new MediaPlayer())
        {
            player.IsMuted=true;
            player.AutoPlay=false;
            player.CommandManager.IsEnabled=false;
            var controls=player.SystemMediaTransportControls;
            controls.ButtonPressed += delegate(SystemMediaTransportControls sender, SystemMediaTransportControlsButtonPressedEventArgs e)
            {
                if(e.Button==SystemMediaTransportControlsButton.Next) Interlocked.Increment(ref events);
            };
            try
            {
                controls.IsNextEnabled=true;
                controls.IsPlayEnabled=true;
                var display=controls.DisplayUpdater;
                display.Type=MediaPlaybackType.Music;
                display.MusicProperties.Title=title;
                display.Update();
                controls.IsEnabled=true;
                controls.PlaybackStatus=MediaPlaybackStatus.Playing;
                for(int attempt=0;attempt<25;attempt++)
                {
                    Thread.Sleep(120);
                    var selected=(GlobalSystemMediaTransportControlsSession)pick.Invoke(backend,null);
                    if(selected==null || !IsPlaying(selected)) continue;
                    if(Wait(selected.TryGetMediaPropertiesAsync()).Title!=title) { Console.WriteLine("SKIP: other session selected"); return 2; }
                    if(!selected.GetPlaybackInfo().Controls.IsNextEnabled) continue;
                    object[] state = {null};
                    if(!(bool)type.GetMethod("GetState").Invoke(backend,state) ||
                        (string)state[0].GetType().GetProperty("Title").GetValue(state[0],null)!=title) continue;
                    int count = 0;
                    foreach(var session in manager.GetSessions())
                    {
                        if(!IsPlaying(session)) continue;
                        if(session.SourceAppUserModelId!=selected.SourceAppUserModelId ||
                            Wait(session.TryGetMediaPropertiesAsync()).Title!=title) return 2;
                        count++;
                    }
                    if(count!=1 || Wait(selected.TryGetMediaPropertiesAsync()).Title!=title || events!=0) return 2;
                    Console.WriteLine("V2: isolated title matched, sole active session, fixed reference");
                    if(!Wait(selected.TrySkipNextAsync())) return 1;
                    for(int i=0; i<100 && Volatile.Read(ref events)==0; i++) Thread.Sleep(20);
                    Thread.Sleep(100);
                    Console.WriteLine("V2: synthetic Next count="+events);
                    return events==1?0:1;
                }
                Console.WriteLine("SKIP: no isolated SMTC session");
                return 2;
            }
            finally
            {
                controls.PlaybackStatus=MediaPlaybackStatus.Closed;
                controls.IsEnabled=false;
                controls.DisplayUpdater.ClearAll();
            }
        }
    }
}
'@ | Set-Content -LiteralPath $source -Encoding UTF8

$references = 'Windows.Media.winmd,Windows.Foundation.winmd,Windows.Storage.winmd,System.Runtime.dll,System.Runtime.WindowsRuntime.dll,System.Runtime.InteropServices.WindowsRuntime.dll,System.Collections.dll,System.Threading.Tasks.dll'
& "$fx\csc.exe" /nologo /target:exe /codepage:65001 "/lib:$fx;$metadata" "/r:$references" "/out:$test" $source
if ($LASTEXITCODE) { throw 'MediaAcceptance build failed.' }
& $test $exe
exit $LASTEXITCODE
