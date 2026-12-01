using Google.Android.Material.Dialog;
using Petrichor.Mobile.Services;

namespace Petrichor.Mobile.UI;

public static partial class Actions
{
    private static readonly TimeSpan[] SleepDurations =
        [TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(60), TimeSpan.FromMinutes(90)];

    public static async Task SleepTimerDialog(BasePage page)
    {
        var playback = AppServices.Playback;
        var sleep = playback.Sleep;
        var remaining = sleep.Remaining(DateTimeOffset.Now);
        string[] options = ["关闭", "15 分钟", "30 分钟", "60 分钟", "90 分钟", "听完当前歌曲"];
        var afterTrack = options.Length - 1;
        var current = sleep.WaitingForTrackEnd ? afterTrack :
            sleep.ScheduledDuration is { } duration ? Array.IndexOf(SleepDurations, duration) + 1 : 0;
        if (remaining is { } time && current > 0 && current < afterTrack)
            options[current] += "（剩余 " + (int)Math.Ceiling(time.TotalMinutes) + " 分钟）";

        var selected = await ChooseSleepOption("睡眠定时", options, current);
        if (selected == null) return;

        if (selected == 0)
        {
            if (!sleep.IsActive) return;
            playback.SetSleepTimer(null);
            page.ShowMessage("已关闭睡眠定时。");
            return;
        }

        if (selected == afterTrack)
        {
            if (sleep.WaitingForTrackEnd) return;
            playback.SetSleepTimer(null, finishTrack: true);
            page.ShowMessage("将听完当前歌曲后暂停。");
            return;
        }

        var selectedDuration = SleepDurations[selected.Value - 1];
        var action = await ChooseSleepOption("计时结束时", ["立即暂停", "听完当前歌曲再暂停"],
            sleep.ScheduledDuration == null || sleep.FinishTrack ? 1 : 0);
        if (action == null) return;
        var finishTrack = action == 1;
        if (sleep.ScheduledDuration == selectedDuration && sleep.FinishTrack == finishTrack) return;

        playback.SetSleepTimer(selectedDuration, finishTrack);
        var minutes = (int)selectedDuration.TotalMinutes;
        page.ShowMessage(finishTrack ? $"{minutes} 分钟后，听完当时播放的歌曲再暂停。" : $"将在 {minutes} 分钟后暂停。");
    }

    private static async Task<int?> ChooseSleepOption(string title, string[] options, int selected)
    {
        if (MainActivity.Instance is not { } activity) return null;
        var result = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var builder = new MaterialAlertDialogBuilder(activity);
        builder.SetTitle(title);
        builder.SetSingleChoiceItems(options, selected, (_, args) => selected = args.Which);
        builder.SetPositiveButton("应用", (_, _) => result.TrySetResult(selected));
        builder.SetNegativeButton("取消", (_, _) => result.TrySetResult(null));
        using var dialog = builder.Create();
        dialog.DismissEvent += (_, _) => result.TrySetResult(null);
        dialog.Show();
        return await result.Task;
    }
}
