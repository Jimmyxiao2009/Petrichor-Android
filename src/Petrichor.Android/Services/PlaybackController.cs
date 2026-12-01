using Android.Media;
using Android.Net.Wifi;
using Android.OS;
using Petrichor.Core;
namespace Petrichor.Mobile.Services;

public sealed class PlaybackController : Java.Lang.Object, AudioManager.IOnAudioFocusChangeListener
{
    private const int RecoveryLimit = 2;
    internal const int StallTimeoutMs = 25000;
    public PlaybackQueue Queue { get; } = new() { Repeat = RepeatMode.All };
    public SleepSchedule Sleep { get; } = new();
    public MediaPlayer? Player { get; private set; }
    public bool IsPlaying { get { try { return Player?.IsPlaying == true; } catch(Java.Lang.IllegalStateException) { return false; } } }
    public bool IsLoading { get; private set; }
    public bool IsPreview { get; private set; }
    public string? Error { get; private set; }
    public StreamInfo? CurrentStream { get; private set; }
    public string QualityLabel => CurrentStream is{} s ? (s.IsLossless?"无损 · ":"")+(string.IsNullOrEmpty(s.Format)?"音频":s.Format.ToUpperInvariant())+(s.Bitrate>0?" · "+s.Bitrate/1000+" kbps":"") : Player==null?"尚未加载音频":"音质信息不可用";
    public bool QualityLimited => CurrentStream is{IsLossless:false,RequestedQuality:AudioQuality.Lossless or AudioQuality.HiRes};
    public TimeSpan Position { get { try { return TimeSpan.FromMilliseconds(Player?.CurrentPosition ?? 0); } catch(Java.Lang.IllegalStateException) { return TimeSpan.Zero; } } }
    public TimeSpan Duration { get { try { return TimeSpan.FromMilliseconds(Math.Max(0, Player?.Duration ?? Queue.Current?.DurationMs ?? 0)); } catch(Java.Lang.IllegalStateException) { return TimeSpan.FromMilliseconds(Queue.Current?.DurationMs ?? 0); } } }
    public event Action? Changed;
    private CancellationTokenSource? loading;
    private CancellationTokenSource? cacheWrite;
    private CancellationTokenSource? prefetch;
    private (Track Track, long Account, AudioQuality Quality)? prefetchTarget;
    private readonly AudioManager audio = (AudioManager)global::Android.App.Application.Context.GetSystemService(global::Android.Content.Context.AudioService)!;
    private AudioFocusRequestClass? focus;
    private WifiManager.WifiLock? wifiLock;
    private bool resumeAfterFocus, remoteSource, playRequested, buffering;
    private int pendingTick;
    private long lastHeartbeat;
    private long lastStreamCheck, lastStreamProgress;
    private int lastStreamPosition, activeRecoveryAttempt;
    internal bool IsPlaybackRequested => playRequested;
    internal bool KeepsServiceForeground => playRequested || IsLoading || resumeAfterFocus;
    private long positionAtSample, sampledAt;
    private int displayDuration;
    private bool samplePlaying;
    public bool IsUiActive { get; private set; } = true;
    public bool AnimateProgress => IsUiActive && samplePlaying;
    public int DisplayDurationMs => displayDuration;
    public double DisplayPositionMs => Math.Clamp(positionAtSample + (samplePlaying ? System.Environment.TickCount64 - sampledAt : 0), 0, Math.Max(0, displayDuration));
    private void SamplePosition()
    {
        positionAtSample = (long)Position.TotalMilliseconds; sampledAt = System.Environment.TickCount64;
        displayDuration = (int)Duration.TotalMilliseconds; samplePlaying = IsPlaying;
    }
    public void SetUiActive(bool active)
    {
        if (IsUiActive == active) return;
        IsUiActive = active;
        LogState("ui", "active=" + active);
        if (active) { SamplePosition(); Changed?.Invoke(); }
    }
    private readonly System.Threading.Timer timer;
    public PlaybackController()
    {
        PlaybackDiagnostics.Initialize();
        timer = new(_ => {
            var now = System.Environment.TickCount64;
            if (playRequested && PlaybackDiagnostics.Enabled && now - Interlocked.Read(ref lastHeartbeat) >= 15000) {
                Interlocked.Exchange(ref lastHeartbeat, now);
                MainThread.BeginInvokeOnMainThread(() => { if (playRequested) LogState("heartbeat"); });
            }
            var checkStream = playRequested && remoteSource && now - Interlocked.Read(ref lastStreamCheck) >= 2000;
            if ((!checkStream && !Sleep.IsActive && (!IsUiActive || Changed == null || !IsPlaying)) ||
                Interlocked.Exchange(ref pendingTick, 1) != 0) return;
            MainThread.BeginInvokeOnMainThread(() => {
                try {
                    CheckSleepTimer(DateTimeOffset.Now);
                    if (checkStream) CheckStreamProgress(now);
                    if (IsUiActive) { SamplePosition(); Changed?.Invoke(); }
                } finally { Volatile.Write(ref pendingTick, 0); }
            });
        }, null, 500, 500);
    }

    internal void SetSleepTimer(TimeSpan? duration, bool finishTrack = false)
    {
        if (duration is { } interval) Sleep.Start(interval, finishTrack, DateTimeOffset.Now);
        else if (finishTrack) Sleep.StopAfterCurrentTrack();
        else Sleep.Cancel();

        LogState("sleep.set", $"minutes={duration?.TotalMinutes ?? 0} finishTrack={finishTrack}");
        Notify();
    }

    internal void CheckSleepTimer(DateTimeOffset now)
    {
        var action = Sleep.OnDeadline(now, playRequested || resumeAfterFocus);
        if (action == SleepAction.None) return;
        LogState("sleep.deadline", "action=" + action);
        if (action == SleepAction.PauseNow) Pause("sleep_timer");
        else Notify();
    }

    public async Task PlayAsync(IEnumerable<Track> tracks, Track? start = null)
    {
        var list = tracks.ToList(); if (list.Count == 0) return;
        Queue.Replace(list, start == null ? 0 : Math.Max(0, list.FindIndex(t => t.Id == start.Id)));
        await PlayCurrentAsync();
    }
    public Task PlayCurrentAsync() => LoadCurrentAsync(0, 0);
    private async Task LoadCurrentAsync(int resumePosition, int recoveryAttempt)
    {
        var loadStartedAt = System.Environment.TickCount64;
        // Each request owns its cancellation source and candidate player. Older
        // continuations must never clear a newer request's state or metadata.
        loading?.Cancel();
        cacheWrite?.Cancel();
        CancelPrefetch();
        buffering = false;
        var request = new CancellationTokenSource();
        loading = request;
        var token = request.Token;
        var track = Queue.Current;
        playRequested = track != null; resumeAfterFocus = false;
        IsLoading = track != null; Error = null; IsPreview = false;
        ReleasePlayer(); CurrentStream = null; Notify();
        LogState("load", "attempt=" + recoveryAttempt + " resumeMs=" + resumePosition);
        MediaPlayer? next = null;
        PowerManager.WakeLock? preparing = null;
        string? cachedAudio = null;
        var stage = "source";
        try
        {
            if (track == null) return;
            PlaybackService.Start();
            var power = (PowerManager)global::Android.App.Application.Context.GetSystemService(global::Android.Content.Context.PowerService)!;
            preparing = power.NewWakeLock(WakeLockFlags.Partial, "Petrichor:prepare");
            preparing!.Acquire(60000);
            var quality = (AudioQuality)Preferences.Get("quality", 192000);
            var account = AppServices.Api.CurrentUser?.Id ?? 0;
            var local = AppServices.Offline.FindAudio(track);
            if (local == null && track.Id > 0) local = cachedAudio = AppServices.Audio.Find(account, track.Id, quality);
            remoteSource = local == null;
            LogState("source", remoteSource ? "remote" : cachedAudio == null ? "local" : "cache");
            SetNetworkLock(remoteSource);
            if (recoveryAttempt > 0) await Task.Delay(500 * recoveryAttempt, token);
            string source;
            StreamInfo stream;
            var context = global::Android.App.Application.Context;
            using var document = local?.StartsWith("content://", StringComparison.OrdinalIgnoreCase) == true
                ? global::Android.Net.Uri.Parse(local) : null;
            if (local != null) {
                source = local;
                stream = new StreamInfo { Format = document == null ? Path.GetExtension(local).TrimStart('.') : "" };
                if (cachedAudio != null) { stream.TrackId = track.Id; stream.RequestedQuality = quality; }
                using var metadata = new MediaMetadataRetriever();
                try {
                    if (document != null) metadata.SetDataSource(context, document);
                    else metadata.SetDataSource(local);
                    var mime = metadata.ExtractMetadata(MetadataKey.Mimetype) ?? "";
                    stream.Format = mime switch {
                        "audio/flac" or "audio/x-flac" => "flac",
                        "audio/mpeg" => "mp3",
                        "audio/mp4" or "audio/aac" => "aac",
                        "audio/ogg" => "ogg",
                        _ => stream.Format
                    };
                    stream.Bitrate = int.TryParse(metadata.ExtractMetadata(MetadataKey.Bitrate), out var rate) ? rate : 0;
                } catch (Exception error) when (error is Java.Lang.RuntimeException or Java.IO.IOException) { }
            } else {
                stream = await AppServices.Api.GetStreamAsync(track.Id, quality, token);
                source = stream.Url.ToString();
            }
            token.ThrowIfCancellationRequested();
            CurrentStream = stream; IsPreview = stream.IsPreview; remoteSource = local == null;
            SetNetworkLock(remoteSource);
            next = new MediaPlayer();
            next.SetAudioAttributes(new AudioAttributes.Builder().SetUsage(AudioUsageKind.Media)!.SetContentType(AudioContentType.Music)!.Build()!);
            next.SetWakeMode(global::Android.App.Application.Context, WakeLockFlags.Partial);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var seeked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            next.Prepared += (_, _) => ready.TrySetResult();
            next.SeekComplete += (sender, _) => { seeked.TrySetResult(); if (ReferenceEquals(Player, sender)) Notify(); };
            next.Info += (sender, e) => {
                if (!ReferenceEquals(Player, sender) && (!ReferenceEquals(loading, request) || token.IsCancellationRequested)) return;
                var what = (int)e.What;
                var name = what switch { 700 => "native.lagging", 701 => "buffering.start", 702 => "buffering.end", _ => null };
                if (name != null) LogState(name, $"what={what} extra={(int)e.Extra} attempt={recoveryAttempt}");
                if (ReferenceEquals(Player, sender) && what is 701 or 702) {
                    buffering = what == 701;
                    if (buffering) CancelPrefetch();
                    else RefreshPrefetch();
                }
            };
            next.Error += (sender, e) => {
                e.Handled = true;
                var message = "音频加载失败（"+stream.Format+"，"+e.What+"/"+e.Extra+"），请检查网络或更换音质重试。";
                LogState("native.error", "what=" + (int)e.What + " extra=" + (int)e.Extra + " attempt=" + recoveryAttempt);
                var transient = (int)e.Extra is -1004 or -110 || (int)e.What == 100;
                Exception error = transient ? new PlaybackNetworkException(message) : new IOException(message);
                ready.TrySetException(error);
                if (resumePosition > 0) seeked.TrySetException(error);
                if (ReferenceEquals(Player, sender) && playRequested)
                    RecoverOrFail(RecoveryPosition(), recoveryAttempt, cachedAudio, transient, "native_error", error);
                else if (ReferenceEquals(Player, sender)) ReleasePlayer();
            };
            next.Completion += async (sender, _) => {
                // Released/replaced players may still have callbacks queued on
                // the Android looper. Only the active player may advance.
                if (!ReferenceEquals(Player, sender) || !playRequested) return;
                try {
                    var position = (int)Position.TotalMilliseconds;
                    var duration = (int)Duration.TotalMilliseconds;
                    LogState("completion", "premature=" + PlaybackCompletion.IsPremature(position, duration));
                    if (PlaybackCompletion.IsPremature(position, duration)) {
                        RecoverOrFail(RecoveryPosition(), recoveryAttempt, cachedAudio, true, "early_end",
                            new IOException("音频连接提前结束，请重试播放。"));
                        return;
                    }
                    playRequested = false;
                    if (Sleep.OnTrackEnded()) Pause("sleep_track_end"); else await NextAsync(false);
                } catch (Exception error) { Fail(error); }
            };
            stage = "data_source";
            if (document != null)
            {
                try { await next.SetDataSourceAsync(context, document); }
                catch (Exception error) when (error is IOException or Java.IO.IOException or Java.Lang.RuntimeException)
                {
                    throw new IOException("无法读取下载文件。请检查文件是否仍在原处，并重新授权该文件夹。", error);
                }
            }
            else await next.SetDataSourceAsync(source);
            token.ThrowIfCancellationRequested();
            stage = "prepare";
            next.PrepareAsync();
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(45), token);
            token.ThrowIfCancellationRequested();
            if (resumePosition > 0) {
                stage = "seek";
                next.SeekTo(resumePosition, MediaPlayerSeekMode.Closest);
                await seeked.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            }
            token.ThrowIfCancellationRequested();
            stage = "focus";
            if (!RequestFocus()) throw new InvalidOperationException("暂时无法获得音频焦点，请稍后重试。");
            Player = next; next = null;
            activeRecoveryAttempt = recoveryAttempt;
            ResetStreamWatch(resumePosition);
            stage = "start";
            Player.Start();
            LogState("started", $"attempt={recoveryAttempt} resumeMs={resumePosition} loadMs={System.Environment.TickCount64 - loadStartedAt}");
            if (remoteSource && !stream.IsPreview) _ = CacheAudioAsync(account, stream);
            _ = RememberAsync(track);
        }
        catch (System.OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) {
            if (!token.IsCancellationRequested) {
                LogState("load.error", $"stage={stage} type={error.GetType().Name} code={error.HResult} attempt={recoveryAttempt} loadMs={System.Environment.TickCount64 - loadStartedAt}");
                var badCache = cachedAudio != null &&
                    (error is IOException || error is Java.IO.IOException || error is Java.Lang.RuntimeException || error is TimeoutException);
                if (badCache) AppServices.Audio.Discard(cachedAudio!);
                if (playRequested && recoveryAttempt < RecoveryLimit && (badCache || remoteSource && IsTransient(error))) {
                    LogState("recovery.retry", $"reason={(badCache ? "cache_error" : "load_error")} attempt={recoveryAttempt + 1} resumeMs={resumePosition}");
                    await LoadCurrentAsync(resumePosition, recoveryAttempt + 1);
                }
                else { ReleasePlayer(); Fail(error); throw; }
            }
        }
        finally {
            next?.Release(); next?.Dispose();
            if (preparing?.IsHeld == true) preparing.Release();
            preparing?.Dispose();
            if (ReferenceEquals(loading, request)) {
                loading = null; IsLoading = false;
                if (!playRequested) SetNetworkLock(false);
                Notify();
            }
            request.Dispose();
        }
    }
    private sealed class PlaybackNetworkException(string message) : IOException(message);
    private static bool IsTransient(Exception error) =>
        error is HttpRequestException or PlaybackNetworkException or TimeoutException or Java.IO.IOException ||
        error is MusicApiException { Code: 408 or 429 or >= 500 and <= 599 };

    private async Task CacheAudioAsync(long account, StreamInfo stream)
    {
        var request = new CancellationTokenSource();
        cacheWrite = request;
        try { await AppServices.Audio.StoreAsync(account, stream, request.Token); }
        finally
        {
            if (ReferenceEquals(cacheWrite, request)) cacheWrite = null;
            request.Dispose();
        }
    }

    private void CancelPrefetch()
    {
        prefetch?.Cancel();
        prefetch = null;
        prefetchTarget = null;
    }

    private void RefreshPrefetch()
    {
        if (!playRequested || Player == null || buffering || !AppServices.Audio.CanFill ||
            Queue.PeekNext() is not { Id: > 0 } next || next.Id == Queue.Current?.Id)
        {
            CancelPrefetch();
            return;
        }

        var account = AppServices.Api.CurrentUser?.Id ?? 0;
        var quality = (AudioQuality)Preferences.Get("quality", 192000);
        var target = (next, account, quality);
        if (prefetchTarget == target) return;
        CancelPrefetch();
        prefetchTarget = target;
        if (AppServices.Offline.FindAudio(next) != null || AppServices.Audio.Find(account, next.Id, quality) != null) return;

        var request = new CancellationTokenSource();
        prefetch = request;
        _ = PrefetchAsync(next.Id, account, quality, request);
    }

    private async Task PrefetchAsync(long trackId, long account, AudioQuality quality, CancellationTokenSource request)
    {
        try
        {
            LogState("prefetch.start", $"next={trackId} quality={(int)quality}");
            var stream = await AppServices.Api.GetStreamAsync(trackId, quality, request.Token);
            if ((AppServices.Api.CurrentUser?.Id ?? 0) != account) return;
            await AppServices.Audio.StoreAsync(account, stream, request.Token);
            if (!request.IsCancellationRequested)
                LogState("prefetch.result", $"next={trackId} cached={AppServices.Audio.Find(account, trackId, quality) != null}");
        }
        catch (System.OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error)
        {
            LogState("prefetch.error", $"next={trackId} type={error.GetType().Name}");
        }
        finally
        {
            if (ReferenceEquals(prefetch, request)) prefetch = null;
            request.Dispose();
        }
    }

    private void ResetStreamWatch(int position)
    {
        lastStreamPosition = position;
        lastStreamProgress = System.Environment.TickCount64;
    }

    private int RecoveryPosition()
    {
        var position = (int)Position.TotalMilliseconds;
        return position > 0 ? position : lastStreamPosition;
    }

    internal void CheckStreamProgress(long now)
    {
        Interlocked.Exchange(ref lastStreamCheck, now);
        if (!playRequested || !remoteSource || IsLoading || Player == null) return;
        var position = RecoveryPosition();
        if (position != lastStreamPosition)
        {
            lastStreamPosition = position;
            lastStreamProgress = now;
        }
        else if (now - lastStreamProgress >= StallTimeoutMs)
        {
            LogState("stream.stalled", "positionMs=" + position);
            RecoverOrFail(position, activeRecoveryAttempt, null, true, "stall", new IOException("音频长时间未收到数据，请重试播放。"));
        }
    }

    private void RecoverOrFail(int position, int attempt, string? cachedAudio, bool transient, string reason, Exception error)
    {
        if (cachedAudio != null) AppServices.Audio.Discard(cachedAudio);
        if (playRequested && attempt < RecoveryLimit && (cachedAudio != null || remoteSource && transient)) {
            LogState("recovery.retry", $"reason={reason} attempt={attempt + 1} resumeMs={position}");
            _ = RecoverAsync(position, attempt + 1);
        } else {
            LogState("recovery.stop", $"reason={reason} attempt={attempt} transient={transient}");
            ReleasePlayer(); Fail(error);
        }
    }
    private async Task RecoverAsync(int position, int attempt)
    {
        try { await LoadCurrentAsync(position, attempt); }
        catch { /* The controller exposes the final error after bounded recovery. */ }
    }
    private static async Task RememberAsync(Track track)
    {
        try { await AppServices.Offline.RememberAsync(track); }
        catch (Exception error) { global::Android.Util.Log.Warn("Petrichor", "Recent playback: " + error.Message); }
    }
    private bool RequestFocus()
    {
        focus ??= new AudioFocusRequestClass.Builder(AudioFocus.Gain)
            .SetAudioAttributes(new AudioAttributes.Builder().SetUsage(AudioUsageKind.Media)!.SetContentType(AudioContentType.Music)!.Build()!)!
            .SetOnAudioFocusChangeListener(this)!.Build()!;
        var result = audio.RequestAudioFocus(focus!);
        LogState("focus.request", "result=" + result);
        return result == AudioFocusRequest.Granted;
    }
    private void SetNetworkLock(bool enabled)
    {
        if (enabled) {
            if (wifiLock == null) {
                var wifi = (WifiManager)global::Android.App.Application.Context.GetSystemService(global::Android.Content.Context.WifiService)!;
                wifiLock = wifi.CreateWifiLock(global::Android.Net.WifiMode.FullHighPerf, "Petrichor:stream");
                wifiLock!.SetReferenceCounted(false);
            }
            if (!wifiLock.IsHeld) wifiLock.Acquire();
        } else if (wifiLock?.IsHeld == true) wifiLock.Release();
    }
    private void ReleasePlayer()
    {
        var previous = Player; Player = null;
        previous?.Release(); previous?.Dispose(); SetNetworkLock(false);
    }
    private void PausePlayer() { if (IsPlaying) Player?.Pause(); SetNetworkLock(false); }
    public void Pause() => Pause("user");

    internal void Pause(string reason)
    {
        LogState("pause", "reason=" + reason);
        playRequested = false; loading?.Cancel(); cacheWrite?.Cancel(); IsLoading = false; resumeAfterFocus = false;
        buffering = false;
        PausePlayer(); if (focus != null) audio.AbandonAudioFocusRequest(focus); Notify();
    }
    public async Task ToggleAsync()
    {
        if (Queue.Current == null) return;
        if (playRequested || IsPlaying || IsLoading) Pause();
        else if (Player != null) {
            PlaybackService.Start();
            if (RequestFocus()) {
                SetNetworkLock(remoteSource); playRequested = true;
                ResetStreamWatch((int)Position.TotalMilliseconds);
                Player.Start(); LogState("resume", "reason=user"); Notify();
            }
        } else await PlayCurrentAsync();
    }
    public async Task NextAsync(bool user = true)
    { LogState("next", "user=" + user); if (Queue.MoveNext(user)) await PlayCurrentAsync(); else Pause("queue_end"); }
    public async Task PreviousAsync()
    { LogState("previous"); if (Queue.MovePrevious()) await PlayCurrentAsync(); }
    public void Seek(TimeSpan time)
    {
        var position = (int)Math.Clamp(time.TotalMilliseconds, 0, Duration.TotalMilliseconds);
        ResetStreamWatch(position);
        Player?.SeekTo(position);
        Notify();
    }
    public new void Notify() { SamplePosition(); RefreshPrefetch(); if (IsUiActive) Changed?.Invoke(); PlaybackService.Refresh(); }
    private void Fail(Exception error)
    {
        LogState("failure", "type=" + error.GetType().Name + " code=" + error.HResult);
        Error = error.Message; playRequested = resumeAfterFocus = false; PausePlayer();
        if (focus != null) audio.AbandonAudioFocusRequest(focus);
        Notify();
    }
    private void LogState(string name, string details = "")
    {
        if (!PlaybackDiagnostics.Enabled) return;
        PlaybackDiagnostics.Write(name, $"track={Queue.Current?.Id ?? 0} index={Queue.Index} positionMs={(long)Position.TotalMilliseconds} durationMs={(long)Duration.TotalMilliseconds} playing={IsPlaying} requested={playRequested} loading={IsLoading} remote={remoteSource} ui={IsUiActive} powerSave={PlaybackDiagnostics.PowerSaveMode} {details}");
    }
    public void OnAudioFocusChange(AudioFocus change)
    {
        LogState("focus", "change=" + change);
        MainThread.BeginInvokeOnMainThread(() => {
            if (change == AudioFocus.LossTransientCanDuck) Player?.SetVolume(.2f, .2f);
            else if (change == AudioFocus.LossTransient) { resumeAfterFocus |= playRequested; playRequested = false; loading?.Cancel(); IsLoading = false; PausePlayer(); Notify(); }
            else if (change == AudioFocus.Loss) Pause("focus_loss");
            else if (change == AudioFocus.Gain) {
                Player?.SetVolume(1, 1);
                if (resumeAfterFocus) {
                    resumeAfterFocus = false;
                    if (Player != null) { SetNetworkLock(remoteSource); playRequested = true; ResetStreamWatch((int)Position.TotalMilliseconds); Player.Start(); LogState("resume", "reason=focus_gain"); Notify(); }
                    else _ = RecoverAsync(0, 0);
                }
            }
        });
    }
}
