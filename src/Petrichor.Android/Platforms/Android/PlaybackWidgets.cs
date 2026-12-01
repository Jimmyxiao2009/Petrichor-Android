using Android.App;
using Android.Appwidget;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Widget;
using Petrichor.Mobile.Services;

namespace Petrichor.Mobile;

internal static partial class PlaybackWidgets
{
    internal const string Destination = "app.petrichor.music.widget.destination";
    internal const string Player = "player", Daily = "daily", Discover = "discover", Library = "library", Liked = "liked";
    internal const string PlaylistRoute = "playlist/", TrackIdExtra = "app.petrichor.music.widget.track", PlaylistIdExtra = "app.petrichor.music.widget.playlist";
    internal enum WidgetContent { Player, Recommended, Playlist, Daily }
    internal sealed record WidgetChoice(Type Provider, int Layout, int Label, int Description, string Icon, WidgetContent Content = WidgetContent.Player);

    internal static IReadOnlyList<WidgetChoice> PinChoices { get; } =
    [
        new(typeof(PlayButtonWidget), Resource.Layout.widget_button, Resource.String.widget_button_name, Resource.String.widget_button_description, "play"),
        new(typeof(MiniPlayerWidget), Resource.Layout.widget_mini, Resource.String.widget_mini_name, Resource.String.widget_mini_description, "music"),
        new(typeof(PlaybackBarWidget), Resource.Layout.widget_bar, Resource.String.widget_bar_name, Resource.String.widget_bar_description, "queue"),
        new(typeof(CoverPlayerWidget), Resource.Layout.widget_cover, Resource.String.widget_cover_name, Resource.String.widget_cover_description, "album"),
        new(typeof(RecommendationsWidget), Resource.Layout.widget_recommend, Resource.String.widget_recommend_name, Resource.String.widget_recommend_description, "explore", WidgetContent.Recommended),
        new(typeof(PlaylistsWidget), Resource.Layout.widget_playlists, Resource.String.widget_playlists_name, Resource.String.widget_playlists_description, "playlist", WidgetContent.Playlist),
        new(typeof(DailyRecommendationsWidget), Resource.Layout.widget_daily, Resource.String.widget_daily_name, Resource.String.widget_daily_description, "today", WidgetContent.Daily)
    ];
    private static readonly WidgetChoice[] Players = PinChoices.Where(choice => choice.Content == WidgetContent.Player).ToArray();
    private static (long Id, string Title, string Artist, bool Requested, bool Loading, int Position, int Duration, Bitmap? Artwork)? lastUpdate;
    private static int publishingPreviews;

    internal static bool PinSupported(Context context) => AppWidgetManager.GetInstance(context)?.IsRequestPinAppWidgetSupported == true;

    internal static bool RequestPin(Context context, Type provider)
    {
        var manager = AppWidgetManager.GetInstance(context);
        if (manager?.IsRequestPinAppWidgetSupported != true) return false;
        using var component = new ComponentName(context, Java.Lang.Class.FromType(provider));
        var requested = manager.RequestPinAppWidget(component, null, null);
        PlaybackDiagnostics.Write("widget.pin", $"provider={provider.Name} requested={requested}");
        return requested;
    }

    internal static void PublishPreviews()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(35)) return;
        const string key = "widgetPreviewBuild";
        var build = AppInfo.Current.BuildString;
        if (Preferences.Get(key, "") == build || Interlocked.Exchange(ref publishingPreviews, 1) != 0) return;

        _ = Task.Run(() =>
        {
            try
            {
                var context = global::Android.App.Application.Context;
                if (!OperatingSystem.IsAndroidVersionAtLeast(35) || AppWidgetManager.GetInstance(context) is not { } manager) return;
                var published = 0;
                foreach (var choice in PinChoices)
                {
                    using var component = new ComponentName(context, Java.Lang.Class.FromType(choice.Provider));
                    using var preview = CreatePreview(context, choice);
                    if (manager.SetWidgetPreview(component, AppWidgetCategory.HomeScreen, preview)) published++;
                }

                var registered = manager.GetInstalledProvidersForPackage(context.PackageName!, null)?.Count ?? 0;
                PlaybackDiagnostics.Write("widget.previews", $"registered={registered} published={published}");
                if (published == PinChoices.Count) Preferences.Set(key, build);
            }
            catch (Java.Lang.RuntimeException error)
            {
                PlaybackDiagnostics.Write("widget.preview_error", "type=" + error.GetType().Name);
            }
            finally { Volatile.Write(ref publishingPreviews, 0); }
        });
    }

    internal static void Refresh(Context context, Bitmap? artwork)
    {
        var playback = AppServices.Playback;
        var track = playback.Queue.Current;
        var current = (track?.Id ?? 0, track?.Name ?? "", track?.ArtistText ?? "", playback.IsPlaybackRequested,
            playback.IsLoading, (int)(playback.Position.TotalSeconds / 5), (int)playback.Duration.TotalSeconds, artwork);
        if (lastUpdate == current) return;
        lastUpdate = current;

        if (AppWidgetManager.GetInstance(context) is not { } manager) return;
        foreach (var choice in Players)
        {
            var ids = FindIds(context, manager, choice);
            if (ids.Length > 0) Render(context, manager, ids, choice, artwork);
        }
    }

    private static int[] FindIds(Context context, AppWidgetManager manager, WidgetChoice choice)
    {
        using var component = new ComponentName(context, Java.Lang.Class.FromType(choice.Provider));
        return manager.GetAppWidgetIds(component) ?? [];
    }

    internal static void UpdateProvider(Context context, AppWidgetManager manager, int[] ids, Type provider)
    {
        var choice = PinChoices.First(choice => choice.Provider == provider);
        Render(context, manager, ids, choice, PlaybackService.WidgetArtwork);
    }

    private static PendingIntent? Open(Context context, string route) =>
        PendingIntent.GetActivity(context, 0, new Intent(context, typeof(MainActivity))
            .SetAction(Destination + "." + route)
            .AddFlags(ActivityFlags.ClearTop | ActivityFlags.SingleTop)
            .PutExtra(Destination, route), PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);

    private static PendingIntent? Control(Context context, string action, string? extra = null, long id = 0, long track = 0)
    {
        using var intent = new Intent(context, typeof(PlaybackService)).SetAction(action);
        if (extra != null)
        {
            intent.SetData(Android.Net.Uri.Parse($"petrichor-widget://control/{action}/{id}/{track}"));
            intent.PutExtra(extra, id);
        }
        if (track > 0) intent.PutExtra(TrackIdExtra, track);
        return PendingIntent.GetForegroundService(context, 0, intent, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
    }
}

public abstract class HomeWidgetProvider : AppWidgetProvider
{
    public override void OnUpdate(Context? context, AppWidgetManager? manager, int[]? ids)
    {
        if (context == null || manager == null || ids is not { Length: > 0 }) return;
        PlaybackWidgets.UpdateProvider(context, manager, ids, GetType());
        if (this is ContentWidgetProvider) RequestContentRefresh(context);
    }

    public override void OnAppWidgetOptionsChanged(Context? context, AppWidgetManager? manager, int id, Bundle? options)
    {
        if (context == null || manager == null) return;
        PlaybackWidgets.UpdateProvider(context, manager, [id], GetType());
        if (this is ContentWidgetProvider) RequestContentRefresh(context);
    }

    private async void RequestContentRefresh(Context context)
    {
        using var pending = GoAsync();
        try { await PlaybackWidgets.RefreshContentAsync(context); }
        finally { pending?.Finish(); }
    }
}

public abstract class PlayerWidgetProvider : HomeWidgetProvider { }
public abstract class ContentWidgetProvider : HomeWidgetProvider { }

[BroadcastReceiver(Exported = false, Label = "@string/widget_button_name")]
[IntentFilter([AppWidgetManager.ActionAppwidgetUpdate])]
[MetaData("android.appwidget.provider", Resource = "@xml/widget_button_info")]
public sealed class PlayButtonWidget : PlayerWidgetProvider { }

[BroadcastReceiver(Exported = false, Label = "@string/widget_mini_name")]
[IntentFilter([AppWidgetManager.ActionAppwidgetUpdate])]
[MetaData("android.appwidget.provider", Resource = "@xml/widget_mini_info")]
public sealed class MiniPlayerWidget : PlayerWidgetProvider { }

[BroadcastReceiver(Exported = false, Label = "@string/widget_bar_name")]
[IntentFilter([AppWidgetManager.ActionAppwidgetUpdate])]
[MetaData("android.appwidget.provider", Resource = "@xml/widget_bar_info")]
public sealed class PlaybackBarWidget : PlayerWidgetProvider { }

[BroadcastReceiver(Exported = false, Label = "@string/widget_cover_name")]
[IntentFilter([AppWidgetManager.ActionAppwidgetUpdate])]
[MetaData("android.appwidget.provider", Resource = "@xml/widget_cover_info")]
public sealed class CoverPlayerWidget : PlayerWidgetProvider { }

[BroadcastReceiver(Exported = false, Label = "@string/widget_recommend_name")]
[IntentFilter([AppWidgetManager.ActionAppwidgetUpdate])]
[MetaData("android.appwidget.provider", Resource = "@xml/widget_recommend_info")]
public sealed class RecommendationsWidget : ContentWidgetProvider { }

[BroadcastReceiver(Exported = false, Label = "@string/widget_playlists_name")]
[IntentFilter([AppWidgetManager.ActionAppwidgetUpdate])]
[MetaData("android.appwidget.provider", Resource = "@xml/widget_playlists_info")]
public sealed class PlaylistsWidget : ContentWidgetProvider { }

[BroadcastReceiver(Exported = false, Label = "@string/widget_daily_name")]
[IntentFilter([AppWidgetManager.ActionAppwidgetUpdate])]
[MetaData("android.appwidget.provider", Resource = "@xml/widget_daily_info")]
public sealed class DailyRecommendationsWidget : ContentWidgetProvider { }
