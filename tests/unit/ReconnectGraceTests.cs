namespace SideRow.Desktop.Tests;

public class ReconnectGraceTests
{
    private readonly ReconnectGrace grace = new();

    [Fact]
    public void Normal_pauses_between_messages_are_not_a_gap()
    {
        for (long now = 1000; now < 60_000; now += 100)
        {
            grace.Check(now, lastHeard: now - now % 1000);
            Assert.False(grace.Waiting);
        }
    }

    [Fact]
    public void A_drop_that_heals_within_five_seconds_never_expires()
    {
        grace.Drop(lastHeard: 1000);
        Assert.True(grace.Waiting);
        Assert.False(grace.Expire(1000 + ReconnectGrace.LimitMs - 1));
        grace.Recover();
        Assert.False(grace.Waiting);
        Assert.False(grace.Expire(60_000));
    }

    [Fact]
    public void A_longer_drop_expires_exactly_once()
    {
        grace.Drop(lastHeard: 1000);
        Assert.True(grace.Expire(1000 + ReconnectGrace.LimitMs));
        Assert.False(grace.Waiting);
        Assert.False(grace.Expire(60_000));
    }

    [Fact]
    public void The_five_seconds_count_from_the_last_message_not_from_the_moment_the_connection_closed()
    {
        grace.Check(now: 3000, lastHeard: 1000);
        Assert.True(grace.Waiting);
        grace.Drop(lastHeard: 4000);
        Assert.False(grace.Expire(5999));
        Assert.True(grace.Expire(6000));
    }

    [Fact]
    public void A_second_drop_gets_its_own_five_seconds()
    {
        grace.Drop(1000);
        Assert.True(grace.Expire(6000));
        grace.Recover();
        grace.Drop(20_000);
        Assert.False(grace.Expire(24_999));
        Assert.True(grace.Expire(25_000));
    }

    [Theory]
    [InlineData(true, 1.0, true, 1.0, false, false, true)]
    [InlineData(false, 1.0, false, 1.0, false, false, true)]
    [InlineData(false, 1.0, true, 1.0, false, false, false)] // the host paused meanwhile
    [InlineData(true, 1.5, true, 1.0, false, false, false)] // or changed the speed
    [InlineData(true, 1.0, true, 1.0, true, false, false)] // or is buffering
    [InlineData(true, 1.0, true, 1.0, false, true, false)] // or this player is in the middle of something
    public void Only_an_unchanged_room_continues_without_a_pause(bool playing, double rate, bool running, double ownRate,
        bool holding, bool busy, bool expected) =>
        Assert.Equal(expected, ReconnectGrace.AlreadyInStep(
            new Frame("state", Playing: playing, Rate: rate, Holding: holding), running, ownRate, busy));
}
