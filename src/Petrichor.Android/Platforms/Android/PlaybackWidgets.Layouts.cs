using Android.Appwidget;
using Android.Content;
using Android.Graphics;
using Android.Views;
using Android.Widget;
using Petrichor.Mobile.Services;
using SizeF = Android.Util.SizeF;

namespace Petrichor.Mobile;

internal static partial class PlaybackWidgets
{
    private sealed record Layout(int Width, int Height, int ResourceId, int Items = 0, bool Secondary = false);
    private static readonly Layout Button = new(52, 48, Resource.Layout.widget_button);
    private static readonly Layout Quick = new(108, 48, Resource.Layout.widget_quick);
    private static readonly Layout Mini = new(116, 104, Resource.Layout.widget_mini);
    private static readonly Layout Bar = new(224, 52, Resource.Layout.widget_bar);
    private static readonly Layout Cover = new(226, 108, Resource.Layout.widget_cover);
    private static readonly Layout TallCover = new(156, 174, Resource.Layout.widget_cover_tall);

    private static Layout[] Layouts(WidgetChoice choice) => choice.Content switch
    {
        WidgetContent.Player when choice.Layout == Resource.Layout.widget_button => [Button, Quick, Mini, Bar],
        WidgetContent.Player when choice.Layout == Resource.Layout.widget_mini => [Button, Quick, Mini, Bar, Cover],
        WidgetContent.Player => [Quick, Mini, Bar, Cover, TallCover],
        _ => [
            new(108, 56, Resource.Layout.widget_data_strip),
            new(116, 104, Resource.Layout.widget_data_short, 1),
            new(152, 104, choice.Layout, 1, Secondary: true),
            new(146, 156, Resource.Layout.widget_data_tall, 2, Secondary: true),
            new(224, 112, Resource.Layout.widget_data_wide, 2, Secondary: true),
            new(146, 204, Resource.Layout.widget_data_full, 3, Secondary: true)
        ]
    };

    private static RemoteViews CreatePreview(Context context, WidgetChoice choice)
    {
        var layout = Layouts(choice).First(candidate => candidate.ResourceId == choice.Layout);
        if (choice.Content == WidgetContent.Player)
        {
            var views = new RemoteViews(context.PackageName, layout.ResourceId);
            if (layout == Mini || layout == Bar || layout == Cover)
            {
                views.SetProgressBar(Resource.Id.widget_progress, 100, 44, false);
                views.SetViewVisibility(Resource.Id.widget_progress, ViewStates.Visible);
            }
            return views;
        }

        return CreateContentViews(context, choice, layout, preview: true);
    }

    private static void Render(Context context, AppWidgetManager manager, int[] ids, WidgetChoice choice, Bitmap? artwork)
    {
        var layouts = Layouts(choice);
        Bitmap? cover = null;
        try
        {
            if (choice.Content == WidgetContent.Player && artwork != null)
                cover = Bitmap.CreateScaledBitmap(artwork, 192, 192, true);

            RemoteViews Create(Layout layout) => choice.Content == WidgetContent.Player
                ? CreatePlayerViews(context, layout, cover)
                : CreateContentViews(context, choice, layout);

            if (OperatingSystem.IsAndroidVersionAtLeast(31))
            {
                var responsive = new Dictionary<SizeF, RemoteViews>();
                try
                {
                    foreach (var layout in layouts)
                        responsive.Add(new SizeF(layout.Width, layout.Height), Create(layout));
                    using var views = new RemoteViews(responsive);
                    manager.UpdateAppWidget(ids, views);
                }
                finally
                {
                    foreach (var size in responsive.Keys) size.Dispose();
                    foreach (var views in responsive.Values) views.Dispose();
                }
            }
            else
            {
                foreach (var id in ids)
                {
                    using var options = manager.GetAppWidgetOptions(id);
                    var width = options?.GetInt(AppWidgetManager.OptionAppwidgetMinWidth) ?? 0;
                    var height = options?.GetInt(AppWidgetManager.OptionAppwidgetMinHeight) ?? 0;
                    var fitting = layouts.Where(layout => layout.Width <= width && layout.Height <= height)
                        .MaxBy(layout => layout.Width * layout.Height) ?? layouts[0];
                    using var views = Create(fitting);
                    manager.UpdateAppWidget(id, views);
                }
            }
        }
        finally { if (!ReferenceEquals(artwork, cover)) cover?.Dispose(); }
    }

    private static RemoteViews CreatePlayerViews(Context context, Layout layout, Bitmap? cover)
    {
        var views = new RemoteViews(context.PackageName, layout.ResourceId);
        ApplyCoverBackground(views, cover);
        var playback = AppServices.Playback;
        var track = playback.Queue.Current;
        var requested = playback.IsPlaybackRequested;
        using var open = Open(context, Player);
        using var toggle = Control(context, "widget_toggle");
        views.SetOnClickPendingIntent(Resource.Id.widget_root, open);
        views.SetOnClickPendingIntent(Resource.Id.widget_toggle, toggle);
        views.SetContentDescription(Resource.Id.widget_toggle, requested ? "暂停" : "播放");
        views.SetImageViewResource(Resource.Id.widget_toggle, requested ? Resource.Drawable.widget_icon_pause : Resource.Drawable.widget_icon_play);
        views.SetInt(Resource.Id.widget_toggle, "setBackgroundResource", requested ? Resource.Drawable.widget_playing : Resource.Drawable.widget_play);

        if (layout == Button) return views;
        views.SetTextViewText(Resource.Id.widget_title, track?.Name ?? "Petrichor");
        views.SetTextViewText(Resource.Id.widget_artist, playback.IsLoading ? "正在加载歌曲" : track?.ArtistText ?? "选择歌曲开始播放");
        if (layout == Quick) return views;

        if (cover != null) views.SetImageViewBitmap(Resource.Id.widget_artwork, cover);
        else views.SetImageViewResource(Resource.Id.widget_artwork, Resource.Drawable.widget_artwork_fallback);
        var duration = playback.Duration.TotalMilliseconds;
        var position = playback.Position.TotalMilliseconds;
        var progress = duration <= 0 ? 0 : (int)Math.Clamp(position * 1000 / duration, 0, 1000);
        views.SetProgressBar(Resource.Id.widget_progress, 1000, progress, false);
        views.SetViewVisibility(Resource.Id.widget_progress, duration > 0 ? ViewStates.Visible : ViewStates.Invisible);
        if (layout != Mini)
        {
            using var previous = track == null ? Open(context, Player) : Control(context, "widget_previous");
            using var next = track == null ? Open(context, Player) : Control(context, "widget_next");
            views.SetOnClickPendingIntent(Resource.Id.widget_previous, previous);
            views.SetOnClickPendingIntent(Resource.Id.widget_next, next);
        }
        return views;
    }

    private static bool ApplyCoverBackground(RemoteViews views, Bitmap? cover)
    {
        var show = cover != null && CoverBackgroundEnabled;
        if (show) views.SetImageViewBitmap(Resource.Id.widget_backdrop, cover);
        else views.SetImageViewResource(Resource.Id.widget_backdrop, 0);
        views.SetViewVisibility(Resource.Id.widget_backdrop, show ? ViewStates.Visible : ViewStates.Gone);
        return show;
    }
}
