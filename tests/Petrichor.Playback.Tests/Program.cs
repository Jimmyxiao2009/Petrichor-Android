using Android.Media;
using Android.Net.Wifi;
using Petrichor.Core;
using Petrichor.Mobile.Services;

static class Program
{
    private static int checks;
    static void Check(bool ok,string label) {
        if(!ok)throw new Exception("FAIL: "+label);
        checks++; Console.WriteLine("PASS: "+label);
    }
    static Track[] Tracks() => [new(){Id=1},new(){Id=2},new(){Id=3}];
    static async Task Until(Func<bool> condition) {
        for(var i=0;i<800;i++){if(condition())return;await Task.Delay(5);}
        throw new Exception("Timed out waiting for playback");
    }
    static async Task Main() {
        var p = new PlaybackController();
        await p.PlayAsync(Tracks(),Tracks()[1]);
        var old = p.Player!;
        old.CurrentPosition=60000;
        await p.PreviousAsync();
        Check(p.Queue.Current.Id==1 && p.Player!.StartPosition==0,"Previous after 60 seconds selects the previous song on one press");
        var current=p.Player;
        old.End();
        Check(p.Player==current && p.Queue.Current.Id==1,"A queued completion from a released player cannot skip another song");
        p.Queue.Repeat=RepeatMode.One;
        await p.NextAsync();
        Check(p.Queue.Current.Id==2,"Manual next bypasses repeat-one on one press");
        old.RaiseError();
        Check(p.Error==null && p.IsPlaying,"A released player's late error cannot stop the current song");
        p.OnAudioFocusChange(AudioFocus.LossTransient);
        Check(!p.IsPlaying && WifiManager.HeldLocks==0 && p.KeepsServiceForeground,
            "Temporary focus loss releases the Wi-Fi lock while retaining the foreground session");
        p.OnAudioFocusChange(AudioFocus.LossTransient);
        p.OnAudioFocusChange(AudioFocus.Gain);
        Check(p.IsPlaying && WifiManager.HeldLocks==1,"Focus gain resumes the same player even after repeated transient focus loss");
        p.Pause();

        // Simulate an API that returns after cancellation rather than obeying it.
        var first=new TaskCompletionSource<StreamInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second=new TaskCompletionSource<StreamInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        AppServices.Api.Request=(id,_)=>id==1?first.Task:second.Task;
        var a=p.PlayAsync(Tracks());
        var b=p.NextAsync();
        first.SetResult(FakeApi.Stream(1));
        await a;
        Check(p.IsLoading && p.CurrentStream==null && p.Queue.Current.Id==2,"Cancelled URL response cannot clear a newer loading state or install stale metadata");
        second.SetResult(FakeApi.Stream(2));
        await b;
        Check(p.IsPlaying && p.CurrentStream!.TrackId==2,"The latest skip request owns the player and stream metadata");
        p.Pause();
        AppServices.Api.Request=null;

        MediaPlayer.AutoPrepare=false;
        var prepare=p.PlayAsync(Tracks());
        var candidate=MediaPlayer.Created.Last();
        p.Pause(); candidate.CompletePreparation(); await prepare;
        Check(p.Player==null && !p.IsPlaying && !p.IsLoading && candidate.Released && WifiManager.HeldLocks==0,
            "Pausing during preparation cancels and releases the candidate without starting it");
        MediaPlayer.AutoPrepare=true;
        await p.ToggleAsync();
        Check(p.IsPlaying && p.Queue.Current.Id==1,"Playback can restart after preparation was cancelled");
        p.Player!.CurrentPosition=90000;
        p.Player.End();
        await Until(()=>p.IsPlaying&&!p.IsLoading);
        Check(p.Queue.Current.Id==1 && p.Player!.StartPosition==90000,"An early EOF reloads the same song and seeks before audio starts");
        p.Player.CurrentPosition=120000; p.Player.End();
        await Until(()=>p.IsPlaying&&!p.IsLoading);
        p.Player.CurrentPosition=130000; p.Player.End();
        await Until(()=>p.Error!=null);
        Check(p.Queue.Current.Id==1 && !p.IsPlaying && WifiManager.HeldLocks==0,"Repeated early EOF stops with an error instead of silently skipping");
        p.Pause();

        p.Queue.Repeat=RepeatMode.All;
        await p.PlayAsync(Tracks());
        var ended=p.Player!;
        ended.CurrentPosition=ended.Duration; ended.End();
        await Until(()=>p.IsPlaying&&!p.IsLoading&&p.Queue.Current.Id==2);
        ended.End();
        Check(p.Queue.Current.Id==2,"Normal completion advances exactly once even if the old callback repeats");
        p.Pause();

        MediaPlayer.NativeDuration=30000;
        await p.PlayAsync(Tracks());
        p.Player!.CurrentPosition=30000; p.Player.End();
        await Until(()=>p.IsPlaying&&!p.IsLoading&&p.Queue.Current.Id==2);
        Check(p.Queue.Current.Id==2,"A preview clip's native end advances normally");
        p.Player!.RaiseError(-1010);
        Check(p.Player==null && p.Error!=null && p.Queue.Current.Id==2 && WifiManager.HeldLocks==0,
            "Native stream errors remain on the current track and release the player and lock");
        p.Pause();
        MediaPlayer.NativeDuration=240000;
        await p.PlayAsync(Tracks());
        p.Player!.CurrentPosition=62000; p.Notify();
        p.Player.RaiseError();
        Check(p.IsLoading && p.KeepsServiceForeground,"A recoverable error retains the foreground session while reconnecting");
        await Until(()=>p.IsPlaying&&!p.IsLoading);
        Check(p.Queue.Current.Id==1 && p.Player!.StartPosition==62000,"A transient native network error recovers the same song at its previous position");
        var active=p.Player;
        var updates=0; p.Changed+=()=>updates++;
        p.SetUiActive(false); p.Notify(); await Task.Delay(650);
        Check(updates==0 && !p.AnimateProgress && p.IsPlaying,"Background playback suspends UI ticks and waveform animation without pausing audio");
        p.SetUiActive(true);
        Check(updates>0 && p.AnimateProgress && p.Player==active,"Foreground resume refreshes the existing player once and resumes visual progress");
        p.Player!.RaiseError(); p.Pause(); await Task.Delay(700);
        Check(!p.IsPlaying && p.Player==null && WifiManager.HeldLocks==0,"User pause cancels a pending network recovery without restarting audio");
        var calls=0;
        AppServices.Api.Request=(id,_)=>++calls<3?Task.FromException<StreamInfo>(new MusicApiException(503,"temporary disconnect")):Task.FromResult(FakeApi.Stream(id));
        await p.PlayAsync(Tracks());
        Check(calls==3 && p.IsPlaying && p.Queue.Current.Id==1,"Temporary URL lookup failures retry with a bound and preserve the selected song");
        p.Pause(); AppServices.Api.Request=null;
        MediaPlayer.AutoPrepare=false;
        var interrupted=p.PlayAsync(Tracks());
        p.OnAudioFocusChange(AudioFocus.LossTransient);
        await interrupted;
        Check(p.Player==null && !p.IsLoading,"Transient focus loss also cancels unfinished preparation");
        MediaPlayer.AutoPrepare=true; p.OnAudioFocusChange(AudioFocus.Gain);
        await Until(()=>p.IsPlaying&&!p.IsLoading);
        Check(p.Queue.Current.Id==1 && p.IsPlaying,"Focus gain restarts a preparation interrupted by transient focus loss");
        p.Pause();

        await p.PlayAsync(Tracks());
        p.SetUiActive(false);
        var sampleTime = Environment.TickCount64;
        p.Player!.CurrentPosition = 72000;
        p.Player.RaiseInfo(701);
        p.Player.RaiseInfo(702);
        p.CheckStreamProgress(sampleTime);
        p.CheckStreamProgress(sampleTime + PlaybackController.StallTimeoutMs + 1);
        Check(p.KeepsServiceForeground && p.IsLoading,"A silent background stall starts recovery while retaining the foreground session");
        await Until(()=>p.IsPlaying&&!p.IsLoading);
        Check(p.Player!.StartPosition==72000 && p.Queue.Current.Id==1 && !p.IsUiActive,
            "A silent background stall resumes at the last confirmed playback position");
        Check(PlaybackDiagnostics.Events.Any(e => e.Name == "buffering.start" && e.Details.Contains("positionMs=72000")) &&
              PlaybackDiagnostics.Events.Any(e => e.Name == "buffering.end") &&
              PlaybackDiagnostics.Events.Any(e => e.Name == "recovery.retry" && e.Details.Contains("reason=stall attempt=1 resumeMs=72000")),
            "Diagnostics distinguish native buffering from watchdog recovery and record the resume position");
        p.Pause();
        Check(!p.KeepsServiceForeground,"A deliberate pause releases foreground service eligibility");

        MediaPlayer.AutoPrepare = false;
        var preparingForSleep = p.PlayAsync(Tracks());
        p.SetSleepTimer(TimeSpan.FromMinutes(15), finishTrack: true);
        p.CheckSleepTimer(p.Sleep.Deadline!.Value);
        Check(p.IsLoading && p.Sleep.WaitingForTrackEnd, "Sleep timer waits for the track even if its audio is still preparing");
        MediaPlayer.Created.Last().CompletePreparation();
        MediaPlayer.AutoPrepare = true;
        await preparingForSleep;
        p.Player!.CurrentPosition = p.Player.Duration;
        p.Player.End();
        Check(!p.IsPlaybackRequested && !p.Sleep.IsActive && p.Queue.Current.Id == 1 &&
              PlaybackDiagnostics.Events.Any(e => e.Name == "pause" && e.Details.Contains("reason=sleep_track_end")),
            "Track-end sleep stops without advancing and records the expected pause reason");
        await p.PlayAsync(Tracks());
        p.SetSleepTimer(TimeSpan.FromMinutes(15));
        p.CheckSleepTimer(p.Sleep.Deadline!.Value);
        Check(!p.IsPlaying && !p.Sleep.IsActive &&
              PlaybackDiagnostics.Events.Any(e => e.Name == "pause" && e.Details.Contains("reason=sleep_timer")),
            "Immediate sleep pauses at the deadline and records a distinct pause reason");

        const string document = "content://test.documents/tree/music/document/music%2Ftrack.flac";
        var downloaded = new Track { Id = 90, LocalFilePath = document };
        AppServices.Api.Request = (_, _) => throw new Exception("A stored document should play without a stream request.");
        await p.PlayAsync([downloaded]);
        Check(p.IsPlaying && p.Player?.UsedDocumentSource == true && p.Player.Source == document && WifiManager.HeldLocks == 0,
            "A downloaded Android document plays directly from its URI without a network stream or file copy");
        p.Pause();
        MediaPlayer.RejectSource = source => source == document;
        try { await p.PlayAsync([downloaded]); throw new Exception("An unreadable document was accepted."); }
        catch (IOException error)
        {
            Check(error.Message.Contains("重新授权") && !p.IsPlaying && WifiManager.HeldLocks == 0,
                "An inaccessible download reports its folder permission without falling back to the network");
        }
        finally { AppServices.Api.Request = null; MediaPlayer.RejectSource = null; }

        await AudioCacheTests.Run(p, Check);
        await DiagnosticLogTests.Run(Check);
        Console.WriteLine("All "+checks+" playback lifecycle checks passed.");
    }
}
