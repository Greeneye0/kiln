// SPDX-License-Identifier: MIT
#if KILN_OBSERVATION_FIXTURE
#pragma warning disable KILNX036
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Host.Tests;

internal sealed unsafe class LibraryActionBridge : IDisposable
{
    internal enum Code : uint { Ok, Unsupported, Invalid, Closed, Denied, WrongThread, Recursive, Interrupted, Cancelled, Unwind = 100 }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Packet
    {
        internal uint Size, Version;
        internal ulong Original;
        internal uint Item, Amount, Flags, Value, Cancel, Reserved;
    }
    internal delegate void Visit(ref Packet data);
    [StructLayout(LayoutKind.Sequential)]
    private struct Callbacks
    {
        internal uint Size, Version;
        internal nint Context;
        internal delegate* unmanaged[Cdecl]<nint, int> Enter;
        internal delegate* unmanaged[Cdecl]<nint, void> Exit, Release, Disabled;
        internal delegate* unmanaged[Cdecl]<nint, Packet*, int> Invoke;
    }
    private const string Dll = "kiln_observation_fixture";
    [DllImport(Dll)] private static extern nint action_fixture_make(uint modes);
    [DllImport(Dll)] private static extern void action_fixture_drop(nint site);
    [DllImport(Dll)] private static extern uint action_fixture_faults(nint site);
    [DllImport(Dll)] private static extern uint action_fixture_originals(nint site);
    [DllImport(Dll)] private static extern ulong action_fixture_publish(nint site);
    [DllImport(Dll)] private static extern int action_fixture_close(nint site, ulong owner, ulong ticket);
    [DllImport(Dll)] private static extern int action_fixture_ready(nint site, ulong owner, ulong ticket);
    [DllImport(Dll)] private static extern ulong action_fixture_stage(nint site, ulong owner, uint mode, int priority,
        Callbacks* callbacks, Callbacks* cleanup);
    [DllImport(Dll)] private static extern Code action_fixture_run(nint site, ulong owner, ulong ticket, uint operation,
        uint item, uint amount, out uint value);

    internal sealed record Link(LibraryRuntime.ActionLease Lease, ulong Ticket);
    private sealed record State(LibraryActionBridge Driver, LibraryRuntime.ActionLease Lease, Visit Handler);
    private readonly List<LibraryRuntime.ActionLease> _rights = [];
    private nint _site;
    internal uint Faults => action_fixture_faults(_site);
    internal uint Originals => action_fixture_originals(_site);
    internal int Live, Notices;
    internal LibraryActionBridge()
    {
        Assert.Equal(40, sizeof(Packet));
        Assert.Equal(56, sizeof(Callbacks));
        _site = action_fixture_make((uint)LibraryActionShape.All);
        Assert.NotEqual(0, _site);
    }
    private static State From(nint c) => (State)GCHandle.FromIntPtr(c).Target!;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Enter(nint c) => From(c).Lease.Enter() ? 1 : 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Exit(nint c) => From(c).Lease.Exit();
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Release(nint c) => Free(c);
    private static void Free(nint c)
    {
        var state = From(c);
        state.Lease.Released();
        Interlocked.Decrement(ref state.Driver.Live);
        GCHandle.FromIntPtr(c).Free();
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Disabled(nint c)
    {
        var state = From(c);
        state.Lease.Disabled();
        Interlocked.Increment(ref state.Driver.Notices);
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Invoke(nint c, Packet* packet)
    {
        if (packet == null || packet->Size != sizeof(Packet) || packet->Version != 1) return 0;
        var state = From(c);
        var copy = *packet;
        if (!state.Lease.Visit(() => state.Handler(ref copy))) return 0;
        *packet = copy;
        return 1;
    }

    private Callbacks Capture(LibraryRuntime.ActionLease lease, Visit handler)
    {
        Assert.True(lease.AcquireContext());
        ++Live;
        return new()
        {
            Size = (uint)sizeof(Callbacks), Version = 1,
            Context = GCHandle.ToIntPtr(GCHandle.Alloc(new State(this, lease, handler))),
            Enter = &Enter, Exit = &Exit, Release = &Release, Disabled = &Disabled, Invoke = &Invoke,
        };
    }
    internal Link Stage(LibraryRuntime.ActionOffer offer, LibraryActionMode mode, int priority = 0,
        Visit? handler = null, Visit? cleanup = null, bool shortTable = false)
    {
        ulong ticket = 0;
        var owner = offer.User.Mod.Owner;
        void Close()
        {
            if (ticket == 0 || _site == 0) return;
            action_fixture_close(_site, owner, ticket);
            action_fixture_publish(_site);
        }
        var runtime = offer.User.Runtime;
        var lease = runtime.BindAction(offer, mode, Close) ?? throw new InvalidOperationException("denied");
        _rights.Add(lease);
        Callbacks main = default, paired = default;
        try
        {
            main = Capture(lease, handler ?? NoCallback);
            if (shortTable) main.Size--;
            if (cleanup != null)
            {
                var other = runtime.BindAction(offer, LibraryActionMode.After, Close) ?? throw new InvalidOperationException("denied pair");
                _rights.Add(other);
                paired = Capture(other, cleanup);
            }
            ticket = action_fixture_stage(_site, owner, (uint)mode, priority, &main, cleanup == null ? null : &paired);
            return new(lease, ticket);
        }
        finally
        {
            if (ticket == 0)
            {
                if (main.Context != 0) Free(main.Context);
                if (paired.Context != 0) Free(paired.Context);
            }
        }
    }
    private static void NoCallback(ref Packet frame) => throw new InvalidOperationException();
    internal void Publish() => Assert.NotEqual(0ul, action_fixture_publish(_site));
    internal bool Ready(Link link) => action_fixture_ready(_site, link.Lease.Owner, link.Ticket) != 0;
    internal (Code, uint) Run(Link link, uint operation = 0, ulong original = 0)
    {
        var status = action_fixture_run(_site, link.Lease.Owner, operation == 1 ? original : link.Ticket, operation, 12, 7, out var result);
        return (status, result);
    }
    public void Dispose()
    {
        foreach (var lease in _rights) lease.Dispose();
        action_fixture_drop(_site);
        _site = 0;
        Assert.Equal(0, Live);
    }
}
#endif
