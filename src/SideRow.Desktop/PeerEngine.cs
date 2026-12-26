using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SideRow.Desktop;

/// <summary>
/// The Rust room engine (native/peer-core), loaded into this process. Its rules are in ffi.rs:
/// events arrive on an engine thread, their bytes are only valid during the call, and none arrive
/// after destroy returns.
/// </summary>
internal sealed unsafe partial class PeerEngine : SafeHandleZeroOrMinusOneIsInvalid
{
    private const string Library = "siderow_peer";
    private const uint Abi = 1;
    /// <summary>Long enough to tell the other side goodbye, short enough to close a window.</summary>
    private const uint CloseWaitMs = 1500;

    [LibraryImport(Library)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial uint siderow_peer_abi_version();

    [LibraryImport(Library)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial nint siderow_peer_create(delegate* unmanaged[Cdecl]<nint, byte*, nuint, void> callback, nint context);

    [LibraryImport(Library)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static partial bool siderow_peer_send(PeerEngine peer, byte* data, nuint length);

    [LibraryImport(Library)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial void siderow_peer_destroy(nint peer, uint waitMs);

    private GCHandle context;

    /// <param name="receive">Gets each event as UTF-8 JSON, on an engine thread. The bytes are gone
    /// once it returns, and it must return quickly because the engine waits for it.</param>
    public PeerEngine(ReadOnlySpanAction receive) : base(ownsHandle: true)
    {
        var version = siderow_peer_abi_version();
        if (version != Abi) throw new BadImageFormatException($"Room library version {version}, expected {Abi}.");
        context = GCHandle.Alloc(receive);
        SetHandle(siderow_peer_create(&OnEvent, GCHandle.ToIntPtr(context)));
        if (!IsInvalid) return;
        context.Free();
        throw new IOException("The room engine could not start.");
    }

    public delegate void ReadOnlySpanAction(ReadOnlySpan<byte> json);

    public bool Send(byte[] json)
    {
        fixed (byte* data = json) return siderow_peer_send(this, data, (nuint)json.Length);
    }

    protected override bool ReleaseHandle()
    {
        siderow_peer_destroy(handle, CloseWaitMs);
        // Destroy has waited for a running callback, so nothing refers to the context any more.
        context.Free();
        return true;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnEvent(nint context, byte* data, nuint length)
    {
        // An exception must never unwind into Rust: that would end the process.
        try { ((ReadOnlySpanAction)GCHandle.FromIntPtr(context).Target!)(new ReadOnlySpan<byte>(data, checked((int)length))); }
        catch (Exception) { }
    }
}
