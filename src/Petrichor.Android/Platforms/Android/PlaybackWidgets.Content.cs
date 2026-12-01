using Android.App;
using Android.Appwidget;
using Android.Content;
using Android.Graphics;
using Android.Views;
using Android.Widget;
using Petrichor.Core;
using Petrichor.Mobile.Services;

namespace Petrichor.Mobile;

internal static partial class PlaybackWidgets
{
    internal const string Configure = "configure", Login = "login";
    internal sealed record PlaylistPreset(long Id, string Name);
    private sealed record Item(long Id, string Title, string Detail);
    private sealed record ContentData(Item[] Items, string? CoverUrl = null);
    private sealed record Snapshot(long Account, long Playlist, DateTimeOffset ExpiresAt, ContentData Data, Bitmap? Cover, DateTimeOffset CoverRetryAt);
    private static readonly SemaphoreSlim ContentGate = new(1, 1);
    private static readonly Dictionary<WidgetContent, Snapshot> Snapshots = new();
    private static readonly (int Root, int Title, int Detail)[] ItemViews =
    [
        (Resource.Id.widget_item_1, Resource.Id.widget_item_title_1, Resource.Id.widget_item_detail_1),
        (Resource.Id.widget_item_2, Resource.Id.widget_item_title_2, Resource.Id.widget_item_detail_2),
        (Resource.Id.widget_item_3, Resource.Id.widget_item_title_3, Resource.Id.widget_item_detail_3)
    ];

    static PlaybackWidgets()
    {
        AppServices.AccountChanged += () => RefreshContentWidgets(global::Android.App.Application.Context);
    }

    internal static bool CoverBackgroundEnabled => Preferences.Get("widgetCoverBackgrounds", true);

    internal static void SetCoverBackground(bool enabled)
    {
        Preferences.Set("widgetCoverBackgrounds", enabled);
        var context = global::Android.App.Application.Context;
        lastUpdate = null;
        Refresh(context, PlaybackService.WidgetArtwork);
        RefreshContentWidgets(context);
    }

    private static void RefreshContentWidgets(Context context)
    {
        if (AppWidgetManager.GetInstance(context) is not { } manager) return;
        foreach (var choice in PinChoices.Where(choice => choice.Content != WidgetContent.Player))
        {
            var ids = FindIds(context, manager, choice);
            if (ids.Length > 0) Render(context, manager, ids, choice, null);
        }
        _ = RefreshContentAsync(context);
    }

    internal static PlaylistPreset? GetPreset()
    {
        if (AppServices.Api.CurrentUser is not { Id: > 0 } user) return null;
        var id = Preferences.Get($"widgetPlaylist.{user.Id}", 0L);
        return id > 0 ? new PlaylistPreset(id, Preferences.Get($"widgetPlaylistName.{user.Id}", "我的歌单")) : null;
    }

    internal static void SetPreset(Playlist playlist)
    {
        if (AppServices.Api.CurrentUser is not { Id: > 0 } user) return;
        Preferences.Set($"widgetPlaylistName.{user.Id}", playlist.Name);
        Preferences.Set($"widgetPlaylist.{user.Id}", playlist.Id);
        var context = global::Android.App.Application.Context;
        if (AppWidgetManager.GetInstance(context) is not { } manager) return;
        var choice = PinChoices.First(choice => choice.Content == WidgetContent.Playlist);
        var ids = FindIds(context, manager, choice);
        if (ids.Length == 0) return;
        Render(context, manager, ids, choice, null);
        _ = RefreshContentAsync(context);
    }

    internal static async Task RefreshContentAsync(Context context)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        var token = timeout.Token;
        var entered = false;
        try
        {
            if (AppWidgetManager.GetInstance(context) is not { } manager) return;
            var active = PinChoices.Where(choice => choice.Content != WidgetContent.Player)
                .Select(choice => (Choice: choice, Ids: FindIds(context, manager, choice)))
                .Where(widget => widget.Ids.Length > 0).ToArray();
            if (active.Length == 0) return;

            await ContentGate.WaitAsync(token);
            entered = true;
            await AppServices.InitializeAsync().WaitAsync(token);
            await Task.WhenAll(active.Select(widget => RefreshContentAsync(context, manager, widget.Choice, widget.Ids, token)));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { PlaybackDiagnostics.Write("widget.content_error", "type=" + error.GetType().Name); }
        finally { if (entered) ContentGate.Release(); }
    }

    private static async Task RefreshContentAsync(Context context, AppWidgetManager manager, WidgetChoice choice, int[] ids, CancellationToken token)
    {
        var account = AppServices.Api.CurrentUser?.Id ?? 0;
        var preset = choice.Content == WidgetContent.Playlist ? GetPreset()?.Id ?? 0 : 0;
        Snapshots.TryGetValue(choice.Content, out var previous);
        var sameSource = previous?.Account == account && previous.Playlist == preset;
        var now = DateTimeOffset.Now;
        var current = sameSource && previous!.ExpiresAt > now;
        var data = sameSource ? previous!.Data : new ContentData([]);
        var expires = current ? previous!.ExpiresAt : now.AddMinutes(15);
        if (!current)
        {
            try
            {
                data = await FetchContentAsync(choice.Content, account, preset, token);
                if (choice.Content == WidgetContent.Daily) expires = new DateTimeOffset(now.Date.AddDays(1));
            }
            catch (Exception error) when (error is MusicApiException or HttpRequestException or OperationCanceledException)
            {
                expires = now.AddMinutes(2);
            }
        }

        var sameCover = sameSource && data.CoverUrl == previous!.Data.CoverUrl;
        var cover = sameCover ? previous!.Cover : null;
        var coverRetryAt = sameCover ? previous!.CoverRetryAt : DateTimeOffset.MinValue;
        if (CoverBackgroundEnabled && cover == null && !token.IsCancellationRequested && coverRetryAt <= now &&
            data.CoverUrl is { Length: > 0 } coverUrl)
        {
            try
            {
                using var artwork = await MediaArtwork.LoadAsync(coverUrl, token);
                if (artwork != null)
                {
                    var sample = Bitmap.CreateScaledBitmap(artwork, 192, 192, true);
                    cover = ReferenceEquals(artwork, sample) ? artwork.Copy(Bitmap.Config.Argb8888!, false) : sample;
                }
            }
            catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException) { }
            if (cover == null) coverRetryAt = now.AddMinutes(2);
        }

        if ((AppServices.Api.CurrentUser?.Id ?? 0) != account ||
            (choice.Content == WidgetContent.Playlist && (GetPreset()?.Id ?? 0) != preset))
        {
            if (!ReferenceEquals(cover, previous?.Cover)) cover?.Dispose();
            return;
        }
        Snapshots[choice.Content] = new Snapshot(account, preset, expires, data, cover, coverRetryAt);
        if (!ReferenceEquals(cover, previous?.Cover)) previous?.Cover?.Dispose();
        Render(context, manager, ids, choice, null);
    }

    private static async Task<ContentData> FetchContentAsync(WidgetContent content, long account, long preset, CancellationToken token)
    {
        switch (content)
        {
            case WidgetContent.Recommended:
                var playlists = (await AppServices.Api.GetRecommendedPlaylistsAsync(12, token)).Where(playlist => playlist.Id > 0).Take(3).ToArray();
                return new ContentData(playlists.Select(playlist => new Item(playlist.Id, playlist.Name,
                    playlist.TrackCount > 0 ? $"{playlist.TrackCount} 首" : "查看歌单")).ToArray(), playlists.FirstOrDefault()?.CoverUrl);
            case WidgetContent.Daily when account > 0:
                var daily = await AppServices.Api.GetDailySongsAsync(token);
                return new ContentData(TrackItems(daily), daily.FirstOrDefault(track => !string.IsNullOrWhiteSpace(track.Album?.CoverUrl))?.Album?.CoverUrl);
            case WidgetContent.Playlist when preset > 0:
                var playlist = await AppServices.Api.GetPlaylistAsync(preset, token);
                return new ContentData(TrackItems(playlist.Tracks), playlist.CoverUrl);
            default:
                return new ContentData([]);
        }
    }

    private static Item[] TrackItems(IEnumerable<Track> tracks) => tracks.Where(track => track.Id > 0).Take(3)
        .Select(track => new Item(track.Id, track.Name, track.ArtistText)).ToArray();

    private static RemoteViews CreateContentViews(Context context, WidgetChoice choice, Layout layout, bool preview = false)
    {
        var views = new RemoteViews(context.PackageName, layout.ResourceId);
        var content = choice.Content;
        var account = AppServices.Api.CurrentUser?.Id ?? 0;
        var preset = content == WidgetContent.Playlist ? GetPreset() : null;
        Snapshot? snapshot = null;
        if (!preview && Snapshots.TryGetValue(content, out var saved) && saved.Account == account && saved.Playlist == (preset?.Id ?? 0))
            snapshot = saved;
        var backdrop = ApplyCoverBackground(views, snapshot?.Cover);
        var title = context.GetString(choice.Label);
        var subtitle = content switch
        {
            WidgetContent.Playlist => preview ? "播放收藏的歌单" : preset?.Name ?? "选择要播放的歌单",
            WidgetContent.Daily => preview || account > 0 ? "播放今日推荐" : "登录后播放",
            _ => "浏览推荐歌单"
        };
        views.SetTextViewText(Resource.Id.widget_data_title, title);
        views.SetTextViewText(Resource.Id.widget_data_subtitle, subtitle);
        views.SetImageViewResource(Resource.Id.widget_data_icon, content switch
        {
            WidgetContent.Recommended => Resource.Drawable.widget_icon_discover,
            WidgetContent.Playlist => Resource.Drawable.widget_icon_library,
            _ => Resource.Drawable.widget_icon_play
        });

        if (!preview)
        {
            using var primary = content switch
            {
                WidgetContent.Playlist when preset != null => Control(context, "widget_playlist", PlaylistIdExtra, preset.Id),
                WidgetContent.Playlist => Open(context, account > 0 ? Configure : Login),
                WidgetContent.Daily when account > 0 => Control(context, "widget_daily"),
                WidgetContent.Daily => Open(context, Login),
                _ => Open(context, Discover)
            };
            views.SetOnClickPendingIntent(Resource.Id.widget_primary, primary);
            views.SetContentDescription(Resource.Id.widget_primary, $"{title} · {subtitle}");
            if (layout.Secondary)
            {
                var route = content switch { WidgetContent.Playlist => Configure, WidgetContent.Daily => account > 0 ? Daily : Login, _ => Discover };
                using var secondary = Open(context, route);
                views.SetOnClickPendingIntent(Resource.Id.widget_secondary, secondary);
                views.SetContentDescription(Resource.Id.widget_secondary, content == WidgetContent.Playlist ? "更换快捷播放歌单" : "查看全部");
            }
        }

        if (layout.Items == 0) return views;
        Item[] items = [];
        if (preview) items = [new(0, content == WidgetContent.Recommended ? "轻松听 · 精选歌单" : "晴天", content == WidgetContent.Recommended ? "18 首" : "示例歌曲")];
        else if (snapshot != null) items = snapshot.Data.Items;

        if (items.Length == 0)
        {
            var (emptyTitle, detail) = content switch
            {
                WidgetContent.Playlist when preset == null => ("设置快捷播放", "选定后可直接在桌面播放"),
                WidgetContent.Playlist => (preset!.Name, "点上方播放歌单"),
                WidgetContent.Daily when account == 0 => ("每日为你更新", "登录网易云音乐查看"),
                WidgetContent.Daily => ("查看每日推荐", "在应用内浏览今日歌曲"),
                _ => ("发现更多歌单", "打开歌单广场")
            };
            items = [new(0, emptyTitle, detail)];
        }

        for (var i = 0; i < layout.Items; i++)
        {
            var (root, name, detail) = ItemViews[i];
            if (i >= items.Length)
            {
                views.SetViewVisibility(root, ViewStates.Gone);
                continue;
            }

            var item = items[i];
            views.SetTextViewText(name, item.Title);
            views.SetTextViewText(detail, item.Detail);
            views.SetViewVisibility(root, ViewStates.Visible);
            views.SetInt(root, "setBackgroundResource", backdrop ? Resource.Drawable.widget_item_translucent : Resource.Drawable.widget_accent);
            if (preview) continue;
            using var action = content switch
            {
                WidgetContent.Recommended when item.Id > 0 => Open(context, PlaylistRoute + item.Id),
                WidgetContent.Recommended => Open(context, Discover),
                WidgetContent.Daily when item.Id > 0 => Control(context, "widget_daily", TrackIdExtra, item.Id),
                WidgetContent.Daily => Open(context, account > 0 ? Daily : Login),
                WidgetContent.Playlist when preset != null => Control(context, "widget_playlist", PlaylistIdExtra, preset.Id, item.Id),
                _ => Open(context, account > 0 ? Configure : Login)
            };
            views.SetOnClickPendingIntent(root, action);
            views.SetContentDescription(root, $"{item.Title} · {item.Detail}");
        }

        return views;
    }
}
