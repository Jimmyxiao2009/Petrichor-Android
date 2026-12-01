using Android.App;
using Android.Content;
using Android.OS;
namespace Petrichor.Mobile.Services;
internal static class PlaybackDiagnostics
{
    private static readonly RollingDiagnosticLog log = new(Path.Combine(FileSystem.AppDataDirectory, "diagnostics"));
    private static readonly int processId = global::Android.OS.Process.MyPid();
    private static bool initialized;
    public static bool Enabled { get; private set; } = Preferences.Get("playbackDiagnostics", true);
    public static bool PowerSaveMode {
        get {
            try { return ((PowerManager)global::Android.App.Application.Context.GetSystemService(Context.PowerService)!).IsPowerSaveMode; }
            catch { return false; }
        }
    }
    public static void Initialize()
    {
        if (initialized) return;
        initialized = true;
        Connectivity.Current.ConnectivityChanged += (_, e) => Write("network", "access=" + e.NetworkAccess + " profiles=" + string.Join(",", e.ConnectionProfiles));
        Write("app.start", Summary());
        var context = global::Android.App.Application.Context;
        using var filter = new IntentFilter();
        filter.AddAction(Intent.ActionScreenOn);
        filter.AddAction(Intent.ActionScreenOff);
        filter.AddAction(PowerManager.ActionDeviceIdleModeChanged);
        filter.AddAction(PowerManager.ActionPowerSaveModeChanged);
        var receiver = new PowerReceiver();
        if (OperatingSystem.IsAndroidVersionAtLeast(33)) context.RegisterReceiver(receiver, filter, ReceiverFlags.NotExported);
        else context.RegisterReceiver(receiver, filter);
        if (OperatingSystem.IsAndroidVersionAtLeast(30)) _ = Task.Run(() => WritePreviousExit(context));
    }
    public static void SetEnabled(bool enabled)
    {
        if (Enabled) Write("logging", "enabled=" + enabled);
        Enabled = enabled; Preferences.Set("playbackDiagnostics", enabled);
        if (enabled) Write("logging", "enabled=true");
    }
    public static void Write(string name, string details = "") { if (Enabled) log.Write(name, $"pid={processId} {details}"); }
    public static string Summary() =>
        "Petrichor " + AppInfo.Current.VersionString + " (" + AppInfo.Current.BuildString + ")" +
        "\nAndroid " + Build.VERSION.Release + " / API " + (int)Build.VERSION.SdkInt +
        "\nDevice " + Build.Manufacturer + " " + Build.Model +
        "\nSystem power saver: " + PowerSaveMode +
        "\nNetwork: " + Connectivity.Current.NetworkAccess + " / " + string.Join(",", Connectivity.Current.ConnectionProfiles);
    public static Task<string> ReadAsync() => log.ReadAsync();
    public static Task ClearAsync() => log.ClearAsync();
    public static async Task<string> ExportAsync()
    {
        var contents = Summary() + "\nExported: " + DateTimeOffset.Now.ToString("O") + "\n\n" + await log.ReadAsync();
        var path = Path.Combine(FileSystem.CacheDirectory, "Petrichor-playback-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".txt");
        await File.WriteAllTextAsync(path, contents); return path;
    }

    private static void WritePreviousExit(Context context)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(30) || !Enabled) return;
        try
        {
            var manager = (ActivityManager?)context.GetSystemService(Context.ActivityService);
            var recent = manager?.GetHistoricalProcessExitReasons(context.PackageName, 0, 1).FirstOrDefault();
            if (recent != null)
                Write("app.previous_exit", $"previousPid={recent.Pid} reason={recent.Reason} status={recent.Status} importance={recent.Importance} exitTimeMs={recent.Timestamp}");
        }
        catch (Java.Lang.RuntimeException error)
        {
            Write("app.previous_exit_unavailable", "type=" + error.GetType().Name);
        }
    }

    private sealed class PowerReceiver : BroadcastReceiver
    {
        public override void OnReceive(Context? context, Intent? intent)
        {
            if (!Enabled || context?.GetSystemService(Context.PowerService) is not PowerManager power) return;
            var change = intent?.Action switch
            {
                Intent.ActionScreenOn => "screen_on",
                Intent.ActionScreenOff => "screen_off",
                PowerManager.ActionDeviceIdleModeChanged => "device_idle",
                PowerManager.ActionPowerSaveModeChanged => "power_saver",
                _ => null
            };
            if (change != null)
                Write("power", $"change={change} interactive={power.IsInteractive} idle={power.IsDeviceIdleMode} saver={power.IsPowerSaveMode}");
        }
    }
}
