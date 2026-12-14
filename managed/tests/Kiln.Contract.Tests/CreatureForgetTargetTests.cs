// SPDX-License-Identifier: MIT
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using Xunit;

namespace Kiln.Contract.Tests;

/// <summary>CreatureRef.ForgetTarget (since 0.2.0-dev.33.2; the call under VillagerCombat.ClearTarget): what reaches
/// kiln.creatures' target_forget, under the calling mod's owner, and the refusals at the call, over a fake kiln.creatures table.
/// What the native entry asks of kiln.world's ai.target binder is native/services/creatures/tests/prefer_test.cpp.</summary>
public sealed unsafe class CreatureForgetTargetTests : FakeTableTest
{
    private static readonly List<string> Calls = [];
    private static int _rc;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeForget(ulong owner, uint e, uint target)
    {
        Calls.Add($"forget {owner} {e}->{target}");
        return _rc;
    }

    private static TargetForgetNative.Table* Install(uint size)
    {
        var t = Alloc<TargetForgetNative.Table>();
        t->Base.Base.Base.Header = new ServiceHeader { Size = size, Version = 1 };
        t->TargetForget = &FakeForget;
        return t;
    }

    private static readonly EntityId Fighter = new(5000), Deer = new(6000);

    public CreatureForgetTargetTests()
    {
        Calls.Clear();
        _rc = CreaturesNative.Ok;
        Swap(typeof(Creatures), "_listening", 1);  // no native listener on a fake table
        Swap(typeof(CreaturesNative), "_t", Box((CreaturesNative.Table*)Install((uint)sizeof(TargetForgetNative.Table))));
    }

    [Fact]
    public void A_forget_reaches_the_native_entry_under_the_calling_mods_owner()
    {
        Creatures.Of(Fighter).ForgetTarget(Deer);
        Assert.Equal([$"forget {Mod.Owner} {Fighter.Value}->{Deer.Value}"], Calls);
        Assert.Equal(77ul, Mod.Owner);
    }

    [Fact]
    public void A_forget_posts_one_change_event_and_a_refused_one_none()
    {
        var seen = new List<CreatureChangedEvent>();
        using var sub = Events.On<CreatureChangedEvent>(seen.Add);
        Creatures.Of(Fighter).ForgetTarget(Deer);
        var e = Assert.Single(seen);
        Assert.Equal((Fighter, "Target", "writer"), (e.Entity, e.What, e.Origin));
        _rc = CreaturesNative.NotFound;
        Assert.Throws<KeyNotFoundException>(() => Creatures.Of(Fighter).ForgetTarget(Deer));
        Assert.Single(seen);
    }

    [Fact]
    public void The_call_refuses_what_kiln_creatures_would_and_says_why()
    {
        var c = Creatures.Of(Fighter);
        // the argument is checked before anything reaches native
        Assert.Throws<ArgumentException>(() => c.ForgetTarget(EntityId.None));
        Assert.Empty(Calls);
        // kiln.creatures' own answers
        _rc = CreaturesNative.NotFound;
        var gone = Assert.Throws<KeyNotFoundException>(() => c.ForgetTarget(Deer));
        Assert.Contains("forget", gone.Message);
        _rc = CreaturesNative.Unavailable;  // no server world (a joined client), no binder, no layout on this build
        Assert.Throws<NotSupportedException>(() => c.ForgetTarget(Deer));
        _rc = CreaturesNative.InvalidArgument;
        Assert.Throws<ArgumentException>(() => c.ForgetTarget(Deer));
        _rc = CreaturesNative.WrongThread;
        Assert.Throws<InvalidOperationException>(() => c.ForgetTarget(Deer));
        _rc = CreaturesNative.BufferTooSmall;  // the binder's queue is full
        Assert.Throws<NotSupportedException>(() => c.ForgetTarget(Deer));
        _rc = 6;  // KILN_ERR_REVOKED: the mod is unloading
        Assert.Contains("revoked", Assert.Throws<NotSupportedException>(() => c.ForgetTarget(Deer)).Message);
    }

    [Fact]
    public void A_forget_needs_the_tick_thread_and_mod_code()
    {
        var c = Creatures.Of(Fighter);
        Backend.TickThread = false;
        Assert.ThrowsAny<InvalidOperationException>(() => c.ForgetTarget(Deer));
        Backend.TickThread = true;
        Assert.Empty(Calls);
        HostAccess.Current = null;  // a handle made outside mod code has no owner
        var anon = Creatures.Of(Fighter);
        Assert.Throws<InvalidOperationException>(() => anon.ForgetTarget(Deer));
        Assert.Empty(Calls);
    }

    [Fact]
    public void A_kiln_creatures_from_before_the_call_refuses_it_plainly()
    {
        // a table that ends before target_forget (the 0.2.0-dev.33 length): the entry is not there
        Swap(typeof(CreaturesNative), "_t", Box((CreaturesNative.Table*)Install((uint)sizeof(VillagerPostNative.Table))));
        // KilnUnavailableException (a NotSupportedException, as documented) naming kiln.creatures, as its other older-table refusals do
        var e = Assert.Throws<KilnUnavailableException>(() => Creatures.Of(Fighter).ForgetTarget(Deer));
        Assert.Equal("kiln.creatures", e.Capability);
        Assert.Contains("older", e.Message);
        Assert.Contains("0.2.0-dev.33.2", e.Message);
        Assert.Empty(Calls);
    }
}
