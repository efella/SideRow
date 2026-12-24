using System.Runtime.InteropServices;

namespace SideRow.Desktop;

internal static class StorePackage
{
    private const int ErrorInsufficientBuffer = 122;
    private const int AppModelErrorNoPackage = 15700;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetCurrentPackageFullName(ref uint packageFullNameLength, char[]? packageFullName);

    internal static Func<bool>? OverrideDetector { get; set; }

    internal static bool IsPackaged => OverrideDetector?.Invoke() ?? DetectPackaged();

    internal static bool IsPackagedResult(int errorCode) =>
        errorCode is 0 or ErrorInsufficientBuffer;

    internal static bool DetectPackaged()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        try
        {
            uint length = 0;
            var result = GetCurrentPackageFullName(ref length, null);
            return result == AppModelErrorNoPackage ? false : IsPackagedResult(result);
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            return false;
        }
    }
}
