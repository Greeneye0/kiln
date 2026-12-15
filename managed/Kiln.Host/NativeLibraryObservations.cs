// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln.Host;

// Private companion of native/core/src/services/library_observations.h.
// A mod can select only a projection accepted by LibraryFunctionMap. The
// underlying installation, owner accounting and lifetime stay in the core.
internal sealed unsafe class NativeLibraryObservations : LibrarySiteCatalog.IResolver, ILibraryObservationDriver
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        internal uint Size, Version, Projection, Reserved;
        internal nint Context;
        internal delegate* unmanaged[Cdecl]<nint, uint> Available;
        internal delegate* unmanaged[Cdecl]<nint, ulong, int, nint,
            delegate* unmanaged[Cdecl]<nint, long, int>, delegate* unmanaged[Cdecl]<nint, void>,
            delegate* unmanaged[Cdecl]<nint, void>, ulong> Stage;
        internal delegate* unmanaged[Cdecl]<nint, ulong, ulong, int> Ready;
        internal delegate* unmanaged[Cdecl]<nint, ulong, ulong, void> Close;
    }

    private readonly Table _table;
    private readonly KilnApi* _api;
    private readonly Table* _identity;
    private readonly uint _site;
    private readonly string _image;
    private readonly Func<bool> _inWorld;
    private volatile bool _withdrawn;

    private NativeLibraryObservations(KilnApi* api, Table* table, uint site, string image, Func<bool> inWorld)
    {
        _table = *table;
        _api = api;
        _identity = table;
        _site = site;
        _image = image;
        _inWorld = inWorld;
    }

    private static Table* Lookup(KilnApi* api)
    {
        ReadOnlySpan<byte> name = "kiln.internal.library.observations"u8;
        fixed (byte* p = name)
            return (Table*)api->Service(new KilnStr { Ptr = p, Len = (nuint)name.Length }, 1);
    }

    internal static LibraryObservationHost? FromHost(KilnApi* api, in KilnBuildInfo build, Func<bool> inWorld)
    {
        if (api == null || api->Size < sizeof(KilnApi) || api->AbiVersion != KilnAbi.Version ||
            api->Service == null || build.Size < sizeof(KilnBuildInfo) || build.Verified != 1 ||
            build.HooksEnabled != 1 || build.Side != KilnAbi.SideServer || api->Side == null ||
            api->Side() != KilnAbi.SideServer) return null;
        string image;
        fixed (byte* sha = build.ExeSha256)
        {
            if (sha[64] != 0) return null;
            image = Encoding.ASCII.GetString(sha, 64);
            if (!image.All(char.IsAsciiHexDigit)) return null;
        }
        var table = Lookup(api);
        if (table == null || table->Size < sizeof(Table) || table->Version != 1 ||
            table->Projection != 1 || table->Reserved != 0 || table->Context == 0 ||
            table->Available == null || table->Stage == null || table->Ready == null || table->Close == null)
            return null;
        var site = table->Available(table->Context);
        if (site is 0 or uint.MaxValue) return null;
        var driver = new NativeLibraryObservations(api, table, site, image, inWorld);
        return new(new LibrarySiteCatalog(driver, 1), driver);
    }

    private bool Current
    {
        get
        {
            if (_withdrawn) return false;
            if (Lookup(_api) != _identity || _table.Available(_table.Context) != _site) _withdrawn = true;
            return !_withdrawn;
        }
    }

    public string Image => Current ? _image : "";
    public long Revision => Current ? 1 : 0;

    public LibrarySiteCatalog.Proof? Resolve(LibrarySiteCatalog.Request request)
    {
        var entry = request.Entry;
        if (!entry.WeatherTimestamp || entry.Capability != LibraryFunctionMap.WeatherCapability ||
            entry.Units != "sampleTimestamp" || !request.Taps.IsEmpty || request.Action is not null ||
            request.Fragment.Length != 64 || !request.Fragment.All(char.IsAsciiHexDigit) || !Current) return null;
        // A single reserved cell in the catalog ID space. It is never a process address.
        var endpoint = new LibrarySiteCatalog.Endpoint(entry.Symbol, entry.Capability, new(_site, 1),
            LibraryFunctionMap.WeatherCatalog);
        return new(request, 1, _image, endpoint, [], Abi: "weather.sampleAt/now/i64");
    }

    private sealed record Callback(NativeLibraryObservations Driver, ILibraryObservation Observer);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Notify(nint handle, long value)
    {
        try
        {
            var callback = (Callback)GCHandle.FromIntPtr(handle).Target!;
            if (!callback.Driver._inWorld()) return 1;
            return callback.Observer.Notify(value);
        }
        catch { return 0; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Disabled(nint handle)
    {
        try { ((Callback)GCHandle.FromIntPtr(handle).Target!).Observer.Disabled(); }
        catch { /* Never propagate through a native notification. */ }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Released(nint handle)
    {
        var cookie = GCHandle.FromIntPtr(handle);
        try { ((Callback)cookie.Target!).Observer.Released(); }
        catch { /* Retirement never invokes an author. */ }
        finally { cookie.Free(); }
    }

    public ulong Stage(int slot, ulong owner, int priority, ILibraryObservation observer)
    {
        if (slot != 0 || owner == 0 || !Current) return 0;
        var cookie = GCHandle.Alloc(new Callback(this, observer));
        ulong ticket = 0;
        try
        {
            ticket = _table.Stage(_table.Context, owner, priority, GCHandle.ToIntPtr(cookie), &Notify, &Disabled, &Released);
            return ticket;
        }
        finally { if (ticket == 0) cookie.Free(); }
    }

    public bool Publish(int slot) => slot == 0 && Current;
    public bool Ready(int slot, ulong owner, ulong ticket) => slot == 0 && owner != 0 && ticket != 0 &&
        Current && _table.Ready(_table.Context, owner, ticket) == 1;

    public void Close(int slot, ulong owner, ulong ticket)
    {
        // The in-core teardown thunk lives for the process, even after loss of qualification.
        if (slot == 0 && owner != 0 && ticket != 0) _table.Close(_table.Context, owner, ticket);
    }
}
