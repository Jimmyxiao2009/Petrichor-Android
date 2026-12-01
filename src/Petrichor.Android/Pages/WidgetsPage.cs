using Petrichor.Mobile.UI;
using Petrichor.Mobile.Services;

namespace Petrichor.Mobile.Pages;

internal sealed class WidgetsPage : BasePage
{
    public WidgetsPage() : base("桌面小组件") => Build();

    protected override bool RefreshOnAppear => true;
    protected override Task LoadAsync() { Build(); return Task.CompletedTask; }

    private void Build()
    {
        var context = global::Android.App.Application.Context;
        var stack = Stack();
        var instructions = Ui.Text(PlaybackWidgets.PinSupported(context)
            ? "选择小组件并确认添加。添加后长按组件，拖动边框调整大小。"
            : "当前桌面需要手动添加。长按桌面空白处，打开小组件列表，找到 Petrichor。",
            TypeRole.BodyMedium, "OnSurfaceVariant");
        instructions.Margin = new Thickness(0, 0, 0, 12);
        stack.Add(instructions);
        var backgrounds = new Switch { IsToggled = PlaybackWidgets.CoverBackgroundEnabled, VerticalOptions = LayoutOptions.Center };
        SemanticProperties.SetDescription(backgrounds, "桌面小组件封面背景");
        backgrounds.Toggled += (_, e) => PlaybackWidgets.SetCoverBackground(e.Value);
        stack.Add(DesignControls.Group(
            DesignControls.SettingItem("封面背景", "播放器、歌单和推荐组件显示带蒙版的封面", backgrounds, "palette",
                () => { backgrounds.IsToggled = !backgrounds.IsToggled; return Task.CompletedTask; }),
            DesignControls.SettingItem("快捷播放歌单", PlaybackWidgets.GetPreset()?.Name ?? "为「我的歌单」选择要播放的歌单",
                null, "playlist", () => Run(ChoosePreset))));

        var rows = PlaybackWidgets.PinChoices.Select(choice =>
            DesignControls.SettingItem(context.GetString(choice.Label), context.GetString(choice.Description),
                null, choice.Icon, () => Run(async () =>
                {
                    if (!PlaybackWidgets.RequestPin(context, choice.Provider))
                        await Dialogs.Alert("添加到桌面", "请长按桌面空白处，打开小组件列表，在 Petrichor 下选择这款组件。");
                }))).ToArray();
        stack.Add(DesignControls.Group(rows));
        Body.Content = Scroll(stack);
    }

    private async Task ChoosePreset()
    {
        if (!await Actions.RequireAccount(this)) return;
        var account = AppServices.Api.CurrentUser?.Id;
        var playlists = (await AppServices.Api.GetMyPlaylistsAsync(100, 0, Token)).Where(playlist => playlist.Id > 0).ToArray();
        if (playlists.Length == 0) { ShowMessage("还没有可选的歌单。"); return; }

        var selected = await Actions.Sheet(this, "选择快捷播放歌单", "点按桌面组件即可播放",
            playlists.Select(playlist => (playlist.Id.ToString(), playlist.Name)), selected: PlaybackWidgets.GetPreset()?.Id.ToString());
        if (selected == null || AppServices.Api.CurrentUser?.Id != account) return;
        if (playlists.FirstOrDefault(playlist => playlist.Id.ToString() == selected) is not { } preset) return;
        PlaybackWidgets.SetPreset(preset);
        Build();
        ShowMessage($"已设置「{preset.Name}」。");
    }
}
