// SPDX-License-Identifier: MIT
#if KILN_OBSERVATION_FIXTURE
#pragma warning disable KILNX036
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Host.Tests;

// The only implementation that crosses the native boundary. The test library links the actual
// GameFunctionsCore. All exported fixture functions are built exclusively for this test process.
internal sealed unsafe class LibraryNativeFixture : ILibraryObservationDriver, IDisposable
{
    private const string Dll = "kiln_observation_fixture";
    [DllImport(Dll)] private static extern nint fixture_make();
    [DllImport(Dll)] private static extern void fixture_drop(nint site);
    [DllImport(Dll)] private static extern uint fixture_originals(nint site);
    [DllImport(Dll)] private static extern uint fixture_faults(nint site);
    [DllImport(Dll)] private static extern ulong fixture_stage(nint site, ulong owner, int priority, nint context,
        delegate* unmanaged[Cdecl]<nint, uint, int> notify, delegate* unmanaged[Cdecl]<nint, void> destroy,
        delegate* unmanaged[Cdecl]<nint, void> disabled);
    [DllImport(Dll)] private static extern ulong fixture_publish(nint site);
    [DllImport(Dll)] private static extern int fixture_ready(nint site, ulong owner, ulong ticket);
    [DllImport(Dll)] private static extern int fixture_close(nint site, ulong owner, ulong ticket);
    [DllImport(Dll)] private static extern ulong fixture_dispatch(nint site, uint value, nint state,
        delegate* unmanaged[Cdecl]<nint, void> afterCapture);

    internal readonly LibrarySiteCatalogTests.Source Source = new();
    internal readonly LibraryObservationHost Host;
    internal readonly Dictionary<string, LibrarySiteCatalog.Proof> Proofs = new();
    internal Func<LibrarySiteCatalog.Request, LibrarySiteCatalog.Proof?>? Verify;
    internal Action? AtDisable;
    internal bool Installing, FailPublish;
    internal int RefuseAt;
    internal int Registered, Destroyed, Notices, ReverseFaults;
    internal uint Originals => fixture_originals(_site);
    internal uint Faults => fixture_faults(_site);
    private nint _site = fixture_make();

    internal LibraryNativeFixture()
    {
        Source.Override = request =>
        {
            var proof = Verify is null ? Source.Verify(request) : Verify(request);
            if (proof is not null) Proofs[request.Owner] = proof;
            return proof;
        };
        Host = new(new(Source, 1), this);
    }

    private sealed record Context(LibraryNativeFixture Driver, ILibraryObservation Observer);
    private static Context From(nint pointer) => (Context)GCHandle.FromIntPtr(pointer).Target!;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Notify(nint pointer, uint destination)
    {
        var data = From(pointer);
        try { return data.Observer.Notify(destination); }
        catch { Interlocked.Increment(ref data.Driver.ReverseFaults); return 0; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Disabled(nint pointer)
    {
        var data = From(pointer);
        try
        {
            Interlocked.Increment(ref data.Driver.Notices);
            data.Driver.AtDisable?.Invoke();
            data.Observer.Disabled();
        }
        catch { Interlocked.Increment(ref data.Driver.ReverseFaults); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Destroy(nint pointer)
    {
        var data = From(pointer);
        try { data.Observer.Released(); }
        catch { Interlocked.Increment(ref data.Driver.ReverseFaults); }
        finally
        {
            GCHandle.FromIntPtr(pointer).Free();
            Interlocked.Increment(ref data.Driver.Destroyed);
        }
    }

    public ulong Stage(int slot, ulong owner, int priority, ILibraryObservation observer)
    {
        if (slot != 0 || RefuseAt == Registered + 1) return 0;
        var handle = GCHandle.Alloc(new Context(this, observer));
        ulong ticket = 0;
        try
        {
            ticket = fixture_stage(_site, owner, priority, GCHandle.ToIntPtr(handle), &Notify, &Destroy, &Disabled);
            if (ticket != 0) Registered++;
            return ticket;
        }
        finally { if (ticket == 0) handle.Free(); }
    }

    public bool Publish(int slot) => slot == 0 && !FailPublish && fixture_publish(_site) != 0;
    public bool Ready(int slot, ulong owner, ulong ticket) => slot == 0 && !Installing && fixture_ready(_site, owner, ticket) != 0;
    public void Close(int slot, ulong owner, ulong ticket)
    {
        if (slot != 0) throw new ArgumentOutOfRangeException(nameof(slot));
        fixture_close(_site, owner, ticket);
        fixture_publish(_site);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Captured(nint pointer) => ((Action)GCHandle.FromIntPtr(pointer).Target!)();
    internal ulong Dispatch(uint value, Action? hold = null)
    {
        if (hold is null) return fixture_dispatch(_site, value, 0, null);
        var state = GCHandle.Alloc(hold);
        try { return fixture_dispatch(_site, value, GCHandle.ToIntPtr(state), &Captured); }
        finally { state.Free(); }
    }

    public void Dispose()
    {
        if (_site == 0) return;
        fixture_drop(_site);
        _site = 0;
        Assert.Equal(0, ReverseFaults);
        Assert.Equal(Registered, Destroyed);
    }
}
#endif
