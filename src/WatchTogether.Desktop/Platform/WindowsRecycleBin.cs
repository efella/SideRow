using Microsoft.VisualBasic.FileIO;

namespace WatchTogether.Desktop;

internal static class WindowsRecycleBin
{
    internal static void Move(string file)
    {
        var drive = new DriveInfo(Path.GetPathRoot(file)!);
        if (drive.DriveType != DriveType.Fixed) throw new IOException("Keep subtitles on non-local drives.");
        FileSystem.DeleteFile(file, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin, UICancelOption.ThrowException);
    }
}
