using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;

namespace WatchTogether.Desktop;

// AppKit coordinates are in points, with the screen origin at the bottom left.
// All calls are made on Avalonia's UI thread, while both windows are alive.
internal static class CocoaOverlay
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    [DllImport(ObjC, EntryPoint = "sel_registerName")] private static extern nint Sel(string name);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint Get(nint target, nint selector);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern void Set(nint target, nint selector, nint value);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern void Order(nint target, nint selector, nint child, nint order);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern Rect ReadRect(nint target, nint selector);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern Rect Convert(nint target, nint selector, Rect rect, nint view);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern Rect ToScreen(nint target, nint selector, Rect rect);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern void SetFrame(nint target, nint selector, Rect rect, byte display);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern Point Mouse(nint target, nint selector);

    private const int Primary = 1 << 7, Auxiliary = 1 << 8, NoFullscreen = 1 << 9;
    private static nint Handle(Window w) => w.TryGetPlatformHandle() is { HandleDescriptor: "NSWindow" } h ? h.Handle : 0;

    internal static void Prepare(Window surface)
    {
        var child = Handle(surface);
        if (child == 0) return;
        var behavior = Get(child, Sel("collectionBehavior"));
        var desired = (behavior & ~(Primary | NoFullscreen)) | Auxiliary;
        if (behavior != desired) Set(child, Sel("setCollectionBehavior:"), desired);
    }

    private static Rect VideoFrame(nint owner, nint view)
    {
        var bounds = ReadRect(view, Sel("bounds"));
        var local = Convert(view, Sel("convertRect:toView:"), bounds, 0);
        return ToScreen(owner, Sel("convertRectToScreen:"), local);
    }

    private static bool Aligned(Rect a, Rect b) =>
        Math.Abs(a.X-b.X) < 1 && Math.Abs(a.Y-b.Y) < 1 &&
        Math.Abs(a.Width-b.Width) < 1 && Math.Abs(a.Height-b.Height) < 1;

    internal static Point? Sync(Window parent, Window surface, nint view, bool reorder)
    {
        var owner = Handle(parent);
        var child = Handle(surface);
        if (child == 0 || owner == 0 || view == 0 || Get(view, Sel("window")) != owner) return null;
        Prepare(surface);
        var current = Get(child, Sel("parentWindow"));
        if (current != owner || reorder)
        {
            if (current != 0) Set(current, Sel("removeChildWindow:"), child);
            Order(owner, Sel("addChildWindow:ordered:"), child, 1); // NSWindowAbove
        }
        // Use the actual NSView, including AppKit's safe-area/titlebar offsets.
        // LibVLCSharp only realigns on managed layout and position events.
        var frame = VideoFrame(owner, view);
        if (frame.Width <= 0 || frame.Height <= 0) return null;
        if (!Aligned(frame, ReadRect(child, Sel("frame"))))
            SetFrame(child, Sel("setFrame:display:"), frame, 1);
        var cursor = Mouse(child, Sel("mouseLocationOutsideOfEventStream"));
        return new Point(cursor.X, frame.Height - cursor.Y);
    }

    internal static bool VisibleAbove(Window parent, Window surface, nint view)
    {
        var owner = Handle(parent);
        var child = Handle(surface);
        return child != 0 && owner != 0 && view != 0 &&
            Get(child, Sel("parentWindow")) == owner &&
            (Get(child, Sel("collectionBehavior")) & Auxiliary) != 0 &&
            Get(child, Sel("isOnActiveSpace")) != 0 &&
            (Get(child, Sel("occlusionState")) & 2) != 0 &&
            Aligned(VideoFrame(owner, view), ReadRect(child, Sel("frame")));
    }
}
