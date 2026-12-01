using System.Net;
using Android.Media;
using Petrichor.Core;
using Petrichor.Mobile.Services;

internal static class AudioCacheTests
{
    public static async Task Run(PlaybackController playback, Action<bool, string> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "petrichor-audio-test-" + Guid.NewGuid());
        var previous = AppServices.Audio;
        using var handler = new AudioHandler();
        using var http = new HttpClient(handler);
        var wifi = true;
        var cache = new AudioCache(root, http, () => wifi);
        try
        {
            await cache.StoreAsync(12, FakeApi.Stream(1), CancellationToken.None);
            var path = cache.Find(12, 1, AudioQuality.High);
            check(path != null && File.ReadAllBytes(path).SequenceEqual(new byte[] { 1, 2, 3 }),
                "A completed audio response is available on disk");
            check(cache.Find(13, 1, AudioQuality.High) == null && cache.Find(12, 1, AudioQuality.Lossless) == null,
                "Audio cache reads are isolated by account and requested quality");

            handler.Length = 5;
            await cache.StoreAsync(12, FakeApi.Stream(2), CancellationToken.None);
            check(cache.Find(12, 2, AudioQuality.High) == null && !Directory.EnumerateFiles(root, "*.part").Any(),
                "A truncated audio response is discarded with its partial file");
            var preview = FakeApi.Stream(3);
            preview.IsPreview = true;
            await cache.StoreAsync(12, preview, CancellationToken.None);
            wifi = false;
            await cache.StoreAsync(12, FakeApi.Stream(4), CancellationToken.None);
            check(handler.Requests == 2, "Preview and non-Wi-Fi playback do not start cache downloads");

            AppServices.Audio = cache;
            AppServices.Api.CurrentUser = new UserProfile { Id = 12 };
            var requests = 0;
            AppServices.Api.Request = (id, _) => { requests++; return Task.FromResult(FakeApi.Stream(id)); };
            await playback.PlayAsync([new Track { Id = 1 }]);
            check(requests == 0 && playback.Player?.Source == path, "Replay uses cached audio before requesting a stream URL");
            playback.Pause();

            MediaPlayer.RejectSource = source => source == path;
            await playback.PlayAsync([new Track { Id = 1 }]);
            check(requests == 1 && playback.Player?.Source?.StartsWith("https:") == true && cache.Find(12, 1, AudioQuality.High) == null,
                "An unreadable cached copy is evicted and playback retries online");
            playback.Pause();
            MediaPlayer.RejectSource = null;
            wifi = true;
            handler.Length = 3;

            var local = new Track { Id = -1, LocalFilePath = "/test/local.audio" };
            var next = new Track { Id = 5 };
            await playback.PlayAsync([local, next]);
            string? prefetched = null;
            for (var i = 0; i < 200 && prefetched == null; i++)
            {
                prefetched = cache.Find(12, next.Id, AudioQuality.High);
                if (prefetched == null) await Task.Delay(5);
            }
            check(prefetched != null && requests == 2 && playback.Queue.Current?.Id == local.Id,
                "Wi-Fi playback completes the next track's cache before the queue advances");
            await playback.NextAsync();
            check(requests == 2 && playback.Player?.Source == prefetched,
                "A prefetched next track plays directly from cache without an extra URL lookup");
            playback.Pause();

            var prefetchToken = CancellationToken.None;
            AppServices.Api.Request = (_, token) => {
                prefetchToken = token;
                return Task.Delay(Timeout.Infinite, token).ContinueWith(_ => FakeApi.Stream(6), token);
            };
            await playback.PlayAsync([local, new Track { Id = 6 }]);
            playback.Player!.RaiseInfo(701);
            check(prefetchToken.IsCancellationRequested && playback.IsPlaying,
                "Buffering cancels speculative traffic while retaining the active player");
        }
        finally
        {
            playback.Pause();
            MediaPlayer.RejectSource = null;
            AppServices.Api.CurrentUser = null;
            AppServices.Api.Request = null;
            AppServices.Audio = previous;
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private sealed class AudioHandler : HttpMessageHandler
    {
        public int Requests { get; private set; }
        public int Length { get; set; } = 3;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            var content = new ByteArrayContent([1, 2, 3]);
            content.Headers.ContentLength = Length;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }
}
