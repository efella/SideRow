using Avalonia.Input;
using Avalonia.Threading;

namespace SideRow.Desktop;

public partial class MainWindow
{
    private void SetupDisplayName()
    {
        RoomNameBox.Text = DisplayNames.Clean(prefs.DisplayName);
        RoomNameBox.LostFocus += (_, _) => CommitRoomName();
        RoomNameBox.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            CommitRoomName();
        };
    }

    private void CommitRoomName() => SetDisplayName(RoomNameBox.Text);

    /// <summary>Saves the name and, in a room, shows it to everyone right away.</summary>
    private void SetDisplayName(string? text)
    {
        var name = DisplayNames.Clean(text);
        RoomNameBox.Text = name;
        if (name == prefs.DisplayName) return;
        SaveSettings(prefs with { DisplayName = name });
        AnnounceDisplayName();
    }

    private void AnnounceDisplayName()
    {
        if (peer == null) return;
        var name = prefs.DisplayName;
        var room = peer;
        room.Send(DisplayNames.Announcement(name));
        if (host || epoch == "") return;
        // SideRow 1.0 ignores a new name and keeps the one from joining.
        DispatcherTimer.RunOnce(() =>
        {
            if (!closed && peer == room && epoch != "" && prefs.DisplayName == name &&
                members.FirstOrDefault(member => member.PeerId == selfId) is { } self && self.Name != name)
                Notice(T("room.nameNextTime"));
        }, TimeSpan.FromSeconds(4));
    }
}
