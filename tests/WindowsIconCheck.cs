using Avalonia;
using Avalonia.Controls;
using System.Runtime.InteropServices;

namespace WatchTogether.Desktop;

// Windows shell and HWND icon slots must resolve to the actual mark, not a fallback.
internal static class WindowsIconCheck
{
    [DllImport("user32.dll")] static extern nint SendMessageW(nint hwnd, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll")] static extern bool DrawIconEx(nint dc,int x,int y,nint icon,int w,int h,uint step,nint brush,uint flags);
    [DllImport("user32.dll")] static extern bool DestroyIcon(nint icon);
    [DllImport("gdi32.dll")] static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] static extern nint CreateBitmap(int width,int height,uint planes,uint depth,nint data);
    [DllImport("gdi32.dll")] static extern nint SelectObject(nint dc,nint bitmap);
    [DllImport("gdi32.dll")] static extern uint GetPixel(nint dc,int x,int y);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(nint bitmap);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(nint dc);
    [DllImport("shell32.dll",CharSet=CharSet.Unicode)] static extern nint SHGetFileInfoW(string path,uint attributes,nint info,uint size,uint flags);

    internal static void Shell(string file)
    {
        var info=Marshal.AllocHGlobal(696);
        try
        {
            foreach(uint size in new uint[]{0,1})
            {
                if(SHGetFileInfoW(Path.GetFullPath(file),0,info,696,0x100|size)==0) throw new Exception("No shell icon");
                var icon=Marshal.ReadIntPtr(info);
                try { Verify(icon,"Shell "+size); }
                finally { DestroyIcon(icon); }
            }
        }
        finally { Marshal.FreeHGlobal(info); }
    }

    internal static void Check(Window window)
    {
        var hwnd=window.TryGetPlatformHandle()!.Handle;
        foreach(int slot in new[]{0,1})
            Verify(SendMessageW(hwnd,0x7f,slot,0),window.GetType().Name+" "+slot);
    }

    static void Verify(nint icon,string label)
    {
        var dc=CreateCompatibleDC(0);
        var bitmap=CreateBitmap(32,32,1,32,0);
        var old=SelectObject(dc,bitmap);
        try
        {
            if(icon==0 || !DrawIconEx(dc,0,0,icon,32,32,0,0,3)) throw new Exception($"Missing icon for {label}");
            uint amber=GetPixel(dc,12,16), background=GetPixel(dc,12,4);
            if((amber&255)<195 || ((amber>>8)&255)<115 || (amber>>16)>95 || (background&255)>65)
                throw new Exception($"Wrong colors for {label} {amber:X} {background:X}");
            Console.WriteLine($"Verified {label} icon");
        }
        finally {SelectObject(dc,old);DeleteObject(bitmap);DeleteDC(dc);}
    }
}
