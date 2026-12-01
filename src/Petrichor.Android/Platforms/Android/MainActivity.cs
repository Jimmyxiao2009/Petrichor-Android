using Android.App;
using Android.Content.PM;
using Android.OS;
using Petrichor.Mobile.Pages;
using Petrichor.Mobile.Services;
namespace Petrichor.Mobile;
[Activity(Theme = "@style/Maui.SplashTheme", MainLauncher = true, LaunchMode = LaunchMode.SingleTop,
    ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
public class MainActivity : MauiAppCompatActivity
{
    public static MainActivity? Instance { get; private set; }
    private string? widgetDestination;
    // MAUI switches from the splash theme to its Material 3 theme inside OnCreate, before any view is
    // inflated. Overlaying the palette here lets native Material views inflate with the app colors.
    protected override void OnApplyThemeResource(Android.Content.Res.Resources.Theme? theme, int resid, bool first)
    {
        base.OnApplyThemeResource(theme, resid, first);
        ThemeColors.ApplyOverlay(this, theme);
    }
    protected override void OnCreate(Bundle? state)
    {
        Instance = this;
        widgetDestination = Intent?.GetStringExtra(PlaybackWidgets.Destination);
        Intent?.RemoveExtra(PlaybackWidgets.Destination);
        base.OnCreate(state);
        VolumeControlStream=Android.Media.Stream.Music;
        Window?.SetSoftInputMode(Android.Views.SoftInput.AdjustResize);
        ThemeColors.Apply(this);
    }
    protected override void OnNewIntent(Android.Content.Intent? intent)
    {
        base.OnNewIntent(intent);
        widgetDestination = intent?.GetStringExtra(PlaybackWidgets.Destination);
        intent?.RemoveExtra(PlaybackWidgets.Destination);
#if DEBUG
        if (intent?.GetStringExtra("qa-page") is { } page) _ = UI.ReviewRoutes.OpenAsync(page, intent.GetLongExtra("qa-id", 0));
#endif
    }
    protected override void OnResume() { base.OnResume(); AppServices.Playback.SetUiActive(true); ThemeColors.Apply(this); }
    protected override void OnPause() { AppServices.Playback.SetUiActive(false); base.OnPause(); }
    protected override void OnPostResume()
    {
        base.OnPostResume();
        PlaybackWidgets.Refresh(this, PlaybackService.WidgetArtwork);
        PlaybackWidgets.PublishPreviews();
        _ = PlaybackWidgets.RefreshContentAsync(global::Android.App.Application.Context);
        if (widgetDestination is not { } destination) return;
        widgetDestination = null;
        _ = OpenWidgetDestinationAsync(destination);
    }

    private static async Task OpenWidgetDestinationAsync(string destination)
    {
        if (Shell.Current is not { } shell) return;
        try
        {
            await AppServices.InitializeAsync();
            if (destination == PlaybackWidgets.Library) { await shell.GoToAsync("//main/libraryTab/library"); return; }
            Page? page = destination switch
            {
                PlaybackWidgets.Configure => new WidgetsPage(),
                PlaybackWidgets.Login => new LoginPage(),
                _ when destination.StartsWith(PlaybackWidgets.PlaylistRoute, StringComparison.Ordinal) &&
                    long.TryParse(destination.AsSpan(PlaybackWidgets.PlaylistRoute.Length), out var id) && id > 0 => new PlaylistPage(id),
                PlaybackWidgets.Daily => new CatalogPage(CatalogKind.Daily),
                PlaybackWidgets.Discover => new CatalogPage(CatalogKind.Playlists),
                PlaybackWidgets.Liked => new CatalogPage(CatalogKind.Liked),
                PlaybackWidgets.Player when AppServices.Playback.Queue.Current != null && shell.CurrentPage is not PlayerPage => new PlayerPage(),
                _ => null
            };
            if (page != null) await shell.Navigation.PushAsync(page);
        }
        catch (Exception error) { PlaybackDiagnostics.Write("widget.navigation_error", "type=" + error.GetType().Name); }
    }
    public override void OnWindowFocusChanged(bool hasFocus){base.OnWindowFocusChanged(hasFocus);if(hasFocus)ThemeColors.Apply(this);}
    protected override void OnActivityResult(int requestCode,Result resultCode,Android.Content.Intent? data)
    {base.OnActivityResult(requestCode,resultCode,data);if(requestCode==DownloadFolder.RequestCode)DownloadFolder.Complete(resultCode,data);}
    public override void OnConfigurationChanged(Android.Content.Res.Configuration config)
    { base.OnConfigurationChanged(config); ThemeColors.Apply(this); }
}
