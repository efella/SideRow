using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using System.Runtime.InteropServices;

namespace WatchTogether.Desktop;

internal static class WindowsFocus
{
    [DllImport("user32.dll")] static extern IntPtr GetFocus();
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern IntPtr SetFocus(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool IsChild(IntPtr parent, IntPtr child);
    [DllImport("user32.dll")] internal static extern bool GetCursorPos(out System.Drawing.Point point);

    internal static bool Editing(object? control) => control is Visual v &&
        v.GetSelfAndVisualAncestors().Any(x => x is TextBox { IsReadOnly:false } or NumericUpDown or AutoCompleteBox or ComboBox { IsDropDownOpen:true });

    internal static bool CanRestore(Window window, Window? overlay, bool menu) =>
        window.IsActive && window.IsEffectivelyEnabled && !menu &&
        !window.OwnedWindows.Any(w => w != overlay && w.IsVisible) &&
        !Editing(window.FocusManager?.GetFocusedElement()) &&
        !window.GetVisualDescendants().OfType<ComboBox>().Any(c=>c.IsDropDownOpen);

    internal static void Restore(Window owner, Window? overlay, Control target, IntPtr video, bool menu, bool nativeOnly=false)
    {
        if (!OperatingSystem.IsWindows() || !owner.IsActive || video==IntPtr.Zero) return;
        var current=GetFocus();
        bool native=current==video || IsChild(video,current);
        if(nativeOnly && !native) return;
        var hwnd=owner.TryGetPlatformHandle()?.Handle??IntPtr.Zero;
        if(hwnd==IntPtr.Zero || GetForegroundWindow()!=hwnd || !CanRestore(owner,overlay,menu)) return;
        if(native) SetFocus(hwnd);
        target.Focus();
    }
}
