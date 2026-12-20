namespace WatchTogether.Desktop;

public partial class MainWindow
{
    private static void CheckAss()
    {
        const string ass = "[Script Info]\r\nPlayResY: 720\r\n"
            + "[V4+ Styles]\r\nFormat: Fontname, Fontsize, Name\r\nStyle: Arial, 25 ,Default\r\n"
            + "[Events]\nFormat: Layer, Text\n"
            + "Dialogue: 0,{\\fs25\\fscx90\\fs+2\\fs-2\\t(0,100,\\fs27.5)}First, second \\fs50\n"
            + "Comment: 0,{\\fs70}Untouched";
        var expected = ass.Replace("Arial, 25 ", "Arial, 12.5 ", StringComparison.Ordinal)
            .Replace("\\fs25\\fscx", "\\fs12.5\\fscx", StringComparison.Ordinal)
            .Replace("\\fs27.5)", "\\fs13.75)", StringComparison.Ordinal);
        if (AssScaler.Scale(ass, 50) != expected || AssScaler.Scale(ass, 100) != ass)
            throw new InvalidOperationException("ASS subtitle scaling did not preserve styles and text outside absolute font sizes.");

        const string ssa = "[V4 Styles]\rStyle: Default,Arial,24,16777215\r"
            + "[Events]\rDialogue: Marked=0,0:00:00.00,0:00:04.00,Default,,0,0,0,,{\\fs18}Cue\r";
        if (AssScaler.Scale(ssa, 150) != ssa.Replace("Arial,24", "Arial,36", StringComparison.Ordinal)
            .Replace("\\fs18", "\\fs27", StringComparison.Ordinal))
            throw new InvalidOperationException("SSA subtitle scaling did not support the default style and dialogue formats.");
    }
}
