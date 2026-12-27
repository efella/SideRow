using System.ComponentModel;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace SideRow.Desktop;

/// <summary>.NET and the operating system report common problems in their own words. This says them in the app's language.</summary>
internal static class ErrorText
{
    internal static string Describe(Exception error) => error switch
    {
        // An answer with an error status is not a problem with the user's connection.
        HttpRequestException { StatusCode: not null } => T("tools.errorRelease"),
        HttpRequestException or HttpIOException or SocketException or IOException { InnerException: SocketException } or TaskCanceledException
            => T("errors.checkConnection"),
        UnauthorizedAccessException => T("errors.noAccess"),
        IOException when DiskFull(error.HResult) => T("errors.diskFull"),
        Win32Exception => T("tools.errorRun"),
        _ => error.Message
    };

    /// <summary>While SideRow downloads a program, anything unexpected in the answer means the release cannot be used.</summary>
    internal static string DescribeDownload(Exception error) => error switch
    {
        ToolException or UpdateChecksumException => error.Message,
        InvalidDataException or InvalidOperationException or KeyNotFoundException or JsonException => T("tools.errorRelease"),
        _ => Describe(error)
    };

    private static bool DiskFull(int code) => RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
        ? code is unchecked((int)0x80070070) or unchecked((int)0x80070027)
        : code == 28;
}
