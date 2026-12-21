// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Hooks.Tests;

/// <summary>Memory.* through the Native tier (0.2.0-dev.32, the Gate): on a core with write_owned and read_owned
/// (native/core/abi/services/kiln_hooks.h) Memory.Write and Memory.Read/TryRead/ReadBytes pass the mod's own owner, so the
/// write is the mod's raw entry and the read its raw view; on an older core they call the old write and read as before.
/// A fake table records which member ran with which owner.</summary>
[Collection("kiln.hooks state")]
public sealed unsafe class MemoryTests : IDisposable
{
    static HooksNative.OwnedTable* _table;
    static readonly List<(string Member, ulong Owner, nuint Address, nuint Count)> Calls = [];
    static int _rc;

    public MemoryTests()
    {
        if (_table == null) _table = (HooksNative.OwnedTable*)NativeMemory.AllocZeroed((nuint)sizeof(HooksNative.OwnedTable));
        var v1 = &_table->Modules.Checked.Typed.V1;
        v1->Read = &Read;
        v1->Write = &Write;
        _table->WriteOwned = &WriteOwned;
        _table->ReadOwned = &ReadOwned;
        Calls.Clear();
        _rc = HooksNative.Ok;
    }

    public void Dispose() => HooksNative.UseForTests(null);

    // header.size: a 0.2.0-dev.32 core's table covers write_owned and read_owned; an older one's stops before them
    static void Install(bool owned)
    {
        *(uint*)_table = owned ? HooksNative.OwnedSize : HooksNative.ModulesSize;
        HooksNative.UseForTests(&_table->Modules.Checked.Typed.V1);
    }

    static ModContext Mod(ulong owner) => TestMods.Make("raw-mod", advanced: true, owner);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int Read(nuint a, void* dst, nuint n) { Calls.Add(("read", 0, a, n)); return Copy(dst, (void*)a, n); }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int Write(nuint a, void* src, nuint n) { Calls.Add(("write", 0, a, n)); return Copy((void*)a, src, n); }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int ReadOwned(ulong owner, nuint a, void* dst, nuint n) { Calls.Add(("read_owned", owner, a, n)); return Copy(dst, (void*)a, n); }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int WriteOwned(ulong owner, nuint a, void* src, nuint n) { Calls.Add(("write_owned", owner, a, n)); return Copy((void*)a, src, n); }

    static int Copy(void* to, void* from, nuint n)
    {
        if (_rc != HooksNative.Ok) return _rc;
        Buffer.MemoryCopy(from, to, (long)n, (long)n);
        return HooksNative.Ok;
    }

    [Fact]
    public void WriteAndReadPassTheModsOwnerOnACoreWithTheNativeTier()
    {
        Install(owned: true);
        var mod = Mod(77);
        var cell = (int*)NativeMemory.AllocZeroed(16);
        try
        {
            TestMods.As(mod, () => Memory.Write((nuint)cell, 1234));
            Assert.Equal(1234, *cell);
            Assert.Equal(("write_owned", 77ul, (nuint)cell, (nuint)4), Calls.Single());
            Calls.Clear();
            Assert.Equal(1234, TestMods.As(mod, () => Memory.Read<int>((nuint)cell)));
            Assert.True(TestMods.As(mod, () => Memory.TryRead<int>((nuint)cell, out var v) && v == 1234));
            Assert.Equal(new byte[] { 0xD2, 0x04, 0, 0 }, TestMods.As(mod, () => Memory.ReadBytes((nuint)cell, 4)));
            Assert.Equal(3, Calls.Count);
            Assert.All(Calls, c => Assert.Equal(("read_owned", 77ul), (c.Member, c.Owner)));
        }
        finally { NativeMemory.Free(cell); }
    }

    [Fact]
    public void ARefusalStillThrowsAndTryReadSaysFalse()
    {
        Install(owned: true);
        var mod = Mod(78);
        _rc = HooksNative.NotFound;
        var e = Assert.Throws<InvalidOperationException>(() => TestMods.As(mod, () => Memory.Write<int>(0x10, 1)));
        Assert.Equal("Memory.Write<Int32> at 0x10 faulted", e.Message);
        Assert.False(TestMods.As(mod, () => Memory.TryRead<int>(0x10, out _)));
        Assert.Throws<InvalidOperationException>(() => TestMods.As(mod, () => Memory.ReadBytes(0x10, 4)));
        _rc = HooksNative.Unavailable;  // a generation-1 mod's write the Gate refused (not game data)
        Assert.Throws<InvalidOperationException>(() => TestMods.As(mod, () => Memory.Write<int>(0x10, 1)));
    }

    [Fact]
    public void AnOlderCoreGetsTheOldReadAndWrite()
    {
        Install(owned: false);
        var mod = Mod(79);
        var cell = (long*)NativeMemory.AllocZeroed(16);
        try
        {
            TestMods.As(mod, () => Memory.Write((nuint)cell, 42L));
            Assert.Equal(42L, TestMods.As(mod, () => Memory.Read<long>((nuint)cell)));
            Assert.Equal(new[] { "write", "read" }, Calls.Select(c => c.Member));
        }
        finally { NativeMemory.Free(cell); }
    }

    [Fact]
    public void AReadOverTheOwnedBoundTakesTheOldRead()
    {
        Install(owned: true);
        var mod = Mod(80);
        var big = (byte*)NativeMemory.AllocZeroed((nuint)HooksNative.OwnedReadMax + 16);
        try
        {
            Assert.Equal(HooksNative.OwnedReadMax + 1, TestMods.As(mod, () => Memory.ReadBytes((nuint)big, HooksNative.OwnedReadMax + 1)).Length);
            Assert.Equal("read", Calls.Single().Member);
        }
        finally { NativeMemory.Free(big); }
    }

    [Fact]
    public void TheOwnedTableIsAppendedAt328()
    {
        Assert.Equal(HooksNative.OwnedSize, (uint)sizeof(HooksNative.OwnedTable));
        var t = default(HooksNative.OwnedTable);
        Assert.Equal(328, (int)((byte*)&t.WriteOwned - (byte*)&t));
        Assert.Equal(336, (int)((byte*)&t.ReadOwned - (byte*)&t));
    }

    // A late call (code of a mod that already unloaded: its thread, a timer, an await): Memory.Write wrote, under the gone mod's owner or (an
    // older core) at once with nothing to put it back, and with no mod on its thread every Memory member threw "must be called from a mod". The
    // write does nothing now; a read keeps its refusal (it answers a value), which says that the mod has unloaded.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_late_call_of_an_unloaded_mod_writes_nothing(bool owned)
    {
        Install(owned);
        var old = Mod(78);
        var cell = (nuint)NativeMemory.AllocZeroed(16);
        try
        {
            Kiln.TestKit.LateCalls.LateCall(old, () => Memory.Write(cell, 99), () => (*(int*)cell, Calls.Count), refused: static _ => false);
            Assert.Equal(0, *(int*)cell);
            Assert.Empty(Calls);
            Kiln.TestKit.LateCalls.LateCall(old, () => Memory.ReadBytes(cell, 4), shapes: Kiln.TestKit.LateCallShapes.NullUnderFlow);
        }
        finally { NativeMemory.Free((void*)cell); }
    }

    // R6, rule (b): Kiln running the mod's code as it unloads (the retired instance on the thread, on the tick or a worker)
    // gets 0.2.0-dev.33.23's check of the service (no kiln.hooks: KilnUnavailableException; before R6 it returned at once),
    // then writes nothing; with no mod on the thread, nothing and no throw.
    [Fact]
    public void The_retired_instances_write_gets_33_23s_service_check_and_then_writes_nothing()
    {
        HooksNative.UseForTests(null);
        var old = Mod(80);
        var cell = (nuint)NativeMemory.AllocZeroed(16);
        try
        {
            var thrown = new List<string>();
            Kiln.TestKit.LateCalls.LateCall(old, () =>
            {
                try { Memory.Write(cell, 98); }
                catch (KilnUnavailableException e) { lock (thrown) thrown.Add(e.Message); }
            }, () => *(int*)cell, Kiln.TestKit.LateCallShapes.OnTick | Kiln.TestKit.LateCallShapes.DeadOnWorker);
            Assert.Equal(2, thrown.Count);
            Assert.All(thrown, m => Assert.Contains("kiln.hooks is unavailable", m));
            Kiln.TestKit.LateCalls.LateCall(old, () => Memory.Write(cell, 97), () => *(int*)cell, Kiln.TestKit.LateCallShapes.NullUnderFlow,
                refused: static _ => false);
            Install(owned: true);
            Kiln.TestKit.LateCalls.LateCall(old, () => Memory.Write(cell, 96), () => (*(int*)cell, Calls.Count), refused: static _ => false);
            Assert.Equal(0, *(int*)cell);
            Assert.Empty(Calls);
        }
        finally { NativeMemory.Free((void*)cell); }
    }

    // The tracker of a mod's hooks subscribed its unhook on a boot author whose OnBoot ended, whose context is never retired: a cleanup kept
    // that never runs.
    [Fact]
    public void Tracking_a_gone_boot_author_subscribes_nothing_on_it()
    {
        var boot = Mod(79);
        boot.EndBoot();
        HooksGate.Track(boot);
        Assert.Equal(0, boot.RetiringHandlers);
    }
}
