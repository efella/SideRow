namespace SideRow.Desktop.Tests;

public class MediaDetailsTests
{
    [Theory]
    [InlineData("eng", "English"), InlineData("tr", "Turkish"), InlineData("ger", "German"), InlineData("deu", "German"), InlineData("fre", "French")]
    [InlineData("und", ""), InlineData("", ""), InlineData(null, "")]
    public void Language_codes_become_names(string? code, string name) => Assert.Equal(name, MediaDetails.Language(code, english: true));

    [Fact]
    public void Other_app_languages_show_a_language_in_its_own_words() => Assert.Equal("Türkçe", MediaDetails.Language("tur", english: false));

    [Theory]
    [InlineData(1920, 1080, "1080p"), InlineData(1920, 800, "1080p"), InlineData(3840, 1600, "4K"), InlineData(1280, 720, "720p"), InlineData(0, 0, "")]
    public void Letterboxed_films_keep_their_size_name(int width, int height, string name) => Assert.Equal(name, MediaDetails.Resolution(width, height));

    [Fact]
    public void Picture_subtitles_and_empty_parts()
    {
        Assert.True(MediaDetails.Bitmap("BDPG"));
        Assert.False(MediaDetails.Bitmap("SUBT"));
        Assert.Equal("a · b", MediaDetails.Join("a", "", "b"));
        Assert.Equal("0123 4567 89", MediaDetails.Fingerprint("0123456789"));
    }

    [Theory]
    [InlineData(-20, 7), InlineData(0, 100), InlineData(20, 193), InlineData(99, 193)]
    public void Slider_handles_stay_inside_the_slider(double value, double middle) =>
        Assert.Equal(middle, LevelSlider.Along(value, -20, 20, 200));
}
