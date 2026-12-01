using System.Net;
using Petrichor.Core;

namespace Petrichor.Mobile.Services;

// Completed audio only. This cache is separate from the user's saved downloads.
internal sealed class AudioCache(string root, HttpClient http, Func<bool> canFill)
{
    private const long FileLimit = 32 * 1024 * 1024;
    private const long CacheLimit = 128 * 1024 * 1024;
    private const int BytesPerSecond = 256 * 1024;
    private readonly SemaphoreSlim writer = new(1, 1);
    private readonly object files = new();
    internal bool CanFill => canFill();

    private string PathFor(long account, long track, AudioQuality quality) =>
        Path.Combine(root, FormattableString.Invariant($"{account}-{track}-{(int)quality}.audio"));

    public string? Find(long account, long track, AudioQuality quality)
    {
        var path = PathFor(account, track, quality);
        lock (files)
        {
            try
            {
                if (new FileInfo(path) is { Exists: true, Length: > 0 })
                {
                    File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
                    return path;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    public void Discard(string path)
    {
        lock (files) TryDelete(path);
    }

    public async Task StoreAsync(long account, StreamInfo stream, CancellationToken cancellationToken)
    {
        if (stream.IsPreview || stream.TrackId <= 0 || stream.Url == null || !canFill()) return;
        var path = PathFor(account, stream.TrackId, stream.RequestedQuality);
        var partial = path + ".part";
        var entered = false;
        try
        {
            await writer.WaitAsync(cancellationToken).ConfigureAwait(false);
            entered = true;
            if (!canFill() || Find(account, stream.TrackId, stream.RequestedQuality) != null) return;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromMinutes(3));
            var token = deadline.Token;
            using var response = await http.GetAsync(stream.Url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            var length = response.Content.Headers.ContentLength;
            if (response.StatusCode != HttpStatusCode.OK || length is null or <= 0 or > FileLimit) return;

            Directory.CreateDirectory(root);
            await using (var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
            await using (var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
            {
                var buffer = new byte[65536];
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                long total = 0;
                while (total < length.Value)
                {
                    if (!canFill()) return;
                    var count = await input.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                    if (count == 0 || total + count > length.Value) return;
                    await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                    total += count;
                    var delay = TimeSpan.FromSeconds((double)total / BytesPerSecond) - elapsed.Elapsed;
                    if (total < length.Value && delay > TimeSpan.Zero) await Task.Delay(delay, token).ConfigureAwait(false);
                }
            }

            token.ThrowIfCancellationRequested();
            lock (files)
            {
                File.Move(partial, path, true);
                long total = 0;
                foreach (var file in new DirectoryInfo(root).EnumerateFiles("*.audio").OrderByDescending(file => file.LastWriteTimeUtc))
                {
                    total += file.Length;
                    if (total > CacheLimit) TryDelete(file.FullName);
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or HttpRequestException or OperationCanceledException) { }
        finally
        {
            if (entered)
            {
                TryDelete(partial);
                writer.Release();
            }
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
