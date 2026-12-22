// SPDX-License-Identifier: MIT
// Mods' own attributes (Attributes.Define, kiln.combat.modattr, since 0.2.0-dev.32.37) on a fake native table: keys and ids,
// validation, definitions handed to the native store on the tick, reads on the server and on a joined client, code
// changes, formulas, change events, the names AttributeId gives, and the kiln:attributes wire.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.Contract.Tests;

[Collection("modattr")]
public sealed unsafe class ModAttributeTests : FakeTableTest
{
    private static readonly List<string> Calls = [];
    private static readonly List<ModAttributeNative.Def> Defs = [];
    private static readonly Dictionary<(uint Entity, uint Id), float> Values = new();
    private static readonly Queue<ModAttributeNative.Change> Pending = new();
    private static readonly Dictionary<(uint Entity, uint Index), float> Effective = new();
    private static uint[] _entities = [];
    private static float _inner = 2f;
    private static int _defineRc;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeDefine(ulong owner, ModAttributeNative.Def* d, uint* index)
    {
        if (_defineRc != 0) return _defineRc;
        var at = Defs.FindIndex(x => x.Root == d->Root);
        if (at < 0)
        {
            Defs.Add(*d);
            at = Defs.Count - 1;
        }
        else Defs[at] = *d;
        *index = (uint)at;
        Calls.Add($"define {at} 0x{d->Root:x8} default {d->Default} flags {d->Flags}");
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeGet(uint entity, uint id, float* value)
    {
        if (!Defs.Any(d => d.Root == id || d.Base == id || d.Multiplier == id || d.Adder == id)) return 2;
        *value = Values.TryGetValue((entity, id), out var v) ? v : -1f;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSlots(uint entity, uint index, ModAttributeNative.Value* v)
    {
        if (index >= Defs.Count) return 2;
        v->Own = 1;
        v->Base = 1;
        v->Multiplier = 1;
        v->Adder = 1;
        v->Inner = _inner;
        v->Effective = Effective.TryGetValue((entity, index), out var e) ? e : _inner;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeChange(ulong owner, uint entity, uint id, uint op, float operand, float* after)
    {
        Calls.Add($"change {owner} {entity} 0x{id:x8} op {op} {operand}");
        *after = operand + 100;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSetEffective(uint entity, uint index, float value)
    {
        Calls.Add($"effective {entity} {index} {value}");
        Effective[(entity, index)] = value;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeChanges(ModAttributeNative.Change* outp, uint cap)
    {
        if (outp == null) return (uint)Pending.Count;
        uint n = 0;
        while (n < cap && Pending.TryDequeue(out var c)) outp[n++] = c;
        return n;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeEntities(uint* outp, uint cap)
    {
        for (var i = 0; outp != null && i < _entities.Length && i < cap; i++) outp[i] = _entities[i];
        return (uint)_entities.Length;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeClear(uint entity) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeStatus(ModAttributeNative.Status* s)
    {
        s->Defined = (uint)Defs.Count;
        s->Attached = 6;
        return 0;
    }

    private bool _joined;

    public ModAttributeTests()
    {
        Calls.Clear();
        Defs.Clear();
        Values.Clear();
        Pending.Clear();
        Effective.Clear();
        _entities = [];
        _inner = 2f;
        _defineRc = 0;
        ModAttributeRegistry.ResetForTests();
        ModAttributeRelay.ResetForTests();
        var t = Alloc<ModAttributeNative.Table>();
        t->Header = new ServiceHeader { Size = (uint)sizeof(ModAttributeNative.Table), Version = 1 };
        t->Define = &FakeDefine;
        t->Get = &FakeGet;
        t->Slots = &FakeSlots;
        t->ChangeValue = &FakeChange;
        t->SetEffective = &FakeSetEffective;
        t->Changes = &FakeChanges;
        t->Entities = &FakeEntities;
        t->Clear = &FakeClear;
        t->GetStatus = &FakeStatus;
        Serve(ModAttributeNative.Name, t, typeof(ModAttributeNative), "_t");
        Swap(typeof(ModAttributeRegistry), nameof(ModAttributeRegistry.IsJoinedClient), (Func<bool>)(() => _joined));
    }

    public override void Dispose()
    {
        ModAttributeRegistry.ResetForTests();
        ModAttributeRelay.ResetForTests();
        base.Dispose();
    }

    private static readonly EntityId Alice = new(1), Vukah = new(5000);

    [Fact]
    public void A_mod_attribute_is_keyed_by_its_mod_and_has_stable_ids_of_its_own()
    {
        var echo = Attributes.Define("spell-echo", new() { Format = AttributeFormat.Percent, Max = 1 });
        Assert.Equal("writer:spell-echo", echo.Key);
        Assert.Equal("writer", echo.Mod);
        Assert.Equal("Spell Echo", echo.DisplayName);
        Assert.Equal(AttributeId.Of(echo.Guid), echo.Id);
        Assert.Equal('5', echo.Guid.ToString()[14]);  // an RFC 4122 version 5 GUID
        var ids = Enum.GetValues<ModAttributeSlot>().Select(s => echo.IdOf(s).Value).ToHashSet();
        Assert.Equal(4, ids.Count);
        Assert.DoesNotContain(0u, ids);
        // the same key always makes the same ids (no table: every side and every start agrees)
        Assert.Equal(echo.Guid, ModAttribute.MakeGuid("writer:spell-echo", 0));
        Assert.NotEqual(echo.Guid, ModAttribute.MakeGuid("other:spell-echo", 0));
        // found by key, by id, by a slot's id; named everywhere an AttributeId is
        Assert.Same(echo, Attributes.FindMod("writer:spell-echo"));
        Assert.Same(echo, Attributes.FindMod(echo.Id));
        Assert.Same(echo, Attributes.FindMod(echo.IdOf(ModAttributeSlot.Base)));
        Assert.Equal("Spell Echo", ((AttributeId)echo).DisplayName);
        Assert.Equal(DisplayNameSource.Mod, echo.Id.DisplayNameSource);
        Assert.Equal("Spell Echo (Multiplier)", echo.IdOf(ModAttributeSlot.Multiplier).DisplayName);
        Assert.Equal("15%", echo.DisplayValue(0.15));
        Assert.Contains(echo, Attributes.Mods);
        // what attr-core's AttributeId asks for an id its catalog lacks: the key, the GUID and the format
        Assert.Equal(("writer:spell-echo", echo.Guid, AttributeFormat.Percent), ModAttributeNames.FindIdentity(echo.Id.Value));
        Assert.Equal(("writer:spell-echo:base", echo.GuidOf(ModAttributeSlot.Base), AttributeFormat.Percent), ModAttributeNames.FindIdentity(echo.IdOf(ModAttributeSlot.Base).Value));
        Assert.Null(ModAttributeNames.FindIdentity(0x12345678));
        // ... and attr-core's AttributeId gives them (the merge's fallbacks)
        Assert.Equal("writer:spell-echo", echo.Id.Name);
        Assert.Equal("writer:spell-echo:base", echo.IdOf(ModAttributeSlot.Base).Name);
        Assert.Equal(echo.Guid, echo.Id.Guid);
        Assert.Equal("15%", echo.Id.DisplayValue(0.15));
        Assert.False(echo.Id.IsKnown);
    }

    [Fact]
    public void A_mod_that_unloaded_defines_no_attribute()
    {
        var old = HostAccess.CreateContext(new ModInfo("late-attr", "late-attr", "1.0.0", "."), 0x9210, ".");
        HostAccess.Current = null;
        LateCalls.LateCall(old, () => Assert.NotNull(Attributes.Define("late-rage")),
            () => (Attributes.Mods.Count, Attributes.FindMod("late-attr:late-rage") is not null));
        Backend.AssertRetiredSaid(old, "Attributes.Define");
        Assert.Empty(Attributes.Mods);
        Assert.Empty(Calls);
    }

    // A change from code lasts as long as its entity: nothing would take a gone mod's back
    [Fact]
    public void A_mod_that_unloaded_changes_no_attribute_value()
    {
        var rage = Attributes.Define("rage");
        var old = HostAccess.CreateContext(new ModInfo("late-write", "late-write", "1.0.0", "."), 0x9212, ".");
        HostAccess.Current = null;
        LateCalls.LateCall(old, () =>
        {
            rage.Add(new EntityId(5000), 5);
            rage.Set(new EntityId(5000), 5);
        }, () => Calls.Count(c => c.StartsWith("change", StringComparison.Ordinal)));
        Backend.AssertRetiredSaid(old, "ModAttribute.Add", "ModAttribute.Set");
        Assert.DoesNotContain(Calls, c => c.StartsWith("change", StringComparison.Ordinal));
    }

    // 0.2.0-dev.33.23 keyed a define with no mod on the thread "kiln:<name>": its saved values are under that key's ids
    [Fact]
    public void A_live_mods_define_with_no_mod_on_the_thread_keeps_its_saved_key_and_goes_with_the_mod()
    {
        var (mod, define) = OwnCode("own-attr", 0x9211);
        var rage = define(1);
        Assert.Equal("kiln:own-rage", rage.Key);
        Assert.Equal(ModAttribute.MakeGuid("kiln:own-rage", 0), rage.Guid);
        Assert.Same(rage, Attributes.FindMod("kiln:own-rage"));
        Assert.Same(rage, Attributes.FindMod("own-attr:own-rage"));
        mod.Retire();
        Assert.Empty(Attributes.Mods);
    }

    // a mod, and a define by its own code (a copy of this assembly in a load context that is the mod's) with no mod on the thread
    private static (ModContext Mod, Func<double, ModAttribute> Define) OwnCode(string id, ulong owner)
    {
        var mod = HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", "."), owner, ".");
        HostAccess.Current = null;
        var context = new System.Runtime.Loader.AssemblyLoadContext(id + " code", isCollectible: true);
        var copy = context.LoadFromAssemblyPath(typeof(OwnAttributes).Assembly.Location);
        ModContext.Remember(copy, mod);
        var define = copy.GetType(typeof(OwnAttributes).FullName!, throwOnError: true)!.GetMethod(nameof(OwnAttributes.Define))!;
        return (mod, start => (ModAttribute)define.Invoke(null, [start])!);
    }

    // Both keep 33.x's key, so both name the same attribute: the last define is in force, and a mod's unload takes only its own.
    [Fact]
    public void Two_mods_that_define_one_kiln_key_do_not_take_it_from_each_other()
    {
        var (a, defineA) = OwnCode("own-a", 0x9213);
        var (b, defineB) = OwnCode("own-b", 0x9214);
        var first = defineA(1);
        var second = defineB(2);
        Assert.Equal([second], Attributes.Mods);
        Assert.Equal(2f, Assert.Single(Defs).Default);

        b.Retire();  // the mod whose define was in force
        Assert.Equal([first], Attributes.Mods);
        Assert.Same(first, Attributes.FindMod("kiln:own-rage"));
        Assert.Same(first, Attributes.FindMod(first.Id));
        Assert.Equal(1f, Assert.Single(Defs).Default);
        a.Retire();
        Assert.Empty(Attributes.Mods);

        (a, defineA) = OwnCode("own-a", 0x9215);
        (b, defineB) = OwnCode("own-b", 0x9216);
        first = defineA(1);
        second = defineB(2);
        a.Retire();  // the mod under it
        Assert.Equal([second], Attributes.Mods);
        b.Retire();
        Assert.Empty(Attributes.Mods);  // the gone mod's define does not come back
    }

    [Fact]
    public void A_mods_define_of_a_key_Kiln_holds_goes_with_the_mod_and_Kilns_is_back()
    {
        HostAccess.Current = null;
        var kilns = ModAttributeRegistry.Define("own-rage", new ModAttributeOptions { Default = 5 });
        var (mod, define) = OwnCode("own-over", 0x9217);
        var its = define(1);
        Assert.Same(its, Attributes.FindMod("kiln:own-rage"));
        mod.Retire();
        Assert.Equal([kilns], Attributes.Mods);
        Assert.Same(kilns, Attributes.FindMod("kiln:own-rage"));
        Assert.Equal(5f, Assert.Single(Defs).Default);
    }

    [Fact]
    public void Defining_again_keeps_the_ids_and_takes_the_new_options()
    {
        var a = Attributes.Define("rage", new() { DisplayName = "Rage", Max = 100 });
        var b = Attributes.Define("rage", new() { DisplayName = "Fury", Max = 50 });
        Assert.Equal(a.Id, b.Id);
        Assert.Equal("Fury", b.DisplayName);
        Assert.Single(Attributes.Mods);
        Assert.Same(b, Attributes.FindMod(a.Id));
        Assert.Equal(["define 0 0x" + a.Id.Value.ToString("x8") + " default 0 flags 4", "define 0 0x" + a.Id.Value.ToString("x8") + " default 0 flags 4"], Calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Bad Name")]
    [InlineData("1st")]
    [InlineData("has:colon")]
    [InlineData("Upper")]
    public void A_bad_name_is_refused(string name) => Assert.Throws<ArgumentException>(() => Attributes.Define(name));

    [Fact]
    public void Bad_options_are_refused()
    {
        Assert.Throws<ArgumentException>(() => Attributes.Define("a", new() { Min = 2, Max = 1 }));
        Assert.Throws<ArgumentException>(() => Attributes.Define("b", new() { Default = double.NaN }));
        Assert.Throws<ArgumentException>(() => Attributes.Define("c", new() { Default = double.PositiveInfinity }));
        Assert.Throws<ArgumentException>(() => Attributes.Define("d", new() { Format = (AttributeFormat)99 }));
        Assert.Empty(Attributes.Mods);
    }

    [Fact]
    public void Kiln_s_own_attribute_is_keyed_kiln_and_two_mods_never_clash()
    {
        HostAccess.Current = null;
        var mine = Attributes.Define("echo");
        HostAccess.Current = Mod;
        var theirs = Attributes.Define("echo");
        Assert.Equal("kiln:echo", mine.Key);
        Assert.Equal("writer:echo", theirs.Key);
        Assert.NotEqual(mine.Id, theirs.Id);
        Assert.Equal(2, Attributes.Mods.Count);
    }

    [Fact]
    public void The_definition_reaches_the_native_store_with_its_flags_and_reads_come_from_it()
    {
        var a = Attributes.Define("haste", new() { Default = 3, Min = 0, Max = 10, Format = AttributeFormat.Points, Formula = (in AttributeFormulaInput i) => i.Value });
        var d = Assert.Single(Defs);
        Assert.Equal(a.Id.Value, d.Root);
        Assert.Equal(a.IdOf(ModAttributeSlot.Adder).Value, d.Adder);
        Assert.Equal(3f, d.Default);
        Assert.Equal(10f, d.MaxValue);
        Assert.Equal(ModAttributeNative.FlagWhole | ModAttributeNative.FlagFormula | ModAttributeNative.FlagReplicated, d.Flags);
        Values[(1, a.Id.Value)] = 7f;
        Assert.Equal(7, a.Get(Alice));
        Assert.Equal(7, Attributes.ModValue(Alice, a.Id));        // the unified read's mod half
        Assert.Null(Attributes.ModValue(Alice, 0xe1b922f1u));     // one of the game's ids: not a mod attribute
        Assert.True(a.Whole);
        var v = a.GetValues(Alice);
        Assert.True(v.Own);
        Assert.Equal(2, v.Slots);
    }

    [Fact]
    public void A_definition_off_the_tick_waits_for_the_next_tick()
    {
        _defineRc = ModAttributeNative.ErrWrongThread;
        var a = Attributes.Define("late");
        Assert.Empty(Defs);
        Assert.Equal(0, a.Get(Alice));  // not in the store yet: the default
        _defineRc = 0;
        Step();
        Assert.Single(Defs);
    }

    [Fact]
    public void Code_changes_go_to_the_native_store_by_slot_and_are_server_only()
    {
        var a = Attributes.Define("rage");
        Assert.Equal(105, a.Add(Alice, 5));
        Assert.Equal(102, a.Set(Alice, 2));
        Assert.Equal(100.5, a.Add(Alice, 0.5, ModAttributeSlot.Multiplier));
        Assert.Equal([
            $"change 77 1 0x{a.IdOf(ModAttributeSlot.Adder).Value:x8} op 0 5",
            $"change 77 1 0x{a.IdOf(ModAttributeSlot.Base).Value:x8} op 4 2",
            $"change 77 1 0x{a.IdOf(ModAttributeSlot.Multiplier).Value:x8} op 0 0.5",
        ], Calls.Where(c => c.StartsWith("change")).ToList());
        Assert.Throws<ArgumentException>(() => a.Add(EntityId.None, 1));
        Assert.Throws<ArgumentException>(() => a.Add(Alice, double.NaN));
        _joined = true;
        Assert.Throws<InvalidOperationException>(() => a.Add(Alice, 1));
    }

    [Fact]
    public void Changes_become_events_on_the_next_tick()
    {
        var a = Attributes.Define("rage");
        var seen = new List<string>();
        using var sub = Events.On<ModAttributeChangedEvent>(e => seen.Add($"{e.Entity.Value} {e.Attribute.Key} {e.Value}"));
        Pending.Enqueue(new ModAttributeNative.Change { Entity = 1, Index = 0, Value = 12 });
        Pending.Enqueue(new ModAttributeNative.Change { Entity = 5000, Index = 0, Value = 3 });
        Pending.Enqueue(new ModAttributeNative.Change { Entity = 2, Index = 9, Value = 1 });  // an index nobody defined: skipped
        Step();
        Assert.Equal(["1 writer:rage 12", "5000 writer:rage 3"], seen);
        Assert.Empty(Pending);
    }

    [Fact]
    public void A_formula_runs_for_the_entities_holding_values_and_a_throw_falls_back_to_the_slots()
    {
        var calls = 0;
        var a = Attributes.Define("echo", new() { Formula = (in AttributeFormulaInput i) => { calls++; return i.Value * 3 + i.Get(i.Attribute.IdOf(ModAttributeSlot.Base)); } });
        var bad = Attributes.Define("bad", new() { Formula = (in AttributeFormulaInput i) => throw new InvalidOperationException("boom") });
        _entities = [5000];
        Values[(5000, a.IdOf(ModAttributeSlot.Base).Value)] = 1f;
        Step(5);  // formulas run every 5th tick
        Assert.Equal(1, calls);
        Assert.Contains("effective 5000 0 7", Calls);  // 2 x 3 + 1
        Assert.Contains("effective 5000 1 2", Calls);  // the slots' value
    }

    [Fact]
    public void A_joined_client_reads_what_the_server_sent_and_gets_change_events()
    {
        var a = Attributes.Define("echo", new() { Default = 0.5 });
        _joined = true;
        Assert.Equal(0.5, a.Get(Alice));  // nothing sent yet: the default
        var seen = new List<double>();
        using var sub = Events.On<ModAttributeChangedEvent>(e => seen.Add(e.Value));
        ModAttributeRegistry.ApplyRemote([(1u, a.Id.Value, 0.75f), (1u, 0xdeadbeefu, 9f)]);
        Assert.Equal(0.75, a.Get(Alice));
        Assert.Equal(0.5, a.Get(Vukah));
        Step();
        Assert.Equal([0.75], seen);
        ModAttributeRegistry.ApplyRemote([(1u, a.Id.Value, 0.75f)]);  // the same value again: no event
        Step();
        Assert.Single(seen);
    }

    [Fact]
    public void The_wire_carries_entity_id_and_value()
    {
        var m = new ModAttributeRelay.ValuesMsg(1, [(1u, 0x1a2b3c4du, 0.25f), (2u, 0x01020304u, -3f)]);
        var w = new NetWriter();
        ModAttributeRelay.Encode(w, m);
        var bytes = w.WrittenSpan.ToArray();
        Assert.Equal(1 + 2 + 2 * 12, bytes.Length);
        var r = new NetReader(bytes);
        var back = ModAttributeRelay.Decode(ref r);
        Assert.Equal(m.Values, back.Values);
        bytes[0] = 2;
        Assert.Throws<NetFormatException>(() => DecodeBytes(bytes));
    }

    [Fact]
    public void A_batch_over_the_channel_s_message_limit_goes_as_several_messages()
    {
        var values = Enumerable.Range(1, 1000).Select(i => ((uint)(i % 1000 + 1), (uint)i, (float)i)).ToArray();
        // kiln.net's maxMessageBytes may be as low as 1024: (1024 - 3) / 12 = 85 values a message
        var parts = ModAttributeRelay.MessagesFor(values, 1024).ToList();
        Assert.Equal(12, parts.Count);
        Assert.All(parts, m =>
        {
            var w = new NetWriter();
            ModAttributeRelay.Encode(w, m);
            Assert.True(w.WrittenSpan.Length <= 1024);
        });
        Assert.Equal(values, parts.SelectMany(m => m.Values));
        Assert.Single(ModAttributeRelay.MessagesFor(values, 256 * 1024));  // the default limit: one message
    }

    [Fact]
    public void A_joined_client_keeps_players_values_only_and_forgets_them_when_it_leaves()
    {
        _joined = true;
        var echo = Attributes.Define("echo");
        ModAttributeRegistry.ApplyRemote([(0u, echo.Id.Value, 5f), (2000u, echo.Id.Value, 6f), (1u, 0u, 7f), (1u, echo.Id.Value, 0.5f)]);
        Assert.Single(ModAttributeRegistry.Remote);
        Assert.Equal(0.5, echo.Get(Alice), 5);
        ModAttributeRegistry.ForgetRemote();
        Assert.Empty(ModAttributeRegistry.Remote);
        Assert.Equal(0, echo.Get(Alice));
        // a server that sends more pairs than a client can hold: the client keeps MaxRemote and drops the rest
        var flood = new (uint, uint, float)[ModAttributeRelay.MaxRemote + 10];
        for (var i = 0; i < flood.Length; i++) flood[i] = ((uint)(i % 1023 + 1), (uint)(i / 1023 + 1), 1f);
        ModAttributeRegistry.ApplyRemote(flood);
        Assert.Equal(ModAttributeRelay.MaxRemote, ModAttributeRegistry.Remote.Count);
        ModAttributeRegistry.ForgetRemote();
    }

    [Fact]
    public void A_mod_that_unloads_takes_its_attributes_out_of_the_list_and_drops_its_formula_and_a_reload_takes_them_back()
    {
        var ward = Attributes.Define("ward", new() { Formula = (in AttributeFormulaInput i) => i.Value * 2 });
        var plain = Attributes.Define("plain");
        HostAccess.Current = null;
        var kilns = Attributes.Define("kilns-own");
        HostAccess.Current = Mod;
        ModAttributeRegistry.DefinePending();
        Assert.Equal(3, Attributes.Mods.Count);
        Calls.Clear();
        Mod.Retire();  // the unload: Kiln's Retiring step
        Assert.Equal(new[] { kilns }, Attributes.Mods);
        // still known by key and id (names, values, a reload), without its formula or its mod
        var retired = Attributes.FindMod("writer:ward")!;
        Assert.NotSame(ward, retired);
        Assert.False(retired.HasFormula);
        Assert.Equal(ward.Id, retired.Id);
        Assert.Equal("Ward", retired.Id.DisplayName);
        Assert.NotNull(Attributes.FindMod(plain.Id));
        // the native definition again, without the formula flag (the slots' value from now on); the plain one unchanged
        Assert.Equal(["define 0 0x" + ward.Id.Value.ToString("x8") + " default 0 flags 4"], Calls);
        // the formulas no longer run for it
        _entities = [Vukah.Value];
        Calls.Clear();
        for (ulong step = 1; step <= 5; step++) ModAttributeRegistry.PumpForTests(step);
        Assert.DoesNotContain(Calls, c => c.StartsWith("effective", StringComparison.Ordinal));
        // a hot reload defines it again: listed again, the same native index
        var again = HostAccess.CreateContext(new ModInfo("writer", "Writer", "1.0.1", "."), 78, ".");
        HostAccess.Current = again;
        var back = Attributes.Define("ward", new() { Formula = (in AttributeFormulaInput i) => i.Value * 3 });
        Assert.Contains(back, Attributes.Mods);
        Assert.Equal(ward.Id, back.Id);
        ModAttributeRegistry.DefinePending();
        Assert.Equal(0, back.NativeIndex);
        HostAccess.Current = Mod;
    }

    private static ModAttributeRelay.ValuesMsg DecodeBytes(byte[] bytes)
    {
        var r = new NetReader(bytes);
        return ModAttributeRelay.Decode(ref r);
    }

    [Fact]
    public void Without_the_native_store_reads_are_the_defaults_and_writes_say_why()
    {
        Serve<ModAttributeNative.Table>(ModAttributeNative.Name, null, typeof(ModAttributeNative), "_t");
        var a = Attributes.Define("echo", new() { Default = 4, Max = 3 });
        Assert.Equal(3, a.Get(Alice));  // the default, clamped
        var e = Assert.Throws<InvalidOperationException>(() => a.Add(Alice, 1));
        Assert.Contains("kiln.combat.modattr is not loaded", e.Message);
    }
}

public static class OwnAttributes
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static ModAttribute Define(double start) => Attributes.Define("own-rage", new ModAttributeOptions { Default = start });
}
