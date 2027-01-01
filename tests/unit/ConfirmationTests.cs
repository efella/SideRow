using System.Text.RegularExpressions;

namespace SideRow.Desktop.Tests;

/// <summary>Nothing that started outside SideRow reaches the network before a click.</summary>
public class ConfirmationTests
{
    private static ConfirmRequest Request(string key, Action accept, Action? decline = null) => new(key, () => new("?", "", "Yes"), accept, decline);

    [Fact]
    public void A_newer_question_takes_the_place_of_the_open_one()
    {
        var ran = new List<string>();
        var questions = new Confirmations();
        var first = Request("site:a", () => ran.Add("first"), () => ran.Add("first declined"));
        var second = Request("site:b", () => ran.Add("second"));
        questions.Ask(first);
        questions.Ask(second);
        Assert.Same(second, questions.Current);

        // A click that arrives late for the first question answers nothing.
        questions.Answer(first, true);
        Assert.Empty(ran);
        questions.Answer(second, true);
        questions.Answer(second, true);
        Assert.Equal(["second"], ran);
        Assert.Null(questions.Current);
    }

    [Fact]
    public void Only_a_different_question_makes_the_button_wait_again()
    {
        var different = new List<bool>();
        var questions = new Confirmations();
        questions.Changed += different.Add;
        questions.Ask(Request("site:a", () => { }));
        questions.Ask(Request("site:a", () => { }));
        questions.Ask(Request("site:b", () => { }));
        Assert.Equal([true, false, true], different);
    }

    [Fact]
    public void A_question_that_no_longer_applies_goes_away_without_an_answer()
    {
        var ran = 0;
        var questions = new Confirmations();
        questions.Ask(Request("site:a", () => ran++, () => ran++));
        questions.Withdraw("discord:");
        Assert.NotNull(questions.Current);
        questions.Withdraw("site:");
        Assert.Null(questions.Current);
        Assert.Equal(0, ran);
    }

    /// <summary>A new call of one of these has to go through the question too. Then change the number in the test.</summary>
    internal static void OnlyCalledFrom(string calls, int count, string[] files)
    {
        var pattern = string.Join('|', calls.Split('|').Select(Regex.Escape));
        var found = Directory.EnumerateFiles(AppSource.Folder, "*.cs").Select(file => (Name: Path.GetFileName(file), Count: Regex.Count(File.ReadAllText(file), pattern)))
            .Where(file => file.Count > 0).ToArray();
        Assert.Equal(files, found.Select(file => file.Name).Order(StringComparer.Ordinal));
        Assert.Equal(count, found.Sum(file => file.Count));
    }
}
