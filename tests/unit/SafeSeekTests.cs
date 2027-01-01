namespace SideRow.Desktop.Tests;

public class SafeSeekTests
{
    private const long Size = 1000, Duration = 1_000_000; // One byte is one second, and the margin is 10 of them.

    private static SafeSeek.Have Has(params long[][] ranges) => new(Size, ranges);

    private static (double, double)[] Everyone(params SafeSeek.Have[] people) => SafeSeek.Everyone(people, Duration)
        .Select(r => (Math.Round(r.Start, 6), Math.Round(r.End, 6))).ToArray();

    [Fact]
    public void Only_what_everyone_has_counts()
    {
        Assert.Equal([(0, 0.49)], Everyone(Has([0, 500])));
        Assert.Equal([(0, 0.29), (0.61, 0.69)], Everyone(Has([0, 300], [600, 1000]), Has([0, 700])));
        Assert.Empty(Everyone(Has([0, 300]), Has([400, 1000])));
        Assert.Equal([(0, 1)], Everyone(Has([0, 1000])));
    }

    [Fact]
    public void Places_near_the_edge_of_a_part_are_left_out()
    {
        Assert.Equal([(0, 0.09), (0.21, 0.29), (0.91, 1)], Everyone(Has([0, 100], [200, 300], [900, 1000])));
        Assert.Empty(Everyone(Has([200, 215])));
        Assert.Empty(SafeSeek.Everyone([Has([0, 500])], 0));
    }

    [Fact]
    public void Someone_who_has_nothing_yet_leaves_no_place_to_go() => Assert.Empty(Everyone(Has(), Has([0, 1000])));

    [Fact]
    public void Ranges_that_make_no_sense_are_refused()
    {
        Assert.True(Has([0, 500], [600, 1000]).IsValid);
        Assert.True(Has().IsValid);
        long[][][] wrong = [[[500, 400]], [[0, 1001]], [[-1, 5]], [[0, 500], [400, 600]], [[0]], [null!], [[0, 0]]];
        Assert.All(wrong, ranges => Assert.False(Has(ranges).IsValid));
        Assert.False(new SafeSeek.Have(0, []).IsValid);
    }
}
