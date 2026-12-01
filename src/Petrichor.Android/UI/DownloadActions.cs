using Petrichor.Core;
using Petrichor.Mobile.Services;

namespace Petrichor.Mobile.UI;

public static partial class Actions
{
    internal static async Task<bool> ChooseDownloadLocation(BasePage page)
    {
        var privateStorage = DownloadFolder.SelectedTree == null;
        var choice = await Sheet(page, "下载位置", DownloadFolder.Description,
            [("private", "使用应用存储"), ("choose", "选择系统文件夹")], selected: privateStorage ? "private" : "choose");
        if (choice == "choose") return await DownloadFolder.ChooseAsync();
        if (choice != "private" || privateStorage) return false;
        DownloadFolder.UsePrivate();
        return true;
    }

    internal static async Task LocalTrackMenu(BasePage page, Track track, Func<Task> play, Func<Task> refresh)
    {
        var external = OfflineLibrary.IsExternalDownload(track.LocalFilePath);
        (string Key, string Text)[] options = external
            ? [("play", "立即播放"), ("remove", "删除文件"), ("forget", "仅从已下载列表移除")]
            : [("play", "立即播放"), ("remove", "移除本机文件")];
        var choice = await Sheet(page, track.Name, track.ArtistText, options, AppServices.Offline.Cover(track));
        if (choice == "play") await play();
        if (choice == "forget")
        {
            await AppServices.Offline.DeleteAsync(track, keepExternalFile: true);
            await refresh();
        }
        if (choice == "remove" && await Dialogs.Confirm("删除音频文件？",
            external ? "将删除下载文件夹中的这首歌，并从已下载列表移除。" : "将删除这首歌在应用存储中的音频文件。",
            "删除", destructive: true, icon: "delete"))
        {
            await AppServices.Offline.DeleteAsync(track);
            await refresh();
        }
    }
}
