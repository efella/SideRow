using System.Text.Json;

namespace SideRow.Desktop.Tests;

public class RoomPanelTests
{
    [Theory]
    [InlineData("  Derya  ", "Derya")]
    [InlineData("Ay\u202Eşe\n", "Ayşe")]
    [InlineData("", "host-pc")]
    [InlineData("   ", "host-pc")]
    [InlineData(null, "host-pc")]
    public void A_name_is_cleaned_and_never_empty(string? typed, string shown) => Assert.Equal(shown, DisplayNames.Clean(typed, "host-pc"));

    [Fact]
    public void A_long_name_is_cut_and_a_badge_keeps_whole_characters()
    {
        Assert.InRange(DisplayNames.Clean(new string('a', 200)).Length, 1, 32);
        Assert.Equal("Ş", DisplayNames.Initial("ş ahin"));
        Assert.Equal("👩‍🚀", DisplayNames.Initial("👩‍🚀 Ada"));
        Assert.Equal("?", DisplayNames.Initial(""));
    }

    [Fact]
    public void The_first_name_is_the_system_user_and_an_edited_one_is_kept()
    {
        var folder = Directory.CreateTempSubdirectory("siderow-name-");
        try
        {
            var file = Path.Combine(folder.FullName, "settings.json");
            var first = PreferencesStore.Load(file).Preferences;
            Assert.Equal(new AppPreferences().DisplayName, first.DisplayName);
            PreferencesStore.SaveAtomic(file, first with { DisplayName = DisplayNames.Clean(" Derya ") });
            Assert.Equal("Derya", PreferencesStore.Load(file).Preferences.DisplayName);
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void A_new_name_goes_to_the_room_engine() =>
        Assert.Equal("""{"op":"name","name":"Derya"}""", JsonSerializer.Serialize(DisplayNames.Announcement("Derya")));

    private static TransferSection.Room Idle(int others, int matched, bool exact = true) => new("idle", true, false, others, matched, exact);

    [Fact]
    public void Transfer_is_one_line_when_everyone_has_the_file()
    {
        foreach (var guests in new[] { 1, 3 })
        {
            var summary = TransferSection.Describe(Idle(guests, guests));
            Assert.Equal(TransferSection.Summary.EveryoneHasIt, summary);
            Assert.False(TransferSection.Expanded(summary, null));
            Assert.True(TransferSection.Expanded(summary, true)); // Send anyway.
        }
        Assert.Equal(TransferSection.Summary.EveryoneCanPlay, TransferSection.Describe(Idle(2, 2, exact: false)));
    }

    [Fact]
    public void Transfer_opens_when_someone_needs_the_file()
    {
        var summary = TransferSection.Describe(Idle(3, 2));
        Assert.Equal(TransferSection.Summary.SomeoneNeedsIt, summary);
        Assert.True(TransferSection.Expanded(summary, null));
        Assert.False(TransferSection.Expanded(summary, false));
        Assert.Equal(TransferSection.Summary.HostSends, TransferSection.Describe(Idle(1, 0) with { CanSend = false }));
    }

    [Theory]
    [InlineData("offered"), InlineData("incoming"), InlineData("preparing"), InlineData("moving"), InlineData("paused"), InlineData("waiting"), InlineData("checking"), InlineData("queued")]
    public void A_running_transfer_cannot_be_folded_away(string state)
    {
        var summary = TransferSection.Describe(Idle(1, 1) with { State = state });
        Assert.Equal(TransferSection.Summary.InProgress, summary);
        Assert.True(TransferSection.Expanded(summary, false));
    }

    [Fact]
    public void Transfer_says_why_there_is_nothing_to_send()
    {
        Assert.Equal(TransferSection.Summary.WaitingForGuests, TransferSection.Describe(Idle(0, 0)));
        Assert.Equal(TransferSection.Summary.NoVideo, TransferSection.Describe(Idle(1, 0) with { VideoOpen = false }));
        Assert.Equal(TransferSection.Summary.Checking, TransferSection.Describe(Idle(1, 0) with { Checking = true }));
        Assert.Equal(TransferSection.Summary.PlaybackOnly, TransferSection.Describe(Idle(1, 0) with { PlaybackOnly = true }));
        Assert.Equal(TransferSection.Summary.Link, TransferSection.Describe(Idle(1, 0) with { Link = true }));
        foreach (var summary in Enum.GetValues<TransferSection.Summary>())
            if (TransferSection.TextKey(summary) is { Length: > 0 } key) Assert.NotEqual(key, T(key));
    }

    [Fact]
    public void Any_open_video_has_a_way_back_to_the_library()
    {
        Assert.True(LibraryReturn.ButtonVisible(loaded: true, miniPlayer: false));
        Assert.False(LibraryReturn.ButtonVisible(loaded: false, miniPlayer: false));
        Assert.False(LibraryReturn.ButtonVisible(loaded: true, miniPlayer: true));
    }

    [Fact]
    public void Going_back_asks_first_in_a_room()
    {
        Assert.Equal(LibraryReturn.Step.CloseVideo, LibraryReturn.Next(loaded: true, connected: false));
        Assert.Equal(LibraryReturn.Step.Ask, LibraryReturn.Next(loaded: true, connected: true));
        Assert.Equal(LibraryReturn.Step.Nothing, LibraryReturn.Next(loaded: false, connected: true));
    }
}
