using System.Runtime.InteropServices;

namespace WatchTogether.Desktop;

public partial class MainWindow
{
    // GitHub's Mac VMs have no OpenGL context. Use VLC's memory output after
    // binding the native view, since libvlc_media_player_set_nsobject resets vout.
    // Keep one 32-byte aligned RV32 frame pinned for this test player.
    private const int TestPitch = 640 * 4;
    private readonly byte[] testFrame = GC.AllocateArray<byte>(TestPitch * 360 + 31, pinned: true);

    partial void ConfigureTestVideoOutput()
    {
        var address = (Marshal.UnsafeAddrOfPinnedArrayElement(testFrame, 0) + 31) & ~(nint)31;
        player.SetVideoFormat("RV32", 640, 360, TestPitch);
        player.SetVideoCallbacks((_, planes) =>
        {
            Marshal.WriteIntPtr(planes, address);
            return IntPtr.Zero;
        }, null, null);
    }
}
