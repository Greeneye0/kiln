// SPDX-License-Identifier: MIT
// Kiln.Gate over a fake kiln.gate (the core's implementation is G1a's): the records' layouts against kiln_gate.h v1 (frozen at
// 2d41598d), refs and keys, one-time writes with their tickets and results, holds, actions, transactions, refusals, reads.
using System.Runtime.CompilerServices;
using Kiln;
using Xunit;

namespace Kiln.GateTests;

internal sealed unsafe class FakeGate : IGateBackend
{
    public readonly List<GateWriteArgs> Writes = [];
    public readonly List<GateHoldArgs> Holds = [];
    public readonly List<(ulong Handle, uint Removal)> Released = [];
    public readonly List<string> Resolved = [];
    public readonly Dictionary<ulong, GateResult> Results = [];
    public readonly Dictionary<(uint, ulong, ulong), GateNative.Value> Values = [];
    public int WriteRc;
    public string? HoldReason;
    public bool Layered;
    public bool Notices = true;
    public ulong LastOwner;
    private ulong _next = 100;

    public int Resolve(string text, out GateFieldInfo? field, out GateNative.Key key, out string reason)
    {
        Resolved.Add(text);
        key = default;
        reason = "";
        field = null;
        if (text.StartsWith("nope", StringComparison.Ordinal))
        {
            reason = "gate:unmapped: nope is not a registry here";
            return 4;
        }
        var dot = text.LastIndexOf('.');
        var bra = text.IndexOf('[');
        var handle = (uint)(text[(dot + 1)..].GetHashCode() & 0xffff) | 1;
        field = new GateFieldInfo(handle, Layered ? GateSpace.Definitions : GateSpace.Instance, 2, 0x1e, Layered ? GateNative.FLayered : 0, GateKeyKind.Entity, "");
        // a definitions id gets the Gate's number for it
        if (text[(bra + 1)..].StartsWith("game:", StringComparison.Ordinal))
            key = new GateNative.Key { Size = 24, Kind = (uint)GateKeyKind.Id, A = 77, B = 0 };
        return 0;
    }

    public int Read(ulong owner, uint field, in GateNative.Key key, out GateNative.Value value)
    {
        LastOwner = owner;
        if (Values.TryGetValue((field, key.A, key.B), out value)) return 0;
        value = default;
        return 3;
    }

    public int ReadJson(ulong owner, string text, out string json)
    {
        json = $"{{\"ref\": \"{text}\"}}";
        return 0;
    }

    public int Write(ulong owner, in GateWriteArgs w, out ulong ticket)
    {
        LastOwner = owner;
        ticket = 0;
        if (WriteRc != 0) return WriteRc;
        Writes.Add(w);
        ticket = ++_next;
        return 0;
    }

    public int HoldRc;
    public GateOutcome? HoldOutcome = GateOutcome.Refused;  // the result behind a refused hold's ticket (null: none is kept)
    public int ResultReads;
    public int Hold(ulong owner, in GateHoldArgs h, out ulong handle, out ulong ticket)
    {
        LastOwner = owner;
        if (HoldRc != 0)
        {
            // kiln.gate's hold(): a refusal gives a ticket refused with its reason (gate_core.cpp); a full queue gives none
            handle = 0;
            ticket = HoldReason == null ? 0 : ++_next;
            if (HoldReason != null && HoldOutcome is { } outcome)
                Results[ticket] = new GateResult(outcome, ticket, 0, default, default, HoldReason);
            return HoldRc;
        }
        Holds.Add(h);
        handle = ++_next;
        ticket = ++_next;
        return 0;
    }

    public int Release(ulong owner, ulong handle, uint removal)
    {
        LastOwner = owner;
        Released.Add((handle, removal));
        return 0;
    }

    public readonly HashSet<ulong> Dropped = [];  // holds the Gate has ended itself (its thing gone, replaced, ...)
    public readonly HashSet<ulong> Gone = [];     // owners whose mod unloaded
    public Action? OnStatus;                      // what another thread does while the question is on its way
    public int HoldStatus(ulong owner, ulong handle)
    {
        LastOwner = owner;
        OnStatus?.Invoke();
        return Gone.Contains(owner) ? 6 : Dropped.Contains(handle) ? 2 : 0;
    }

    public int Result(ulong ticket, out GateResult? result)
    {
        ++ResultReads;
        return Results.TryGetValue(ticket, out result) ? 0 : 4;
    }
    public int TxnBeginRc;
    public int TxnBegin(ulong owner, out ulong txn) { LastOwner = owner; txn = TxnBeginRc == 0 ? 9001ul : 0; return TxnBeginRc; }
    public int TxnCommitRc;
    public int TxnCommit(ulong owner, ulong txn, out ulong ticket) { LastOwner = owner; ticket = TxnCommitRc == 0 ? txn + 1 : 0; return TxnCommitRc; }
    public int TxnAbort(ulong owner, ulong txn) { LastOwner = owner; Aborted = txn; return 0; }
    public ulong Aborted;
    public int ReportJson(out string json) { json = "{\"gate\": 1}"; return 0; }
    public int JournalJson(string text, out string json) { json = $"{{\"field\": \"{text}\"}}"; return 0; }
    public int RawRead(ulong owner, string text, nuint address, Span<byte> into) { LastOwner = owner; into.Fill(0xab); return 0; }
    public int DeclareGeneration(ulong owner, uint generation) => 0;
    public bool Subscribe(ulong owner) => Notices;

    private static readonly int* Component = Init();  // the fake's "game memory": unmanaged, never moved
    private static int* Init()
    {
        var p = (int*)System.Runtime.InteropServices.NativeMemory.Alloc(4);
        *p = 0x12345678;
        return p;
    }
    // kiln.gate's frame_open off the world's thread: KILN_ERR_WRONG_THREAD (4)
    public int FrameOpen(ulong owner, uint worldKind, GateNative.Frame* frame) { frame->Step = 42; frame->ReadsLeft = 10; return worldKind == 0 ? 0 : 4; }
    public int FrameComponent(GateNative.Frame* frame, uint entity, uint componentHash, out void* data, out uint size)
    {
        data = Component;
        size = 4;
        frame->ReadsLeft--;
        return entity == 0 ? 3 : 0;
    }
    public bool Closed;
    public void FrameClose(GateNative.Frame* frame) => Closed = true;
}

public sealed class GateTests : IDisposable
{
    private readonly FakeGate _fake = new();
    private static readonly GateField<int> Health = new("creatureState", "health");
    private static readonly GateField<float> Stamina = new("creatureState", "attributes.stamina");

    public GateTests()
    {
        Gate.SetBackend(_fake);
        Gate.TestOwner = 0x501;
    }

    public void Dispose()
    {
        Gate.SetBackend(null);
        Gate.TestOwner = null;
    }

    [Fact]
    public unsafe void TheRecordsAreKilnGateHsV1()
    {
        Assert.Equal(16, sizeof(GateNative.Str));
        Assert.Equal(40, sizeof(GateNative.Value));
        Assert.Equal(24, sizeof(GateNative.Key));
        Assert.Equal(208, sizeof(GateNative.Field));
        Assert.Equal(144, sizeof(GateNative.Write));
        Assert.Equal(160, sizeof(GateNative.Hold));
        Assert.Equal(272, sizeof(GateNative.Result));
        Assert.Equal(40, sizeof(GateNative.Frame));
        Assert.Equal(88, sizeof(GateNative.Status));
        Assert.Equal(208, sizeof(GateNative.Api));
        var w = default(GateNative.Write);
        byte* b = (byte*)&w;
        Assert.Equal(16, (int)((byte*)&w.Ref - b));
        Assert.Equal(32, (int)((byte*)&w.Key - b));
        Assert.Equal(56, (int)((byte*)&w.Value - b));
        Assert.Equal(96, (int)((byte*)&w.Json - b));
        Assert.Equal(112, (int)((byte*)&w.Removal - b));
        Assert.Equal(120, (int)((byte*)&w.Txn - b));
        Assert.Equal(128, (int)((byte*)&w.Source - b));
        var h = default(GateNative.Hold);
        byte* hb = (byte*)&h;
        Assert.Equal(56, (int)((byte*)&h.Lo - hb));
        Assert.Equal(96, (int)((byte*)&h.Hi - hb));
        Assert.Equal(136, (int)((byte*)&h.Cadence - hb));
        Assert.Equal(144, (int)((byte*)&h.Source - hb));
        var r = default(GateNative.Result);
        byte* rb = (byte*)&r;
        Assert.Equal(24, (int)((byte*)&r.Field - rb));
        Assert.Equal(32, (int)((byte*)&r.Before - rb));
        Assert.Equal(112, (int)((byte*)r.Reason - rb));
        var f = default(GateNative.Field);
        byte* fb = (byte*)&f;
        Assert.Equal(40, (int)((byte*)&f.WorldKind - fb));
        Assert.Equal(48, (int)((byte*)f.Reason - fb));
        var a = default(GateNative.Api);
        byte* ab = (byte*)&a;
        Assert.Equal(48, (int)((byte*)&a.Hold - ab));
        Assert.Equal(160, (int)((byte*)&a.Subscribe - ab));
        Assert.Equal(192, (int)((byte*)&a.BindForeign - ab));
    }

    [Fact]
    public void A_character_key_is_its_guid_in_both_words_and_the_saves_text()
    {
        // kiln_gate.h KILN_GATE_KEY_CHARACTER (settled in the review of G1b): a and b are the character id, a GUID, its first
        // and last 8 bytes; the text is the character key's ("c:<account hex>.<id>"), as Kiln.Saves saves it and kiln:gate
        // names a request's character
        var id = Guid.Parse("6a1f0000-1111-2222-3333-444455556666");
        var k = GateKey.Character(0x0110000100abcdef, id);
        var g = id.ToByteArray();
        Assert.Equal((BitConverter.ToUInt64(g, 0), BitConverter.ToUInt64(g, 8)), (k.A, k.B));
        Assert.Equal(GateKeyKind.Character, k.Kind);
        Assert.Equal("c:0110000100abcdef." + id.ToString("N"), k.ToString());
        Assert.Equal("playerState[c:0110000100abcdef." + id.ToString("N") + "].level", new GateField<int>("playerState", "level").RefOf(k));
    }

    [Fact]
    public void KeysHaveTheirTextForms()
    {
        Assert.Equal("creatureState[e:4711.3].health", Health.RefOf(GateKey.Of(new EntityRef(new EntityId(4711), 3))));
        Assert.Equal("e:12", GateKey.Of(new EntityId(12)).ToString());
        Assert.Equal("c:0110000100abcdef.2", GateKey.Character(0x0110000100abcdef, 2).ToString());
        // lane G8: a holder; an account-only character key's text
        Assert.Equal("c:00000000deadbeef.account", GateKey.Character(0xdeadbeef, 0).ToString());
        Assert.Equal("h:4711", GateKey.Holder(new EntityId(4711)).ToString());
        Assert.Equal(GateKeyKind.Holder, GateKey.Holder(new EntityId(4711)).Kind);
        Assert.Equal("world", GateKey.World.ToString());
        Assert.Equal("i:5f1c09aa31d2e0b4", GateKey.ItemRecord(0x5f1c09aa31d2e0b4).ToString());
        Assert.Equal("game:material_t1_wood_logs", GateKey.Id("Game:Material_T1_Wood_Logs").ToString());
        Assert.Equal("pet:9", GateKey.Pet(9).ToString());
        Assert.Throws<ArgumentException>(() => GateKey.Id(" "));
        Assert.Throws<ArgumentException>(() => new GateField<int>("a[b]", "c"));
        Assert.Throws<ArgumentException>(() => new GateField<DateTime>("a", "c"));
    }

    [Fact]
    public void AnEntityRefKeyCarriesTheRefsWholeSerial()
    {
        // fix-entityref-key (INT3b): the native binders take an EntityRef's serial (a Kiln identity stamp, 64 bits) as the
        // key's b and check it against the entity now; Kiln.Gate keeps it whole in the text and in the binary key
        var bot = new EntityRef(new EntityId(16), 0x1800015400001b5b);
        var k = GateKey.Of(bot);
        Assert.Equal((GateKeyKind.Entity, 16ul, 0x1800015400001b5bul), (k.Kind, k.A, k.B));
        Assert.Equal("creatureState[e:16.1729383717199158107].health", Health.RefOf(k));
        Assert.Equal(GateKey.Of(new EntityId(16)), GateKey.Of(new EntityRef(new EntityId(16), 0)));  // no serial: the entity now
        Assert.True(Gate.Write(Health, GateKey.Of(new EntityId(16)), 1).Ok);  // the field's handle is known: binary keys from here
        var t = Gate.Write(Health, k, 120);
        var h = Gate.Hold(Health, k, GateHoldKind.Min, 60);
        Assert.True(t.Ok && h.Ok, t.Reason ?? h.Reason);
        Assert.Equal(0x1800015400001b5bul, _fake.Writes[^1].Key.B);
        Assert.Equal(16ul, _fake.Writes[^1].Key.A);
    }

    [Fact]
    public void AnEntityRefWithKilnWorldsIncarnationKeysTheEntityNowAsBefore10()
    {
        // 1.0 (v1-entityref-alive): EntityRef.Of gives an entity no source stamps (a prop or a creature the save loaded)
        // kiln.world's incarnation stamp. The native binders (entity_stamp.h) check players' and spawn stamps only and
        // would refuse that b, so the key stays the one such a ref had before 1.0, when its serial was 0: the entity now.
        var prop = new EntityRef(new EntityId(5000), IdentitySources.IncarnationStamp(7, 41));
        Assert.True(prop.HasSerial);
        var k = GateKey.Of(prop);
        Assert.Equal((GateKeyKind.Entity, 5000ul, 0ul), (k.Kind, k.A, k.B));
        Assert.Equal(GateKey.Of(new EntityId(5000)), k);
        Assert.Equal("creatureState[e:5000].health", Health.RefOf(k));
        // the sources' stamps and kiln.world's raw generations are kept whole, as before
        var spawn = IdentitySources.Stamp(EntitySourceOrder.Spawn, 41);
        Assert.Equal(spawn, GateKey.Of(new EntityRef(new EntityId(5000), spawn)).B);
        Assert.Equal(3ul, GateKey.Of(new EntityRef(new EntityId(5000), 3)).B);
        Assert.Equal(4ul << 60, GateKey.Of(new EntityRef(new EntityId(5000), 4ul << 60)).B);  // no incarnation: not one of its stamps
    }

    [Fact]
    public async Task AWriteIsQueuedWithItsOwnerAndItsResultArrivesAsANotice()
    {
        var t = Gate.Write(Health, GateKey.Of(new EntityRef(new EntityId(4711), 3)), 120, source: "my-mod heal");
        Assert.True(t.Ok, t.Reason);
        Assert.Equal(0x501ul, _fake.LastOwner);
        var w = Assert.Single(_fake.Writes);
        Assert.Equal(GateNative.Once, w.Kind);
        Assert.Equal((uint)GateKeyKind.Entity, w.Key.Kind);
        Assert.Equal(4711ul, w.Key.A);
        Assert.Equal(3ul, w.Key.B);
        Assert.Equal(120, w.Value.I);
        Assert.Equal(GateNative.CvInt, w.Value.Type);
        Assert.Equal("my-mod heal", w.Source);
        var result = t.Result;
        Assert.False(result.IsCompleted);  // queued: the notice comes after the turn
        GateNotices.Deliver(new GateResult(GateOutcome.Clamped, t.Ticket, 77, new GateValue(GateValueType.Int, 40, 40), new GateValue(GateValueType.Int, 100, 100), "a hold of other-mod"));
        var r = await result.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(GateOutcome.Clamped, r.Outcome);
        Assert.True(r.Ok);
        Assert.Equal("100", r.After.ToString());
    }

    [Fact]
    public void ResolveOncePerFieldThenHandlesAndBinaryKeys()
    {
        Gate.Write(Health, GateKey.Of(new EntityId(1)), 5);
        Gate.Write(Health, GateKey.Of(new EntityId(2)), 6);
        Gate.Write(Health, GateKey.Of(new EntityId(3)), 7, GateOp.Add);
        Assert.Single(_fake.Resolved);  // the field's handle is kept; entity keys are binary
        Assert.Equal(3, _fake.Writes.Count);
        Assert.All(_fake.Writes, w => Assert.Equal(_fake.Writes[0].Field, w.Field));
        Assert.Equal((uint)GateOp.Add, _fake.Writes[2].Op);
    }

    // review of G8p: an item by its saved record (GateKey.ItemRecord) names the item that carries the record now, which is
    // another entity after its player left and came back: the Gate looks it up at every use, never from the ref cache
    [Fact]
    public void AnItemByItsRecordIsLookedUpAtEveryUse()
    {
        var durability = new GateField<int>("itemState", "durability");
        Gate.Write(durability, GateKey.ItemRecord(0x5f1c09aa31d2e0b4), 60);
        Gate.Write(durability, GateKey.ItemRecord(0x5f1c09aa31d2e0b4), 61);
        Assert.Equal(2, _fake.Resolved.Count(r => r == "itemState[i:5f1c09aa31d2e0b4].durability"));
    }

    [Fact]
    public void ADefinitionsKeyTakesTheGatesNumberForItsId()
    {
        _fake.Layered = true;
        var maxStack = new GateField<int>("items", "maxStack", GateSpace.Definitions);
        var t = Gate.Write(maxStack, GateKey.Id("game:material_t1_wood_logs"), 4, GateOp.Mul);
        Assert.True(t.Ok, t.Reason);
        Assert.Equal((uint)GateKeyKind.Id, _fake.Writes[0].Key.Kind);
        Assert.Equal(77ul, _fake.Writes[0].Key.A);
        Gate.Write(maxStack, GateKey.Id("game:material_t1_wood_logs"), 5, GateOp.Mul);
        Assert.Single(_fake.Resolved);  // cached per ref
        var h = Gate.Hold(maxStack, GateKey.Id("game:material_t1_wood_logs"), GateHoldKind.Pin, 10);
        Assert.False(h.Ok);
        Assert.StartsWith("gate:use_a_layer", h.Reason);
    }

    [Fact]
    public void RefusalsComeBackAtOnce()
    {
        var unmapped = Gate.Write(new GateField<int>("nope", "x"), GateKey.World, 1);
        Assert.False(unmapped.Ok);
        Assert.StartsWith("gate:unmapped", unmapped.Reason);
        Assert.Equal(GateOutcome.Refused, unmapped.Result.Result.Outcome);
        _fake.WriteRc = 5;
        var full = Gate.Write(Health, GateKey.World, 1);
        Assert.StartsWith("gate:queue_full", full.Reason);
        Gate.TestOwner = 0;
        var orphan = Gate.Write(Health, GateKey.World, 1);
        Assert.StartsWith("gate:revoked", orphan.Reason);
        Gate.SetBackend(null);
        Gate.TestOwner = 0x501;
        Assert.StartsWith("gate:no_binder", Gate.Write(Health, GateKey.World, 1).Reason);
    }

    // 1.0: the any-thread calls take a mod's own Task for the mod's, as the other any-thread APIs do
    [Fact]
    public async Task AModsOwnTaskWritesHoldsAndActsAsTheMod()
    {
        Gate.TestOwner = null;
        var backend = Backend.Current;
        Backend.Current = new OneTickThread(backend);
        var mod = HostAccess.CreateContext(new ModInfo("gate-own-task", "Own task", "1.0.0", "."), 0x702, ".");
        try
        {
            var key = GateKey.Of(new EntityId(4711));
            var seen = new List<ulong>();
            await OnItsOwnTask(mod, () =>
            {
                Assert.Null(ModContext.CurrentMod);
                void Saw() => seen.Add(_fake.LastOwner);
                Assert.True(Gate.Write(Health, key, 1).Ok);
                Saw();
                var hold = Gate.Hold(Health, key, GateHoldKind.Min, 5);
                Assert.True(hold.Ok, hold.Reason);
                Saw();
                Assert.True(hold.Release());
                Saw();
                Assert.True(Gate.HoldRange(Health, key, 1, 9).Ok);
                Saw();
                Assert.True(Gate.Act(GateActions.Of("creatureState", key, "heal")).Ok);
                Saw();
                Assert.True(GateActions.Act("creatureState", key, "heal").Ok);
                Saw();
                using (var txn = Gate.Begin())
                {
                    Assert.Null(txn.Reason);
                    Saw();
                    Assert.True(txn.Write(Health, key, 2).Ok);
                    Assert.True(txn.Commit().Ok);
                    Saw();
                }
                using (var left = Gate.Begin()) Assert.Null(left.Reason);  // aborted by Dispose
                Saw();
                Assert.True(GateRaw.Write(new GateRawRef("addr:0x1000:4"), [1, 2, 3, 4]).Ok);
                Saw();
                Assert.True(GateRaw.Read(new GateRawRef("addr:0x1000:4"), new byte[4]));
                Saw();
            });
            Assert.Equal(11, seen.Count);
            Assert.All(seen, o => Assert.Equal(0x702ul, o));
        }
        finally
        {
            Backend.Current = backend;
        }
    }

    [Fact]
    public void AHoldTheGateDroppedIsNotOk()
    {
        var key = GateKey.Of(new EntityId(4711));
        var hold = Gate.Hold(Health, key, GateHoldKind.Min, 5);
        Assert.True(hold.Ok, hold.Reason);
        Assert.Null(hold.Reason);
        _fake.Dropped.Add(hold.Handle);
        Assert.False(hold.Ok);
        Assert.StartsWith("gate:no_hold", hold.Reason);
        Assert.False(hold.Release());
        Assert.Empty(_fake.Released);
        // the mod's own release leaves no reason, as before
        var mine = Gate.Hold(Health, key, GateHoldKind.Min, 5);
        Assert.True(mine.Release());
        Assert.False(mine.Ok);
        Assert.Null(mine.Reason);
    }

    // a Task that outlives its mod asks its hold in a loop: the Gate answers KILN_ERR_REVOKED, and the hold is over
    [Fact]
    public void AHoldOfAModThatUnloadedIsNotOk()
    {
        var hold = Gate.Hold(Health, GateKey.Of(new EntityId(4711)), GateHoldKind.Min, 5);
        Assert.True(hold.Ok, hold.Reason);
        _fake.Gone.Add(0x501);
        Assert.False(hold.Ok);
        Assert.Contains("unloaded", hold.Reason);
        Assert.False(hold.Release());
    }

    // a library's hold ends inside the mod that calls the library: the Gate knows it by the mod that made it
    [Fact]
    public void AHoldAndATransactionStayTheirMakersInsideAnotherModsCode()
    {
        var key = GateKey.Of(new EntityId(4711));
        var hold = Gate.Hold(Health, key, GateHoldKind.Min, 5);
        using var txn = Gate.Begin();
        Gate.TestOwner = 0x502;
        Assert.True(txn.Write(Health, key, 2).Ok);
        Assert.Equal(0x501ul, _fake.LastOwner);
        Assert.True(txn.Commit().Ok);
        Assert.Equal(0x501ul, _fake.LastOwner);
        Assert.True(hold.Release());
        Assert.Equal(0x501ul, _fake.LastOwner);
    }

    // the mod releases on one thread while another asks: its own release is no drop
    [Fact]
    public void AReleaseWhileAnotherThreadAsksIsNoDrop()
    {
        var hold = Gate.Hold(Health, GateKey.Of(new EntityId(4711)), GateHoldKind.Min, 5);
        _fake.OnStatus = () =>
        {
            _fake.OnStatus = null;
            Assert.True(hold.Release());
            _fake.Dropped.Add(_fake.Released[^1].Handle);
        };
        Assert.False(hold.Ok);
        Assert.Null(hold.Reason);
        Assert.False(hold.Release());
        Assert.Single(_fake.Released);
    }

    // 1.0: a hold says what it holds, so a mod needs no list of its own
    [Fact]
    public void AHoldSaysWhatItHoldsAndWhetherItStillDoes()
    {
        var key = GateKey.Of(new EntityId(4711));
        var hold = Gate.Hold(Health, key, GateHoldKind.Min, 5);
        Assert.Equal(("creatureState.health", key, GateHoldKind.Min), (hold.Field, hold.Key, hold.Kind));
        Assert.Equal((new GateValue(GateValueType.Int, 5, 5), default(GateValue), true), (hold.Value, hold.Max, hold.Active));
        _fake.Dropped.Add(hold.Handle);
        Assert.False(hold.Active);
        Assert.Equal(("creatureState.health", 5L), (hold.Field, hold.Value.Integer));   // what it was stays readable

        var mine = Gate.Hold(Stamina, key, GateHoldKind.Pin, 50f);
        Assert.Equal((new GateValue(GateValueType.Float, 0, 50), true), (mine.Value, mine.Active));
        mine.Release();
        Assert.False(mine.Active);

        _fake.HoldRc = 5;
        var refused = Gate.Hold(Health, key, GateHoldKind.Max, 9);
        Assert.False(refused.Active);
        Assert.Equal(("creatureState.health", key, GateHoldKind.Max, 9L), (refused.Field, refused.Key, refused.Kind, refused.Value.Integer));
    }

    // Gate.Hold's max is 0 when a number's is left out; this one asks for both ends
    [Fact]
    public void HoldRangeHoldsBetweenTheTwo()
    {
        var key = GateKey.Of(new EntityId(4711));
        var hold = Gate.HoldRange(Health, key, 10, 90, GateRemoval.Keep, GateCadence.Step);
        Assert.True(hold.Ok, hold.Reason);
        var h = Assert.Single(_fake.Holds);
        Assert.Equal(((uint)GateHoldKind.Range, 10L, 90L), (h.Kind, h.Lo.I, h.Hi.I));
        Assert.Equal(((uint)GateRemoval.Keep, (uint)GateCadence.Step), (h.Removal, h.Cadence));
        Assert.Equal((GateHoldKind.Range, 10L, 90L), (hold.Kind, hold.Value.Integer, hold.Max.Integer));
    }

    // what Kiln does at a mod's entry, so that the Task carries the mod. On a thread of its own: after the test's await its own
    // thread is the pool's again and could run the Task itself, which then counts as the tick thread's work (OneTickThread)
    private static Task OnItsOwnTask(ModContext mod, Action what)
    {
        var previous = ModAttribution.Enter(mod);
        try
        {
            return Task.Factory.StartNew(what, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        finally
        {
            ModAttribution.Restore(previous);
        }
    }

    // the test's thread is the tick thread; a pool thread is not
    private sealed class OneTickThread(IKilnBackend inner) : IKilnBackend
    {
        private readonly int _tick = Environment.CurrentManagedThreadId;
        public string Version => inner.Version;
        public bool IsTickThread => Environment.CurrentManagedThreadId == _tick;
        public bool HasFeature(string name) => inner.HasFeature(name);
        public void Log(ulong owner, LogLevel level, string text) => inner.Log(owner, level, text);
        public nint Service(string name, uint minVersion) => inner.Service(name, minVersion);
    }

    [Fact]
    public void HoldsAndTheirRelease()
    {
        var key = GateKey.Of(new EntityId(4711));
        using (var pin = Gate.Hold(Stamina, key, GateHoldKind.Pin, 50f))
        {
            Assert.True(pin.Ok, pin.Reason);
            var h = Assert.Single(_fake.Holds);
            Assert.Equal((uint)GateHoldKind.Pin, h.Kind);
            Assert.Equal(50.0, h.Lo.F);
            Assert.Equal(GateNative.CvFloat, h.Lo.Type);
        }
        Assert.Single(_fake.Released);
        var max = Gate.Hold(Health, key, GateHoldKind.Max, 300, removal: GateRemoval.Keep);
        Assert.Equal(300, _fake.Holds[1].Hi.I);
        Assert.Equal(GateNative.CvNone, _fake.Holds[1].Lo.Type);
        Assert.Equal((uint)GateRemoval.Keep, _fake.Holds[1].Removal);
        var range = Gate.Hold(Health, key, GateHoldKind.Range, 10, 90, cadence: GateCadence.Step);
        Assert.Equal(10, _fake.Holds[2].Lo.I);
        Assert.Equal(90, _fake.Holds[2].Hi.I);
        Assert.Equal((uint)GateCadence.Step, _fake.Holds[2].Cadence);
        Assert.True(max.Release(GateRemoval.Revert));
        Assert.False(max.Release());  // once
        Assert.Equal((uint)GateRemoval.Revert, _fake.Released[^1].Removal);
        range.Dispose();
    }

    [Fact]
    public void ReadsConvertAndAStringFieldReadsJson()
    {
        var key = GateKey.Of(new EntityId(9));
        var w = Gate.Write(Health, key, 1);  // resolve the field
        Assert.True(w.Ok, $"error diag: write {w.Reason}");
        _fake.Values[(Health.Handle, 9, 0)] = new GateNative.Value { Type = GateNative.CvInt, I = 250, F = 250 };
        int read = -1;
        try { read = Gate.Read(Health, key); } catch (Exception e) { Assert.Fail($"error diag: read threw {e.GetType().Name}: {e.Message} (handle {Health.Handle})"); }
        Assert.True(read == 250, $"error diag: read {read}");
        // every scalar type reads its own type (a ?: chain once boxed them all as double)
        Assert.Equal(250L, Gate.Read(new GateField<long>("creatureState", "health"), key));
        Assert.Equal(250u, Gate.Read(new GateField<uint>("creatureState", "health"), key));
        Assert.Equal(250.0, Gate.Read(new GateField<double>("creatureState", "health"), key));
        Assert.Equal(250f, Gate.Read(new GateField<float>("creatureState", "health"), key));
        Assert.True(Gate.Read(new GateField<bool>("creatureState", "health"), key));
        Assert.Throws<KilnUnavailableException>(() => Gate.Read(Health, GateKey.Of(new EntityId(10))));
        var weather = new GateField<string>("worldState", "weather");
        var text = Gate.Read(weather, GateKey.World);
        Assert.True(text == "{\"ref\": \"worldState[world].weather\"}", $"error diag: json {text}");
        var t = Gate.Write(weather, GateKey.World, "\"rain\"");
        Assert.True(t.Ok, $"error diag: json write {t.Reason}");
        Assert.True(_fake.Writes[^1].Json == "\"rain\"" && _fake.Writes[^1].Value.Type == GateNative.CvNone,
            $"error diag: json write args {_fake.Writes[^1].Json} {_fake.Writes[^1].Value.Type}");
    }

    // frame.ai.target (0.2.0-dev.32.2): an entity id field, None for 0, through the ordinary backend
    [Fact]
    public void AnEntityIdFieldConvertsAsAnInteger()
    {
        var v = GateValues.To(new EntityId(4711));
        Assert.Equal(GateNative.CvInt, v.Type);
        Assert.Equal(4711, v.I);
        Assert.Equal(new EntityId(4711), GateValues.From<EntityId>(new GateNative.Value { Type = GateNative.CvInt, I = 4711, F = 4711 }));
        Assert.Equal(EntityId.None, GateValues.From<EntityId>(new GateNative.Value { Type = GateNative.CvInt }));
        Assert.Equal(new EntityId(uint.MaxValue), GateValues.From<EntityId>(new GateNative.Value { Type = GateNative.CvInt, I = uint.MaxValue }));
        Assert.Equal(new EntityId(12), GateValues.From<EntityId>(new GateNative.Value { Type = GateNative.CvFloat, F = 12.0 }));
        Assert.Throws<OverflowException>(() => GateValues.From<EntityId>(new GateNative.Value { Type = GateNative.CvInt, I = -1 }));
        Assert.Throws<OverflowException>(() => GateValues.From<EntityId>(new GateNative.Value { Type = GateNative.CvInt, I = 1L << 32 }));
        Assert.True(GateValues.Supported(typeof(EntityId)));
        Assert.Contains("EntityId", Assert.Throws<ArgumentException>(() => new GateField<Guid>("frame", "x")).Message);
    }

    [Fact]
    public void TheAiTargetFieldIsAFrameFieldOfAnEntity()
    {
        var key = GateKey.Of(new EntityId(12));
        Assert.Equal("frame[e:12].ai.target", FrameState.Ai.Target.RefOf(key));
        Assert.Equal("frame[e:12.3].ai.target", FrameState.Ai.Target.RefOf(GateKey.Of(new EntityRef(new EntityId(12), 3))));
        Assert.Equal(GateSpace.Frame, FrameState.Ai.Target.Space);
        Assert.Equal("frame", FrameState.Ai.Target.Registry);
        Assert.Equal("frame.ai.target", FrameState.Ai.Target.ToString());
    }

    [Fact]
    public void TheAiTargetWritesHoldsReleasesAndReadsUnderTheCallingMod()
    {
        var key = GateKey.Of(new EntityId(12));
        var w = Gate.Write(FrameState.Ai.Target, key, new EntityId(200), source: "my mod's pick");
        Assert.True(w.Ok, w.Reason);
        var args = _fake.Writes[^1];
        Assert.Equal(0x501ul, _fake.LastOwner);  // the calling mod's owner, not a service's
        Assert.Equal((uint)GateOp.Set, args.Op);
        Assert.Equal(GateNative.CvInt, args.Value.Type);
        Assert.Equal(200, args.Value.I);
        Assert.Null(args.Json);
        Assert.Equal("my mod's pick", args.Source);
        Assert.True(Gate.Write(FrameState.Ai.Target, key, EntityId.None).Ok);
        Assert.Equal(GateNative.CvInt, _fake.Writes[^1].Value.Type);
        Assert.Equal(0, _fake.Writes[^1].Value.I);  // None is 0, never "no value"
        using (var pin = Gate.Hold(FrameState.Ai.Target, key, GateHoldKind.Pin, new EntityId(300), removal: GateRemoval.Keep))
        {
            Assert.True(pin.Ok, pin.Reason);
            var h = _fake.Holds[^1];
            Assert.Equal((uint)GateHoldKind.Pin, h.Kind);
            Assert.Equal(300, h.Lo.I);
            Assert.Equal(300, h.Hi.I);
            Assert.Equal(GateNative.CvInt, h.Lo.Type);
            Assert.Equal((uint)GateRemoval.Keep, h.Removal);
        }
        Assert.Single(_fake.Released);
        _fake.Values[(FrameState.Ai.Target.Handle, 12, 0)] = new GateNative.Value { Type = GateNative.CvInt, I = 300, F = 300 };
        Assert.Equal(new EntityId(300), Gate.Read(FrameState.Ai.Target, key));
        _fake.Values[(FrameState.Ai.Target.Handle, 12, 0)] = new GateNative.Value { Type = GateNative.CvInt };
        Assert.True(Gate.Read(FrameState.Ai.Target, key).IsNone);
    }

    [Fact]
    public void QueueFullCommitCanRetryOrAbort()
    {
        using var txn = Gate.Begin();
        _fake.TxnCommitRc = 5;
        Assert.False(txn.Commit().Ok);
        _fake.TxnCommitRc = 0;
        Assert.True(txn.Commit().Ok);
        using (var second = Gate.Begin())
        {
            _fake.TxnCommitRc = 5;
            Assert.False(second.Commit().Ok);
        }
        Assert.Equal(9001ul, _fake.Aborted);
    }

    [Fact]
    public void ActionsTransactionsReportsAndRaw()
    {
        var a = Gate.Act(new GateAction("inventoryState[h:c:01.2].give", "{\"item\": \"game:wood\", \"count\": 4}"));
        Assert.True(a.Ok);
        Assert.Equal(GateNative.Action, _fake.Writes[^1].Kind);
        Assert.Equal("inventoryState[h:c:01.2].give", _fake.Writes[^1].Ref);
        using (var txn = Gate.Begin())
        {
            Assert.True(txn.Write(Health, GateKey.World, 3).Ok);
            Assert.Equal(9001ul, _fake.Writes[^1].Txn);
            var c = txn.Commit();
            Assert.Equal(9002ul, c.Ticket);
            Assert.False(txn.Write(Health, GateKey.World, 4).Ok);  // over
        }
        Assert.Equal(0ul, _fake.Aborted);  // committed: nothing to abort
        using (var aborted = Gate.Begin()) aborted.Write(Health, GateKey.World, 3);
        Assert.Equal(9001ul, _fake.Aborted);
        Assert.Equal("{\"gate\": 1}", Gate.Report().Json);
        Assert.Equal("{\"field\": \"creatureState[e:1].health\"}", Gate.Journal(Health, GateKey.Of(new EntityId(1))));
        Span<byte> bytes = stackalloc byte[4];
        Assert.True(GateRaw.Read(new GateRawRef("sym:GameState+0x18:4"), bytes));
        Assert.Equal(0xab, bytes[0]);
        var raw = GateRaw.Write(new GateRawRef("addr:0x1000:2"), [1, 2]);
        Assert.True(raw.Ok);
        Assert.Equal(GateNative.RawWrite, _fake.Writes[^1].Kind);
        Assert.Equal(0x0201, _fake.Writes[^1].Value.I);
        Assert.Equal("raw[addr:0x1000:2]", _fake.Writes[^1].Ref);
    }

    [Fact]
    public void AFrameLeaseReadsWithoutCopies()
    {
        using (var frame = Gate.Frame())
        {
            Assert.Equal(42ul, frame.Step);
            ref readonly var v = ref frame.Read<int>(new EntityId(5), 0xabc);
            Assert.Equal(0x12345678, v);
            Assert.Equal(9u, frame.ReadsLeft);
            Assert.True(frame.Component(EntityId.None, 0xabc).IsEmpty);
        }
        Assert.True(_fake.Closed);
        // review of G10: a lease asked off the world's thread says so (kiln.gate answers KILN_ERR_WRONG_THREAD, 4)
        var off = Assert.Throws<KilnUnavailableException>(() => { using var f = Gate.Frame(WorldKind.Prediction); });
        Assert.Contains("gate:wrong_thread", off.Message);
    }

    [Fact]
    public void UnresolvedTransactionMemberReachesTransactionAdmission()
    {
        using var txn = Gate.Begin();
        txn.Write(Health, GateKey.World, 3);
        txn.Write(new GateField<int>("nope", "missing"), GateKey.World, 9);
        Assert.Equal("nope[world].missing", _fake.Writes[^1].Ref);
        Assert.Equal(9001ul, _fake.Writes[^1].Txn);
    }

    // review of G2 (G1a's review: "treat buffer too small from begin or a write into a transaction as the transaction bound"):
    // kiln.gate answers KILN_ERR_BUFFER_TOO_SMALL at txn_begin past 64 open transactions of the mod and at a write into one past
    // 4,096 writes; neither is the world's queue
    [Fact]
    public void TheTransactionBoundIsNamedAsSuch()
    {
        _fake.TxnBeginRc = 5;
        var refused = Gate.Begin();
        Assert.True(refused.Reason?.StartsWith("gate:txn", StringComparison.Ordinal) == true, $"begin: {refused.Reason}");
        Assert.Contains("64", refused.Reason);
        _fake.TxnBeginRc = 0;
        using var txn = Gate.Begin();
        Assert.Null(txn.Reason);
        _fake.WriteRc = 5;
        var full = txn.Write(Health, GateKey.World, 3);
        Assert.False(full.Ok);
        Assert.True(full.Reason?.StartsWith("gate:txn", StringComparison.Ordinal) == true, $"write: {full.Reason}");
        Assert.Contains("4,096", full.Reason);
        _fake.WriteRc = 2;  // the transaction is not the mod's or is over (committed, aborted)
        Assert.StartsWith("gate:txn", txn.Write(Health, GateKey.World, 4).Reason);
        _fake.WriteRc = 5;  // outside a transaction it stays the queue's bound
        Assert.StartsWith("gate:queue_full", Gate.Write(Health, GateKey.World, 5).Reason);
    }

    // review of G2: a hold past the mod's hold limit is refused KILN_ERR_BUFFER_TOO_SMALL with a ticket whose reason is
    // gate:hold_limit; Kiln.Gate said gate:queue_full
    [Fact]
    public void AHoldPastTheHoldLimitSaysSo()
    {
        _fake.HoldRc = 5;
        _fake.HoldReason = "gate:hold_limit: too many holds";
        var h = Gate.Hold(Health, GateKey.World, GateHoldKind.Pin, 1);
        Assert.False(h.Ok);
        Assert.True(h.Reason?.StartsWith("gate:hold_limit", StringComparison.Ordinal) == true, $"hold: {h.Reason}");
        _fake.HoldReason = null;  // no ticket: the world's queue was full
        Assert.StartsWith("gate:queue_full", Gate.Hold(Health, GateKey.World, GateHoldKind.Pin, 1).Reason);
    }

    // the core names its reason on the ticket of every hold it refuses; Kiln.Gate read it for rc 5 alone and said
    // "gate:refused: the hold was refused (rc 3)" for the rest
    [Theory]
    [InlineData(3, "gate:unproven: no lab proof of this field on this game build yet")]
    [InlineData(3, "gate:read_only: healthMax cannot be held")]
    [InlineData(2, "gate:no_key: creatureState has no e:99")]
    [InlineData(1, "gate:range: health takes 0..1000000")]
    public void ARefusedHoldSaysTheGatesReason(int rc, string reason)
    {
        _fake.HoldRc = rc;
        _fake.HoldReason = reason;
        var h = Gate.Hold(Health, GateKey.World, GateHoldKind.Pin, 1);
        Assert.False(h.Ok);
        Assert.Equal(reason, h.Reason);
        Assert.Equal((GateOutcome.Refused, reason), (h.Ticket.Poll().Outcome, h.Ticket.Poll().Reason));
        Assert.Equal(1, _fake.ResultReads);
    }

    // no ticket, no text, a result that is not final yet or not kept: the return code's own text, at once
    [Fact]
    public void ARefusedHoldWithoutTheGatesReasonSaysTheReturnCode()
    {
        _fake.HoldRc = 3;
        string? Refused() => Gate.Hold(Health, GateKey.World, GateHoldKind.Pin, 1).Reason;
        const string byCode = "gate:refused: the hold was refused (rc 3)";
        Assert.Equal(byCode, Refused());  // no ticket
        _fake.HoldReason = "";
        Assert.Equal(byCode, Refused());
        _fake.HoldReason = "gate:later: not the answer yet";
        foreach (var open in new GateOutcome?[] { GateOutcome.Queued, GateOutcome.Pending, null })
        {
            _fake.HoldOutcome = open;
            Assert.Equal(byCode, Refused());
        }
    }

    // kiln.gate keeps a final result for two reads, and both are the mod's
    [Fact]
    public void AHoldThatIsTakenLeavesItsResultToTheMod()
    {
        var h = Gate.Hold(Health, GateKey.World, GateHoldKind.Pin, 1);
        Assert.True(h.Ok);
        Assert.Null(h.Reason);
        Assert.Equal(0, _fake.ResultReads);
        Assert.Equal(GateOutcome.Queued, h.Ticket.Poll().Outcome);
    }

    // review of G2 (G1a's review: "show UNCERTAIN as the binder never answered"): a PENDING write whose binder never answered
    // within the results' keep time ends UNCERTAIN; its result says so even when the core gave no text
    [Fact]
    public void AnUncertainResultSaysTheBinderNeverAnswered()
    {
        _fake.Notices = false;
        var t = Gate.Write(Health, GateKey.World, 2);
        _fake.Results[t.Ticket] = new GateResult(GateOutcome.Uncertain, t.Ticket, 3, default, default, "");
        var r = t.Poll();
        Assert.Equal(GateOutcome.Uncertain, r.Outcome);
        Assert.False(r.Ok);
        Assert.True(r.Reason.StartsWith("gate:no_binder", StringComparison.Ordinal) && r.Reason.Contains("never answered", StringComparison.Ordinal), r.Reason);
        Assert.Equal(r.Reason, ((IKilnResult)r).Reason);
    }

    [Fact]
    public async Task WithoutNoticesTheResultIsPolled()
    {
        _fake.Notices = false;
        var t = Gate.Write(Health, GateKey.World, 2);
        _fake.Results[t.Ticket] = new GateResult(GateOutcome.Applied, t.Ticket, 3, default, new GateValue(GateValueType.Int, 2, 2), "");
        Assert.Equal(GateOutcome.Applied, t.Poll().Outcome);
        var r = await t.Result.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(r.Ok);
    }

    // Fault 4: ItemState.Gem, ItemState.Dye, LocalPlayer.{Entity,Session,Crosshair.Entity} are released as GateField<int>
    // while carrying 32-bit unsigned ids (0..uint.MaxValue). From<int> returns 2^31..2^32-1 as the same 32 bits without
    // throwing OverflowException, still throwing outside [int.MinValue, uint.MaxValue].
    [Theory]
    [InlineData(0L, 0u)]
    [InlineData(2147483647L, 2147483647u)]
    [InlineData(2147483648L, 0x80000000u)]
    [InlineData(0xDEADBEEFL, 0xDEADBEEFu)]
    [InlineData(4294967295L, 0xFFFFFFFFu)]
    public void FromIntReadsUnsigned32BitIdsAsSameBits(long nativeValue, uint expectedBits)
    {
        var v = new GateNative.Value { Type = GateNative.CvInt, I = nativeValue, F = nativeValue };
        var read = GateValues.From<int>(v);
        Assert.Equal(expectedBits, unchecked((uint)read));
    }

    [Theory]
    [InlineData(-1L, -1)]
    [InlineData(-2147483648L, int.MinValue)]
    public void FromIntKeepsSignedNegativeInts(long nativeValue, int expected)
    {
        var v = new GateNative.Value { Type = GateNative.CvInt, I = nativeValue, F = nativeValue };
        Assert.Equal(expected, GateValues.From<int>(v));
    }

    [Theory]
    [InlineData(4294967296L)]
    [InlineData(-2147483649L)]
    public void FromIntStillThrowsOutsideSignedAndUnsigned32BitRange(long nativeValue)
    {
        var v = new GateNative.Value { Type = GateNative.CvInt, I = nativeValue, F = nativeValue };
        Assert.Throws<OverflowException>(() => GateValues.From<int>(v));
    }

    [Fact]
    public void Unsigned32BitIntFieldsReadAndWriteHighBitIds()
    {
        var key = GateKey.Of(new EntityId(7));
        const uint highId = 0xCAFEBABEu;
        int signedBits = unchecked((int)highId);

        foreach (var field in new[] { ItemState.Gem, ItemState.Dye, LocalPlayer.Entity, LocalPlayer.Session, LocalPlayer.Crosshair.Entity })
        {
            _fake.Writes.Clear();
            var t = Gate.Write(field, key, signedBits);
            Assert.True(t.Ok, $"{field}: {t.Reason}");
            Assert.Single(_fake.Writes);
            Assert.Equal((long)highId, _fake.Writes[0].Value.I);

            // Relative Add keeps negative delta as signed int
            _fake.Writes.Clear();
            var ta = Gate.Write(field, key, -5, GateOp.Add);
            Assert.True(ta.Ok, $"{field} add: {ta.Reason}");
            Assert.Equal(-5L, _fake.Writes[0].Value.I);

            // Read round-trips the high-bit unsigned value back as the same 32 bits
            var handle = _fake.Writes[0].Field;
            _fake.Values[(handle, key.A, key.B)] = new GateNative.Value { Type = GateNative.CvInt, I = highId, F = highId };
            Assert.Equal(highId, unchecked((uint)Gate.Read(field, key)));
        }

        // Normal signed/small-max fields keep negative ints as negative
        _fake.Writes.Clear();
        Gate.Write(Health, key, -1);
        Assert.Equal(-1L, _fake.Writes[0].Value.I);
        _fake.Writes.Clear();
        Gate.Write(CharacterState.SkillPoints, key, -1);
        Assert.Equal(-1L, _fake.Writes[0].Value.I);
    }

    // Fault 3: Gate.Hold on an enum field (CreatureState.Faction) accepts enum names with or without JSON quotes;
    // unknown names are refused with valid names in the reason, and non-enum string fields stay refused.
    [Fact]
    public void EnumFieldHoldAcceptsNameAndRefusesUnknownOrNonEnumString()
    {
        var key = GateKey.Of(new EntityId(12));

        var h1 = Gate.Hold(CreatureState.Faction, key, GateHoldKind.Pin, "vukah");
        Assert.True(h1.Ok, h1.Reason);
        Assert.Single(_fake.Holds);
        Assert.Equal(3L, _fake.Holds[0].Lo.I);
        Assert.Equal(3L, _fake.Holds[0].Hi.I);
        Assert.Equal(new GateValue(GateValueType.Int, 3, 3), h1.Value);

        var h2 = Gate.Hold(CreatureState.Faction, key, GateHoldKind.Pin, "\"scavenger\"");
        Assert.True(h2.Ok, h2.Reason);
        Assert.Equal(2, _fake.Holds.Count);
        Assert.Equal(4L, _fake.Holds[1].Lo.I);

        var bad = Gate.Hold(CreatureState.Faction, key, GateHoldKind.Pin, "notafaction");
        Assert.False(bad.Ok);
        Assert.Contains("vukah", bad.Reason ?? "", StringComparison.Ordinal);
        Assert.Equal(2, _fake.Holds.Count);

        var listHold = Gate.Hold(CharacterState.Nodes, GateKey.Character(1, 2), GateHoldKind.Pin, "[1]");
        Assert.False(listHold.Ok);
        Assert.Contains("a hold takes a number or true/false", listHold.Reason ?? "", StringComparison.Ordinal);

        // Valid JSON unicode escape works; invalid JSON escape, unclosed quote, quoted unknown and empty text give clean errors
        var escaped = Gate.Hold(CreatureState.Faction, key, GateHoldKind.Pin, "\"\\u0076ukah\"");
        Assert.True(escaped.Ok, escaped.Reason);
        Assert.Equal(3L, _fake.Holds[2].Lo.I);

        var badEscape = Gate.Hold(CreatureState.Faction, key, GateHoldKind.Pin, "\"\\vukah\"");
        Assert.False(badEscape.Ok);
        Assert.Contains("vukah", badEscape.Reason ?? "", StringComparison.Ordinal);

        var badQuoted = Gate.Hold(CreatureState.Faction, key, GateHoldKind.Pin, "\"bogus\"");
        Assert.False(badQuoted.Ok);
        Assert.Contains("unknown value \"bogus\"", badQuoted.Reason ?? "", StringComparison.Ordinal);
        Assert.DoesNotContain("\"\"bogus\"\"", badQuoted.Reason ?? "", StringComparison.Ordinal);

        var empty = Gate.Hold(CreatureState.Faction, key, GateHoldKind.Pin, "   ");
        Assert.False(empty.Ok);
        Assert.Contains("expected one of:", empty.Reason ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public void Unsigned32BitIntFieldsHoldAndCastCompileAtAllBoundaries()
    {
        var key = GateKey.Of(new EntityId(8));
        uint[] boundaries = [0u, int.MaxValue, 0x80000000u, uint.MaxValue];
        foreach (var id in boundaries)
        {
            int raw = unchecked((int)id);
            _fake.Writes.Clear();
            var tw = Gate.Write(ItemState.Dye, key, raw);
            Assert.True(tw.Ok, tw.Reason);
            Assert.Equal((long)id, _fake.Writes[0].Value.I);

            var handle = _fake.Writes[0].Field;
            _fake.Values[(handle, key.A, key.B)] = new GateNative.Value { Type = GateNative.CvInt, I = id, F = id };
            int value = Gate.Read(ItemState.Dye, key);
            // Docs' exact cast advice: (uint)value
            uint roundTripped = (uint)value;
            Assert.Equal(id, roundTripped);
        }

        // Hold and HoldRange on an unsigned 32-bit GateField<int> preserve unsigned 32-bit ordering
        _fake.Holds.Clear();
        var hr = Gate.HoldRange(ItemState.Dye, key, unchecked((int)0x80000000u), unchecked((int)uint.MaxValue));
        Assert.True(hr.Ok, hr.Reason);
        Assert.Single(_fake.Holds);
        Assert.Equal(0x80000000L, _fake.Holds[0].Lo.I);
        Assert.Equal((long)uint.MaxValue, _fake.Holds[0].Hi.I);
        Assert.Equal(0x80000000L, hr.Value.Integer);
        Assert.Equal((long)uint.MaxValue, hr.Max.Integer);
    }
}
