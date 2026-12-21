// SPDX-License-Identifier: MIT
// NetEntityHolds' public calls over a fake kiln.net.holds (kiln_net_holds.h), as a mod calls them: HoldOf reads back the
// calling mod's own Hold as kiln.net was told it, and a late call of a mod that already unloaded (its own thread, a timer or
// an await that resumes after the unload) neither holds, lets go nor reads one. The book keeps holds by the mod's id, so the same mod loaded
// again owns its own.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Network.Tests;

[Collection(nameof(SteamGuardRelayTests))]  // Backend.Current, Lifecycle and NetHolds' table: never at once with the others
public sealed unsafe class EntityHoldsApiTests : IDisposable
{
    private static readonly EntityId Chest = new(700), Altar = new(600), Ann = new(2), Bo = new(3);
    private static readonly Dictionary<uint, uint[]> Held = new();  // what kiln.net.holds holds: entity -> its players
    private static readonly nint Table = MakeTable();

    private readonly IKilnBackend _previous = Backend.Current;
    private readonly ServerPhase _phase = Lifecycle.Phase;
    private readonly ModContext? _outer = ModContext.CurrentMod;
    private readonly SteamMessagesTests.FakeBackend _backend = new();
    private readonly ModContext _mod;

    public EntityHoldsApiTests()
    {
        Held.Clear();
        ResetNetHolds();
        _backend.Tables[NetHolds.Service] = Table;
        Backend.Current = _backend;
        Capabilities.Reset();
        Lifecycle.Phase = ServerPhase.Running;
        _mod = NewLoad(6161);
        ModContext.CurrentMod = _mod;
    }

    public void Dispose()
    {
        _mod.Retire();
        ModContext.CurrentMod = _outer;
        Lifecycle.Phase = _phase;
        Backend.Current = _previous;
        ResetNetHolds();
        Capabilities.Reset();
    }

    private static ModContext NewLoad(ulong owner) =>
        HostAccess.CreateContext(new ModInfo("holds-test", "holds-test", "1.0.0", Path.GetTempPath()), owner, Path.GetTempPath());

    // NetHolds keeps its table and book for the process: each test starts without them, and leaves none behind
    private static void ResetNetHolds()
    {
        var table = typeof(NetHolds).GetField("_t", BindingFlags.NonPublic | BindingFlags.Static)!;
        table.SetValue(null, Pointer.Box(null, table.FieldType));
        typeof(NetHolds).GetField("_book", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, null);
    }

    [Fact]
    public void HoldOf_reads_back_this_mods_hold_as_kiln_net_was_told_it()
    {
        Assert.True(NetEntityHolds.Available);
        Assert.Null(NetEntityHolds.HoldOf(Chest));                       // nothing held yet
        Assert.True(NetEntityHolds.Hold(Chest, [Bo, Ann, Bo]).Ok);
        Assert.Equal(new[] { Ann, Bo }, NetEntityHolds.HoldOf(Chest));   // each once, in id order
        Assert.Equal(new uint[] { 2, 3 }, Held[700]);
        Assert.True(NetEntityHolds.Hold(Chest).Ok);                      // replaces it: kept from every game but the host's
        Assert.Empty(NetEntityHolds.HoldOf(Chest)!);
        Assert.Empty(Held[700]);

        ModContext.CurrentMod = null;                                    // Kiln's own code is another holder
        Assert.Null(NetEntityHolds.HoldOf(Chest));
        Assert.True(NetEntityHolds.IsHeld(Chest));
        ModContext.CurrentMod = _mod;

        Assert.True(NetEntityHolds.Release(Chest));
        Assert.Null(NetEntityHolds.HoldOf(Chest));
        Assert.False(Held.ContainsKey(700));
        Assert.True(NetEntityHolds.Hold(Altar, [Ann]).Ok);
        _mod.Retire();                                                   // the mod unloads: its holds go
        Assert.Empty(Held);
    }

    [Fact]
    public void A_late_call_of_an_unloaded_mod_neither_holds_lets_go_nor_reads()
    {
        Assert.True(NetEntityHolds.Hold(Chest, [Ann]).Ok);
        _mod.Retire();                                                   // the mod unloads: its holds go
        Assert.Empty(Held);
        var next = NewLoad(6162);                                        // the same mod loaded again holds the altar
        ModContext.CurrentMod = next;
        Assert.True(NetEntityHolds.Hold(Altar, [Bo]).Ok);

        // an await of the unloaded load resumes: CurrentMod is still that load. Its calls do nothing
        ModContext.CurrentMod = _mod;
        var late = NetEntityHolds.Hold(Chest, [Ann]);
        Assert.False(late.Ok);
        Assert.Contains("unloaded", late.Reason);
        Assert.False(Held.ContainsKey(700));                             // kiln.net was told nothing: every player gets the chest
        Assert.Null(NetEntityHolds.HoldOf(Altar));                       // the next load's hold is not its own
        Assert.Null(NetEntityHolds.HoldOf(Chest));
        Assert.False(NetEntityHolds.Release(Altar));                     // nor can it let that hold go
        Assert.Equal(new uint[] { 3 }, Held[600]);

        ModContext.CurrentMod = next;                                    // the next load has its own, and nothing of the late calls
        Assert.Equal(new[] { Bo }, NetEntityHolds.HoldOf(Altar));
        Assert.Null(NetEntityHolds.HoldOf(Chest));
        next.Retire();
        Assert.Empty(Held);
    }

    // A boot author's callback that runs after its OnBoot returned is a late call too (its context is gone, though it never
    // retires): it neither holds, lets go nor reads. Before 1.0 it held under the boot mod's id, and nothing released that.
    [Fact]
    public void A_boot_authors_code_after_its_OnBoot_returned_neither_holds_lets_go_nor_reads()
    {
        var boot = HostAccess.CreateContext(new ModInfo("holds-boot", "holds-boot", "1.0.0", Path.GetTempPath()), 6163, Path.GetTempPath());
        boot.EndBoot();
        ModContext.CurrentMod = boot;
        try
        {
            var late = NetEntityHolds.Hold(Chest, [Ann]);
            Assert.False(late.Ok);
            Assert.Contains("unloaded", late.Reason);
            Assert.False(Held.ContainsKey(700));                         // kiln.net was told nothing
            Assert.Null(NetEntityHolds.HoldOf(Chest));
            Assert.False(NetEntityHolds.Release(Chest));
            Assert.Equal(0, boot.RetiringHandlers);                      // and no cleanup was left on it
        }
        finally { ModContext.CurrentMod = _mod; }
    }

    // ---- a kiln.net.holds v1 table (KilnNetHoldsApi: the header and three members); it lives for the process ----
    private static nint MakeTable()
    {
        var t = (byte*)NativeMemory.AllocZeroed(32);
        *(uint*)t = 32;
        *(uint*)(t + 4) = 1;
        delegate* unmanaged[Cdecl]<NetHolds.Status*, int> status = &Status;
        delegate* unmanaged[Cdecl]<uint, uint*, uint, int> hold = &Hold;
        delegate* unmanaged[Cdecl]<uint, int> release = &Release;
        *(nint*)(t + 8) = (nint)status;
        *(nint*)(t + 16) = (nint)hold;
        *(nint*)(t + 24) = (nint)release;
        return (nint)t;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Status(NetHolds.Status* s)
    {
        s->Available = 1;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Hold(uint entity, uint* ids, uint count)
    {
        Held[entity] = new ReadOnlySpan<uint>(ids, (int)count).ToArray();
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Release(uint entity) => Held.Remove(entity) ? 0 : 4;
}
