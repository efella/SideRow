using System.Runtime.InteropServices;

namespace WatchTogether.Desktop;

internal static class MacTrash
{
    const string ObjC = "/usr/lib/libobjc.A.dylib";
    [DllImport(ObjC)] static extern IntPtr objc_getClass(string name);
    [DllImport(ObjC)] static extern IntPtr sel_registerName(string name);
    [DllImport(ObjC)] static extern IntPtr objc_autoreleasePoolPush();
    [DllImport(ObjC)] static extern void objc_autoreleasePoolPop(IntPtr pool);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern IntPtr Send(IntPtr obj, IntPtr sel);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern IntPtr String(IntPtr obj, IntPtr sel, string utf8);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern IntPtr Url(IntPtr obj, IntPtr sel, IntPtr path);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern byte Trash(IntPtr obj, IntPtr sel,
        IntPtr url, IntPtr result, out IntPtr error);

    static readonly IntPtr Foundation = NativeLibrary.Load("/System/Library/Frameworks/Foundation.framework/Foundation");

    internal static void Move(string file)
    {
        _ = Foundation;
        var pool = objc_autoreleasePoolPush();
        try
        {
            var path = String(objc_getClass("NSString"), sel_registerName("stringWithUTF8String:"), Path.GetFullPath(file));
            var url = Url(objc_getClass("NSURL"), sel_registerName("fileURLWithPath:"), path);
            var manager = Send(objc_getClass("NSFileManager"), sel_registerName("defaultManager"));
            if (manager == IntPtr.Zero || url == IntPtr.Zero) throw new IOException("Trash is unavailable.");
            if (Trash(manager, sel_registerName("trashItemAtURL:resultingItemURL:error:"), url, IntPtr.Zero, out var error) == 0)
            {
                var description = Send(error, sel_registerName("localizedDescription"));
                throw new IOException(Marshal.PtrToStringUTF8(Send(description, sel_registerName("UTF8String"))) ?? "Could not move to Trash.");
            }
        }
        finally { objc_autoreleasePoolPop(pool); }
    }
}
