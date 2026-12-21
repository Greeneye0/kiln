// SPDX-License-Identifier: MIT
// Paid changes (kiln#248): one exact cost and instance data changes on one item, through the real store (its generations on
// disk, a restart reading them back) and the real ItemCosts over a made-up kiln.item_costs table that keeps closed request
// ids as the native one does. The fake table moves no items: what is tested is which receipts, intents and changes each
// generation holds and what a load decides from them. Not tested here: the game's own debit (native costs_test.cpp, and the
// lab runs of ItemCosts), a real client's character file.
using System.Text.Json.Nodes;
using Xunit;
using static Kiln.InstanceHarness;

namespace Kiln;

[Collection("instance data")]
public sealed unsafe class PaidChangesTests : IDisposable
{
    private const uint Bait = 0xabcd;
    private static readonly InstanceFields Sword = Rec.Of(Rec.Sword, level: 5);
    private readonly InstanceHarness _h = new();
    private readonly List<KilnEvent> _costEvents = [];
    private readonly List<KilnEvent> _events = [];
    private readonly List<IDisposable> _subs = [];
    private Table _table = new();
    private EntityId _player, _away;

    /// <summary>kiln.item_costs as the native table keeps it: held receipts, closed ids with their fingerprint, export, import.</summary>
    private sealed class Table : ItemCosts.ITable
    {
        public readonly List<ItemCostsNative.SelectedCost> Submitted = [];
        public readonly Dictionary<ulong, (ItemCostsNative.SelectedCost Cost, ItemCostsNative.CostResult Result)> Held = new();
        public readonly Dictionary<(ulong, ulong), (ulong Fp, uint State, uint Kind, ulong World, bool Restored)> Closed = new();
        public readonly List<(ulong, ulong)> Order = [];
        public ulong NextTicket = 100, Epoch = 5;

        public bool Durable => true;

        private static ulong Fp(in ItemCostsNative.SelectedCost c) => ItemCostsNative.Fingerprint(c.Kind, c.Item, c.Amount, c.AllowBreak);

        public int Submit(in ItemCostsNative.SelectedCost c, out ulong ticket)
        {
            ticket = 0;
            var key = (c.RequestLo, c.RequestHi);
            foreach (var (t, h) in Held)
                if ((h.Cost.RequestLo, h.Cost.RequestHi) == key)
                {
                    ticket = t;
                    return ItemCostsNative.Ok;
                }
            if (Closed.TryGetValue(key, out var closed)) return closed.Fp == Fp(c) ? ItemCostsNative.RequestClosed : ItemCostsNative.RequestConflict;
            ticket = NextTicket++;
            Submitted.Add(c);
            Held[ticket] = (c, new ItemCostsNative.CostResult { Size = (uint)sizeof(ItemCostsNative.CostResult), State = ItemCostsNative.Queued, Ticket = ticket, Kind = c.Kind, Item = c.Item, WorldEpoch = c.WorldEpoch });
            return ItemCostsNative.Ok;
        }

        public int Peek(ulong ticket, out ItemCostsNative.CostResult r)
        {
            r = default;
            if (!Held.TryGetValue(ticket, out var h)) return ItemCostsNative.NotFound;
            r = h.Result;
            return ItemCostsNative.Ok;
        }

        public int Acknowledge(ulong ticket)
        {
            if (!Held.TryGetValue(ticket, out var h) || h.Result.State == ItemCostsNative.Queued) return ItemCostsNative.InvalidArgument;
            Held.Remove(ticket);
            Closed[(h.Cost.RequestLo, h.Cost.RequestHi)] = (Fp(h.Cost), h.Result.State, h.Cost.Kind, h.Cost.WorldEpoch, false);
            Order.Add((h.Cost.RequestLo, h.Cost.RequestHi));
            return ItemCostsNative.Ok;
        }

        public bool Status(out ItemCostsNative.Status s)
        {
            s = new ItemCostsNative.Status { Size = (uint)sizeof(ItemCostsNative.Status), Stacks = 1, Wear = 1, WorldEpoch = Epoch };
            return true;
        }

        public int ExportSettled(ulong world, out ItemCostsNative.CostSettled[] entries)
        {
            var list = new List<ItemCostsNative.CostSettled>();
            foreach (var k in Order)
                if (Closed.TryGetValue(k, out var c) && (c.Restored || c.World == world))
                    list.Add(new ItemCostsNative.CostSettled
                    {
                        Size = (uint)sizeof(ItemCostsNative.CostSettled), State = c.State, Kind = c.Kind, Flags = c.Restored ? ItemCostsNative.SettledRestored : 0,
                        RequestLo = k.Item1, RequestHi = k.Item2, Fingerprint = c.Fp, WorldEpoch = c.Restored ? 0 : c.World,
                    });
            foreach (var (_, h) in Held.OrderBy(kv => kv.Key))
                if (h.Cost.WorldEpoch == world)
                    list.Add(new ItemCostsNative.CostSettled
                    {
                        Size = (uint)sizeof(ItemCostsNative.CostSettled), State = h.Result.State, Kind = h.Cost.Kind, Flags = ItemCostsNative.SettledHeld,
                        RequestLo = h.Cost.RequestLo, RequestHi = h.Cost.RequestHi, Fingerprint = Fp(h.Cost), WorldEpoch = world,
                    });
            entries = [.. list];
            return ItemCostsNative.Ok;
        }

        public int ImportSettled(ReadOnlySpan<ItemCostsNative.CostSettled> entries)
        {
            foreach (var k in Closed.Where(kv => kv.Value.Restored).Select(kv => kv.Key).ToList()) Closed.Remove(k);
            Order.RemoveAll(k => !Closed.ContainsKey(k));
            var add = new List<(ulong, ulong)>();
            foreach (var e in entries)
            {
                var k = (e.RequestLo, e.RequestHi);
                if (Closed.ContainsKey(k)) continue;
                Closed[k] = (e.Fingerprint, e.State, e.Kind, 0, true);
                add.Add(k);
            }
            Order.InsertRange(0, add);
            return ItemCostsNative.Ok;
        }

        public void Settle(Guid id, uint state, uint taken = 0)
        {
            var (lo, hi) = ItemCosts.Halves(id);
            var (t, (c, r)) = Held.Single(kv => kv.Value.Cost.RequestLo == lo && kv.Value.Cost.RequestHi == hi);
            r.State = state;
            r.QuantityTaken = taken;
            r.Refusal = state == ItemCostsNative.Refused ? 1u : 0;
            r.Step = 42;
            var why = state == ItemCostsNative.Refused ? "the slot holds 1 now"u8 : state == ItemCostsNative.Uncertain ? "the game's take faulted"u8 : ""u8;
            for (var i = 0; i < why.Length; i++) r.Reason[i] = why[i];
            Held[t] = (c, r);
        }
    }

    private sealed class NoTick : IDisposable
    {
        public void Dispose() { }
    }

    public PaidChangesTests()
    {
        Boot(new Table());
        _subs.Add(Events.On<PaidChangeRecoveredEvent>(_events.Add));
        _subs.Add(Events.On<InstanceDataChangedEvent>(_events.Add));
    }

    public void Dispose()
    {
        foreach (var s in _subs) s.Dispose();
        ItemCosts.Runtime.Reset();
        PaidChanges.ResetForTests();
        PaidChanges.Wire();
        _h.Dispose();
    }

    /// <summary>A process: ItemCosts' and PaidChanges' memory empty, this native table.</summary>
    private void Boot(Table table)
    {
        ItemCosts.Runtime.Reset();
        PaidChanges.ResetForTests();
        _table = table;
        ItemCosts.Runtime.Table = table;
        ItemCosts.Runtime.StacksOn = () => true;
        ItemCosts.Runtime.WearOn = () => true;
        ItemCosts.Runtime.Sink = _costEvents.Add;
        ItemCosts.Runtime.SessionOf = e => e == _player ? (true, true, 0x99ul) : e == _away ? (true, false, 0ul) : (false, false, 0ul);
        ItemCosts.Runtime.Alive = _ => true;
        ItemCosts.Runtime.AddTick = (_, _) => new NoTick();
        PaidChanges.Wire();
    }

    /// <summary>The server restarts on the world file of <paramref name="revision"/>: a new process, a new native table (another
    /// world epoch), the game's items back with new ids, the first tick matched.</summary>
    private DataMatch Restart(uint revision)
    {
        var snapshot = _h.World.SaveGame();
        Boot(new Table { Epoch = _table.Epoch + 4 });
        _player = default;
        var match = _h.Restart(revision, FakeInstanceWorld.Load(snapshot));
        PaidChanges.Flush();
        return match;
    }

    private ItemInstanceRef SwordNow => _h.World.At(_h.World.HolderAt(ChestTemplate, A), 3);

    private EntityId Stock => _h.World.HolderAt(ChestTemplate, B);

    private static ItemSelection Stack(EntityId holder, int count = 30) => new(new EntityRef(holder, 0), SlotId.Of(holder, 1), new ItemId(Bait), count, ItemInstanceRef.None);

    private InstanceChanges Paid(int count) => new InstanceChanges().Set(_h.Kills, new Kills { Count = count, Tag = "paid" });

    private Task<PaidChangeResult> Apply(ItemSelection cost, Guid id, ItemInstanceRef target, InstanceChanges changes, int amount = 2) =>
        TestMods.As(_h.Mod, () => PaidChanges.Apply(cost, amount, id, target, changes));

    /// <summary>A chest with the sword (A, slot 3) and a chest with the bait that pays (B).</summary>
    private ItemInstanceRef World()
    {
        var a = _h.World.Chest(ChestTemplate, A);
        _h.World.Chest(ChestTemplate, B);
        return _h.World.Give(a, 3, Sword);
    }

    private static bool HasIntent(InstanceValues v) => v.ByMod.ContainsKey(InstanceStore.PaidOwner);

    [Fact]
    public void A_paid_change_applies_every_change_once_in_the_tick_its_cost_commits()
    {
        var sword = World();
        _h.Tag(sword, 1);
        _events.Clear();
        var id = Guid.NewGuid();
        var changes = new InstanceChanges().Set(_h.Kills, new Kills { Count = 7, Tag = "paid" }).Set(_h.Declare<Note>("note"), new Note { Text = "blessed" });
        var task = Apply(Stack(Stock), id, sword, changes);
        Assert.False(task.IsCompleted);
        Assert.Equal(1, _h.Count(sword));  // nothing changes before the cost is taken
        Assert.True(HasIntent(Store.Instances.LiveOf(sword)!.Values));  // the intent is on the item's record before the submit
        Assert.Equal(PaidChangeState.Pending, PaidChanges.Find(id)!.State);
        var c = Assert.Single(_table.Submitted);
        Assert.Equal((ItemCostsNative.StackTake, 2u, Bait), (c.Kind, c.Amount, c.Item));

        _table.Settle(id, ItemCostsNative.Committed, taken: 2);
        ItemCosts.Runtime.Pump();
        var r = task.Result;
        Assert.Equal((PaidChangeState.Applied, true, PaidChangeRefusal.None, (string?)null), (r.State, r.Ok, r.Refusal, r.Reason));
        Assert.True(r.Cost!.Committed);
        Assert.Equal(2, r.Cost.Taken);
        Assert.Equal(sword, r.Target);
        Assert.Equal(new[] { "sword-mod:kills", "sword-mod:note" }, r.Keys);
        Assert.False(string.IsNullOrEmpty(r.DisplayName));
        Assert.Equal(7, _h.Count(sword));
        Assert.Equal("blessed", TestMods.As(_h.Mod, () => sword.Get(_h.Declare<Note>("note")).Text));
        Assert.False(HasIntent(Store.Instances.LiveOf(sword)!.Values));
        Assert.Equal(2, _events.OfType<InstanceDataChangedEvent>().Count());
        Assert.DoesNotContain(_events.OfType<InstanceDataChangedEvent>(), e => e.Mod == InstanceStore.PaidOwner);

        // the same call again: the same result, never a second debit
        var again = Apply(Stack(Stock), id, sword, new InstanceChanges().Set(_h.Kills, new Kills { Count = 7, Tag = "paid" }).Set(_h.Declare<Note>("note"), new Note { Text = "blessed" }));
        Assert.Same(r, again.Result);
        Assert.Single(_table.Submitted);

        _h.Save(1);
        Assert.Contains(PaidChanges.Scope, _h.Scopes(1));
        Assert.DoesNotContain(InstanceStore.WorldPrefix + InstanceStore.PaidOwner, _h.Scopes(1));  // no intent left in the save
    }

    [Fact]
    public void A_retry_after_a_restart_is_answered_from_the_save_and_never_pays_twice()
    {
        var id = Guid.NewGuid();
        var sword = World();
        var task = Apply(Stack(Stock), id, sword, Paid(7));
        _table.Settle(id, ItemCostsNative.Committed, taken: 2);
        ItemCosts.Runtime.Pump();
        var before = task.Result;
        _h.Save(1);

        Assert.Equal(DataMatch.Exact, Restart(1));
        Assert.Equal(7, _h.Count(SwordNow));
        // the mod asks again, with this session's refs
        var again = Apply(Stack(Stock), id, SwordNow, Paid(7)).Result;
        Assert.Equal((PaidChangeState.Applied, before.Mod), (again.State, again.Mod));
        Assert.Equal(before.Keys, again.Keys);
        Assert.Equal(before.Cost, again.Cost);  // the receipt of before the restart
        Assert.Empty(_table.Submitted);
        Assert.Equal(7, _h.Count(SwordNow));
        Assert.Equal(PaidChangeState.Applied, PaidChanges.Find(id)!.State);
        // other changes under the same id: a conflict, nothing paid
        var other = Apply(Stack(Stock), id, SwordNow, Paid(8)).Result;
        Assert.Equal((PaidChangeState.Refused, PaidChangeRefusal.RequestConflict), (other.State, other.Refusal));
        // the plain cost under that id is the same receipt (ItemCosts' restored one), not a debit
        Assert.Equal(before.Cost, ItemCosts.Take(Stack(Stock), 2, id).Result);
        Assert.Empty(_table.Submitted);

        // and the next save keeps answering it
        _h.Save(2);
        Restart(2);
        Assert.Equal(PaidChangeState.Applied, Apply(Stack(Stock), id, SwordNow, Paid(7)).Result.State);
        Assert.Empty(_table.Submitted);
    }

    [Fact]
    public void A_crash_between_the_commit_and_the_changes_rolls_forward_at_the_load_when_a_world_holder_paid()
    {
        var id = Guid.NewGuid();
        var sword = World();
        var task = Apply(Stack(Stock), id, sword, Paid(7));
        PaidChanges.CrashBeforeApply = true;
        _table.Settle(id, ItemCostsNative.Committed, taken: 2);
        ItemCosts.Runtime.Pump();
        _h.Save(1);  // the generation has the committed receipt and the intent, not the changes
        Assert.False(task.IsCompleted);
        Assert.Contains(InstanceStore.WorldPrefix + InstanceStore.PaidOwner, _h.Scopes(1));

        Assert.Equal(DataMatch.Exact, Restart(1));
        var r = PaidChanges.Find(id)!;
        Assert.Equal((PaidChangeState.Recovered, true), (r.State, r.Ok));
        Assert.True(r.Cost!.Committed);
        Assert.Equal(SwordNow, r.Target);  // its record found the sword again
        Assert.Equal(7, _h.Count(SwordNow));
        Assert.Equal(r, Assert.Single(PaidChanges.Recovered()));
        Assert.Equal(id, Assert.Single(_events.OfType<PaidChangeRecoveredEvent>()).Result.RequestId);
        Assert.DoesNotContain(_h.Of<InstanceDataRestoredEvent>(), e => e.Mod == InstanceStore.PaidOwner);  // Kiln's intent is never told
        Assert.False(HasIntent(Store.Instances.LiveOf(SwordNow)!.Values));
        // the retry: answered, no second debit, no second change
        Assert.Equal(PaidChangeState.Recovered, Apply(Stack(Stock), id, SwordNow, Paid(7)).Result.State);
        Assert.Empty(_table.Submitted);
        _h.Save(2);
        Assert.DoesNotContain(InstanceStore.WorldPrefix + InstanceStore.PaidOwner, _h.Scopes(2));
    }

    private InstanceKey<Kills> Travels()
    {
        _h.Mod.BuiltForApi = new Version(1, 0, 0);
        return _h.Declare<Kills>("travels", new InstanceKeyOptions { Persist = Persist.Carried });
    }

    private InstanceChanges PaidCarried(InstanceKey<Kills> travels, int count) =>
        new InstanceChanges().Set(travels, new Kills { Count = count, Tag = "paid" }).Set(_h.Kills, new Kills { Count = 2 });

    [Fact]
    public void A_carried_key_of_the_mods_own_keeps_its_scope_in_the_intent_through_a_crash_and_the_load_and_is_never_paid_twice()
    {
        InstanceData.CarriedOpen = true;
        try
        {
            var travels = Travels();
            var id = Guid.NewGuid();
            var sword = World();
            Apply(Stack(Stock), id, sword, PaidCarried(travels, 7));
            // the server-only intent says the carried key's scope; a World change's says nothing (as before 1.0.0)
            var intent = JsonNode.Parse(Store.Instances.LiveOf(sword)!.Values.ByMod[InstanceStore.PaidOwner].Values.Single().Json!)!;
            var changes = intent["changes"]!.AsArray().Select(c => c!.AsObject()).ToList();
            Assert.True(changes.Single(c => c["key"]!.GetValue<string>() == "travels")["carried"]!.GetValue<bool>());
            Assert.False(changes.Single(c => c["key"]!.GetValue<string>() == "kills").ContainsKey("carried"));
            PaidChanges.CrashBeforeApply = true;
            _table.Settle(id, ItemCostsNative.Committed, taken: 2);
            ItemCosts.Runtime.Pump();
            _h.Save(1);  // the intent and the committed receipt, not the changes

            Assert.Equal(DataMatch.Exact, Restart(1));
            Assert.Equal(PaidChangeState.Recovered, PaidChanges.Find(id)!.State);
            var values = Store.Instances.LiveOf(SwordNow)!.Values.ByMod[_h.Mod.Info.Id];
            Assert.Equal((true, false), (values["travels"].Carried, values["kills"].Carried));  // each in its own scope
            Assert.Equal(7, TestMods.As(_h.Mod, () => SwordNow.TryGet(travels, out var k) ? k.Count : -1));  // read as Carried
            Assert.Equal(2, _h.Count(SwordNow));
            Assert.False(HasIntent(Store.Instances.LiveOf(SwordNow)!.Values));
            // the replay: answered from the save, never charged again
            Assert.Equal(PaidChangeState.Recovered, Apply(Stack(Stock), id, SwordNow, PaidCarried(travels, 7)).Result.State);
            Assert.Equal(PaidChangeRefusal.RequestConflict, Apply(Stack(Stock), id, SwordNow, PaidCarried(travels, 8)).Result.Refusal);
            Assert.Empty(_table.Submitted);
        }
        finally
        {
            InstanceData.CarriedOpen = null;
        }
    }

    [Fact]
    public void A_paid_change_applies_a_carried_value_as_carried_and_refuses_another_mods_carried_key()
    {
        InstanceData.CarriedOpen = true;
        try
        {
            var travels = Travels();
            var other = TestMods.Create("quiver-mod");
            other.BuiltForApi = new Version(1, 0, 0);
            var quiver = _h.Declare<Kills>("arrows", new InstanceKeyOptions { Persist = Persist.Carried }, other);
            var sword = World();
            var e = Assert.Throws<ArgumentException>(() => { _ = Apply(Stack(Stock), Guid.NewGuid(), sword, new InstanceChanges().Set(quiver, new Kills())); });
            Assert.Contains($"not {_h.Mod.Info.Id}'s own", e.Message);
            Assert.Empty(_table.Submitted);
            var id = Guid.NewGuid();
            var task = Apply(Stack(Stock), id, sword, PaidCarried(travels, 9));
            _table.Settle(id, ItemCostsNative.Committed, taken: 2);
            ItemCosts.Runtime.Pump();
            Assert.Equal(PaidChangeState.Applied, task.Result.State);
            Assert.True(Store.Instances.LiveOf(sword)!.Values.ByMod[_h.Mod.Info.Id]["travels"].Carried);
            Assert.Equal(9, TestMods.As(_h.Mod, () => sword.TryGet(travels, out var k) ? k.Count : -1));
        }
        finally
        {
            InstanceData.CarriedOpen = null;
        }
    }

    // Review 13: an item keeps its Kiln record while it lives, as when a mod removes its last value (InstanceStore.DropEmptied),
    // also when a paid change removes it, or a paid change refused on the emptied item lets go of the data made for its
    // intent. A carried snapshot knows its items by that record: a value set again is on the same item.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CarriedRoundThirteenAnItemAPaidChangeLeavesWithoutDataKeepsItsRecord(bool paidRemoval)
    {
        InstanceData.CarriedOpen = true;
        try
        {
            var travels = Travels();
            var sword = World();
            TestMods.As(_h.Mod, () => sword.Set(travels, new Kills { Count = 7 }));
            var record = Store.Instances.LiveOf(sword)!.RecordId;
            var id = Guid.NewGuid();
            Task<PaidChangeResult> task;
            if (paidRemoval)
            {
                task = Apply(Stack(Stock), id, sword, new InstanceChanges().Remove(travels));
                _table.Settle(id, ItemCostsNative.Committed, taken: 2);
            }
            else
            {
                TestMods.As(_h.Mod, () => sword.Remove(travels));
                task = Apply(Stack(Stock), id, sword, new InstanceChanges().Set(travels, new Kills { Count = 8 }));
                _table.Settle(id, ItemCostsNative.Refused);
            }
            ItemCosts.Runtime.Pump();
            Assert.Equal(paidRemoval ? PaidChangeState.Applied : PaidChangeState.Refused, task.Result.State);
            Assert.Null(Store.Instances.LiveOf(sword));
            TestMods.As(_h.Mod, () => sword.Set(travels, new Kills { Count = 7 }));
            Assert.Equal(record, Store.Instances.LiveOf(sword)!.RecordId);
        }
        finally
        {
            InstanceData.CarriedOpen = null;
        }
    }

    [Fact]
    public void A_carried_change_recovered_on_a_record_waiting_with_its_character_marks_the_values_past_the_last_snapshot()
        => RecoverCarriedForCharacter(serverHeld: false);

    [Fact]
    public void CarriedRoundFiveServerHeldRecoveryNeverMarksThePersonalCopy()
        => RecoverCarriedForCharacter(serverHeld: true);

    private void RecoverCarriedForCharacter(bool serverHeld)
    {
        var status = typeof(ServerCharacters).GetField("_status", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var previous = status.GetValue(null);
        InstanceData.CarriedOpen = true;
        try
        {
            if (serverHeld) status.SetValue(null, new ServerCharactersStatus(true, true, null));
            var travels = Travels();
            var id = Guid.NewGuid();
            var sword = World();
            Apply(Stack(Stock), id, sword, PaidCarried(travels, 7));
            PaidChanges.CrashBeforeApply = true;
            _table.Settle(id, ItemCostsNative.Committed, taken: 2);
            ItemCosts.Runtime.Pump();
            _player = _h.World.Join(Hero);
            _h.World.Move(sword, _player, 3);  // the item went to the player before the save
            _h.Tick();
            _h.Save(1);

            Restart(1);  // the player is not in game: the record waits with the character
            Assert.Equal(PaidChangeState.Recovered, PaidChanges.Find(id)!.State);
            if (serverHeld)
            {
                var holder = Assert.Single(Store.Instances.Holders, h => h.Key.Character == Hero);
                var values = Assert.Single(holder.Records).Values.ByMod[_h.Mod.Info.Id];
                Assert.True(values["travels"].Carried);
                Assert.False(values["kills"].Carried);
                Assert.Empty(_table.Submitted);
                Assert.Null(Store.FindBundle(CarriedStore.Scope(Hero)));
                _h.Save(2);
                Assert.DoesNotContain(_h.Scopes(2), scope => scope.StartsWith(CarriedStore.Prefix, StringComparison.Ordinal));
                return;
            }
            // the player's copy (made before the change) must not silently replace it at the next visit (CarriedDeliveryTests)
            Assert.Contains($"paid change {id} recovered at the load", Store.Carried.RecordOf(Hero).ChangedHere);
        }
        finally
        {
            status.SetValue(null, previous);
            InstanceData.CarriedOpen = null;
        }
    }

    [Fact]
    public void A_crash_after_a_cost_paid_from_a_player_is_uncertain_after_the_load_nothing_applied_and_never_refunded()
    {
        World();
        _player = _h.World.Join(Hero);
        var id = Guid.NewGuid();
        Apply(Stack(_player), id, SwordNow, Paid(7));
        Assert.Equal(0x99ul, Assert.Single(_table.Submitted).CharacterSession);
        PaidChanges.CrashBeforeApply = true;
        _table.Settle(id, ItemCostsNative.Committed, taken: 2);
        ItemCosts.Runtime.Pump();
        _h.Save(1);

        Restart(1);
        var r = PaidChanges.Find(id)!;
        Assert.Equal((PaidChangeState.Uncertain, false), (r.State, r.Ok));
        Assert.Contains("player", r.Reason);
        Assert.True(r.Cost!.Committed);  // what is known of the cost: the receipt as it was
        Assert.Null(_h.Count(SwordNow));  // nothing applied
        Assert.Equal(PaidChangeState.Uncertain, Assert.Single(_events.OfType<PaidChangeRecoveredEvent>()).Result.State);
        var refund = ItemCosts.Refund(r.Cost, Guid.NewGuid(), new EntityRef(Stock, 0)).Result;
        Assert.Equal(CostRefusal.NothingToRefund, refund.Refusal);
        Assert.Empty(_table.Submitted);
    }

    /// <summary>The world loads again in this process (a hosted game's reload), from a save made while the cost waited.</summary>
    private DataMatch Reload(uint revision)
    {
        var match = _h.Restart(revision, FakeInstanceWorld.Load(_h.World.SaveGame()));
        PaidChanges.Flush();
        return match;
    }

    [Fact]
    public void A_world_loaded_again_in_this_process_never_rolls_forward_on_a_receipt_its_save_does_not_have()
    {
        var id = Guid.NewGuid();
        var sword = World();
        _h.Tag(sword, 1);
        var task = Apply(Stack(Stock), id, sword, Paid(7));
        _h.Save(1);  // the cost waits at the game's snapshot: in that world file it never ran
        _table.Settle(id, ItemCostsNative.Committed, taken: 2);
        ItemCosts.Runtime.Pump();
        Assert.True(task.IsCompleted);
        Assert.Equal(PaidChangeState.Applied, task.Result.State);  // in the world that ran on
        Assert.Equal(7, _h.Count(sword));

        Assert.Equal(DataMatch.Exact, Reload(1));
        var r = PaidChanges.Find(id)!;
        Assert.False(r.Ok);
        Assert.NotEqual(PaidChangeState.Recovered, r.State);
        Assert.Equal(1, _h.Count(SwordNow));  // the world that came back has neither the debit nor the change
        Assert.False(HasIntent(Store.Instances.LiveOf(SwordNow)!.Values));
    }

    [Fact]
    public void A_cost_that_settles_after_the_world_loaded_again_never_changes_the_loaded_item()
    {
        var id = Guid.NewGuid();
        var sword = World();
        _h.Tag(sword, 1);
        var task = Apply(Stack(Stock), id, sword, Paid(7));
        _h.Save(1);  // the generation has the intent and the cost waiting

        Reload(1);
        Assert.NotEqual(PaidChangeState.Recovered, PaidChanges.Find(id)!.State);
        _table.Settle(id, ItemCostsNative.Committed, taken: 2);  // the receipt of the world that was, read after the load
        ItemCosts.Runtime.Pump();
        Assert.True(task.IsCompleted);
        var r = task.Result;
        Assert.Equal(PaidChangeState.PaidNotApplied, r.State);
        Assert.True(r.Cost!.Committed);
        Assert.Contains("loaded again", r.Reason);
        Assert.Equal(1, _h.Count(SwordNow));
        Assert.NotEqual(PaidChangeState.Applied, PaidChanges.Find(id)!.State);  // the load's decision stays
    }

    [Fact]
    public void A_copy_of_an_intent_whose_change_was_decided_is_never_decided_again_at_a_load()
    {
        var id = Guid.NewGuid();
        var sword = World();
        _h.Tag(sword, 1);
        Apply(Stack(Stock), id, sword, Paid(7));
        var journal = Store.Instances.CaptureJournal(sword)!;  // Build history keeps the removed item's values, the intent too
        _h.World.Destroy(sword);
        _table.Settle(id, ItemCostsNative.Committed, taken: 2);
        ItemCosts.Runtime.Pump();
        Assert.Equal(PaidChangeState.PaidNotApplied, PaidChanges.Find(id)!.State);  // the mod may refund it now
        var back = _h.World.Give(_h.World.HolderAt(ChestTemplate, A), 3, Sword);
        Assert.Null(Store.Instances.RestoreJournal(journal, back));  // the item is rebuilt with its values of then
        Assert.Equal(1, _h.Count(back));
        _h.Save(1);

        Restart(1);
        Assert.Equal(PaidChangeState.PaidNotApplied, PaidChanges.Find(id)!.State);
        Assert.Equal(1, _h.Count(SwordNow));  // never applied after it was reported paid but not applied
        Assert.Empty(PaidChanges.Recovered());
        Assert.Empty(_events.OfType<PaidChangeRecoveredEvent>());
        Assert.False(HasIntent(Store.Instances.LiveOf(SwordNow)!.Values));
    }

    [Fact]
    public void An_intent_that_does_not_read_is_uncertain_at_the_load_and_never_stops_it()
    {
        var id = Guid.NewGuid();
        var sword = World();
        Apply(Stack(Stock), id, sword, Paid(7));
        PaidChanges.CrashBeforeApply = true;
        _table.Settle(id, ItemCostsNative.Committed, taken: 2);
        ItemCosts.Runtime.Pump();
        // a value a later Kiln wrote, or one damaged by hand: the intent's changes are not where this Kiln reads them
        InstanceStore.PutJson(Store.Instances.LiveOf(sword)!.Values, InstanceStore.PaidOwner, id.ToString("N"), "{\"state\":\"pending\",\"changes\":[{\"key\":1}]}");
        _h.Save(1);

        Assert.Equal(DataMatch.Exact, Restart(1));
        var r = PaidChanges.Find(id)!;
        Assert.Equal(PaidChangeState.Uncertain, r.State);
        Assert.Null(_h.Count(SwordNow));
        Assert.Equal(PaidChangeState.Uncertain, Assert.Single(_events.OfType<PaidChangeRecoveredEvent>()).Result.State);
        Assert.False(HasIntent(Store.Instances.LiveOf(SwordNow)?.Values ?? new InstanceValues()));
    }

    [Fact]
    public void A_refused_cost_changes_nothing_and_leaves_no_intent()
    {
        var sword = World();
        var id = Guid.NewGuid();
        var task = Apply(Stack(Stock), id, sword, Paid(7));
        _table.Settle(id, ItemCostsNative.Refused);
        ItemCosts.Runtime.Pump();
        var r = task.Result;
        Assert.Equal((PaidChangeState.Refused, PaidChangeRefusal.Cost, false), (r.State, r.Refusal, r.Ok));
        Assert.Contains("the slot holds 1 now", r.Reason);
        Assert.Null(_h.Count(sword));
        Assert.Null(Store.Instances.LiveOf(sword));  // made for the intent alone: let go
        _h.Save(1);
        Assert.DoesNotContain(InstanceStore.WorldPrefix + InstanceStore.PaidOwner, _h.Scopes(1));
    }

    [Fact]
    public void An_uncertain_cost_changes_nothing_and_stays_uncertain_across_a_restart()
    {
        var sword = World();
        var id = Guid.NewGuid();
        var task = Apply(Stack(Stock), id, sword, Paid(7));
        _table.Settle(id, ItemCostsNative.Uncertain, taken: 2);
        ItemCosts.Runtime.Pump();
        Assert.Equal(PaidChangeState.Uncertain, task.Result.State);
        Assert.Contains("faulted", task.Result.Reason);
        Assert.Null(_h.Count(sword));
        _h.Save(1);
        Restart(1);
        var again = Apply(Stack(Stock), id, SwordNow, Paid(7)).Result;
        Assert.Equal(PaidChangeState.Uncertain, again.State);
        Assert.Null(_h.Count(SwordNow));
        Assert.Empty(_table.Submitted);
        Assert.Empty(PaidChanges.Recovered());  // settled before the save: nothing to decide at the load
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_cost_still_waiting_at_the_save_is_uncertain_after_an_early_staging_and_never_ran_after_the_snapshot(bool snapshot)
    {
        var id = Guid.NewGuid();
        var sword = World();
        var task = Apply(Stack(Stock), id, sword, Paid(7));
        if (snapshot) _h.Save(1);
        else _h.SaveFirstStagingOnly(1);
        Assert.False(task.IsCompleted);

        Restart(1);
        var r = PaidChanges.Find(id)!;
        if (snapshot)
        {
            Assert.Equal((PaidChangeState.Refused, PaidChangeRefusal.Cost, CostRefusal.WorldEnded), (r.State, r.Refusal, r.Cost!.Refusal));
            Assert.Contains("never ran", r.Reason);
        }
        else
        {
            Assert.Equal(PaidChangeState.Uncertain, r.State);
            Assert.True(r.Cost!.Uncertain);
        }
        Assert.Null(_h.Count(SwordNow));
        Assert.Single(PaidChanges.Recovered());
        Assert.Equal(r.State, Apply(Stack(Stock), id, SwordNow, Paid(7)).Result.State);
        Assert.Empty(_table.Submitted);
    }

    [Fact]
    public void A_request_id_is_one_paid_change_and_never_one_a_plain_cost_used()
    {
        var sword = World();
        var id = Guid.NewGuid();
        var first = Apply(Stack(Stock), id, sword, Paid(7));
        Assert.Same(first, Apply(Stack(Stock), id, sword, Paid(7)));
        var other = Apply(Stack(Stock), id, sword, Paid(7), amount: 3).Result;
        Assert.Equal(PaidChangeRefusal.RequestConflict, other.Refusal);
        Assert.Single(_table.Submitted);

        var plain = Guid.NewGuid();
        _ = ItemCosts.Take(Stack(Stock), 1, plain);
        var conflict = Apply(Stack(Stock), plain, sword, Paid(7)).Result;
        Assert.Equal((PaidChangeState.Refused, PaidChangeRefusal.RequestConflict), (conflict.State, conflict.Refusal));
        Assert.Equal(2, _table.Submitted.Count);
    }

    [Fact]
    public void A_cost_refused_at_once_is_not_remembered_and_the_same_id_may_be_asked_again()
    {
        var sword = World();
        _away = _h.World.Join(Hero);  // a player who is not in game right now
        var id = Guid.NewGuid();
        var first = Apply(Stack(_away), id, sword, Paid(7)).Result;
        Assert.Equal((PaidChangeState.Refused, PaidChangeRefusal.Cost, CostRefusal.StaleSession), (first.State, first.Refusal, first.Cost!.Refusal));
        Assert.Null(PaidChanges.Find(id));
        Assert.Null(Store.Instances.LiveOf(sword));  // no intent left
        (_player, _away) = (_away, default);  // in game now
        var task = Apply(Stack(_player), id, sword, Paid(7));
        _table.Settle(id, ItemCostsNative.Committed, taken: 2);
        ItemCosts.Runtime.Pump();
        Assert.Equal(PaidChangeState.Applied, task.Result.State);
        Assert.Equal(7, _h.Count(sword));
    }

    [Fact]
    public void An_item_destroyed_before_its_cost_commits_is_paid_but_not_applied_and_says_so()
    {
        var sword = World();
        var id = Guid.NewGuid();
        var task = Apply(Stack(Stock), id, sword, Paid(7));
        _h.World.Destroy(sword);
        _table.Settle(id, ItemCostsNative.Committed, taken: 2);
        ItemCosts.Runtime.Pump();
        var r = task.Result;
        Assert.Equal((PaidChangeState.PaidNotApplied, false), (r.State, r.Ok));
        Assert.True(r.Cost!.Committed);
        Assert.Contains("Destroyed", r.Reason);
        // the receipt can be refunded by the mod
        var back = ItemCosts.Refund(r.Cost, Guid.NewGuid());
        Assert.Equal(2, _table.Submitted.Count);
        Assert.False(back.IsCompleted);
    }

    // R6 (DECISIONS "Late calls R6", rule (b)): code Kiln runs for a mod as it unloads (the retired instance on the thread)
    // gets Apply's 0.2.0-dev.33.23 checks and their throws, then takes and changes nothing: Refused, ModUnloaded, logged once
    // (33.23 took the cost and applied the changes, and watched the retired instance). Code of the gone mod with no mod on the
    // thread (its own thread, a timer, an await) makes no check and gets the same refusal (before 1.0 it threw "must be called
    // from a mod's code").
    [Fact]
    public void The_retired_instances_paid_change_gets_33_23s_checks_and_then_takes_and_changes_nothing()
    {
        var sword = World();
        var old = TestMods.Create("late-payer");
        var thrown = new List<string>();
        var results = new List<PaidChangeResult>();
        TestKit.LateCalls.LateCall(old, () =>
        {
            try { PaidChanges.Apply(Stack(Stock), 2, Guid.Empty, sword, Paid(7)); }
            catch (ArgumentException e) { lock (thrown) thrown.Add(e.Message); }
            var task = PaidChanges.Apply(Stack(Stock), 2, Guid.NewGuid(), sword, Paid(7));
            // answered at once: a task still waiting for the game's cost fails here, and never hangs the run
            lock (results) results.Add(task.IsCompleted ? task.Result : default!);
        }, () => (_table.Submitted.Count, Store.Instances.LiveOf(sword) is null, _h.Count(sword)));
        Assert.Equal(2, thrown.Count);  // the retired instance, on the tick and on a worker
        Assert.All(thrown, m => Assert.Contains("an empty request id", m));
        Assert.Equal(3, results.Count);
        Assert.All(results, Assert.NotNull);
        Assert.All(results, r => Assert.Equal((PaidChangeState.Refused, PaidChangeRefusal.ModUnloaded, false), (r.State, r.Refusal, r.Ok)));
        Assert.All(results, r => Assert.Contains("has unloaded: nothing was taken or changed", r.Reason));
        Assert.Empty(_table.Submitted);
        Assert.Null(Store.Instances.LiveOf(sword));  // the record made for the checks alone is let go
    }

    [Fact]
    public void An_item_no_save_keeps_is_refused_before_anything_is_paid()
    {
        World();
        var loose = _h.World.Give(_h.World.Bag(), 0, Sword);
        var r = Apply(Stack(Stock), Guid.NewGuid(), loose, Paid(7)).Result;
        Assert.Equal((PaidChangeState.Refused, PaidChangeRefusal.NotKept), (r.State, r.Refusal));
        Assert.Empty(_table.Submitted);
        Assert.Null(Store.Instances.LiveOf(loose));
    }

    [Fact]
    public void Session_keys_and_repeated_keys_are_refused_when_the_changes_are_made()
    {
        var session = _h.Declare<Note>("scratch", new InstanceKeyOptions { Persist = Persist.Session });
        Assert.Throws<ArgumentException>(() => new InstanceChanges().Set(session, new Note()));
        Assert.Throws<ArgumentException>(() => new InstanceChanges().Set(_h.Kills, new Kills()).Remove(_h.Kills));
        var sword = World();
        Assert.Throws<ArgumentException>(() => { _ = Apply(Stack(Stock), Guid.NewGuid(), sword, new InstanceChanges()); });
        Assert.Throws<ArgumentException>(() => { _ = Apply(Stack(Stock), Guid.Empty, sword, Paid(1)); });
        Assert.Empty(_table.Submitted);
    }

    [Fact]
    public void The_receipts_bundle_holds_the_receipts_and_the_outcomes_of_the_world()
    {
        var id = Guid.NewGuid();
        var sword = World();
        Apply(Stack(Stock), id, sword, Paid(7));
        _table.Settle(id, ItemCostsNative.Committed, taken: 2);
        ItemCosts.Runtime.Pump();
        _h.Save(1);
        var keys = _h.Bundle(1, PaidChanges.Scope)!["keys"]!.AsObject();
        var receipts = JsonNode.Parse(keys[PaidChanges.ReceiptsKey]!.ToJsonString())!;
        Assert.Equal(1, receipts["format"]!.GetValue<int>());
        Assert.True(receipts["settled"]!.GetValue<bool>());
        Assert.Equal(id.ToString(), receipts["receipts"]![0]!["request"]!.GetValue<string>());
        var paid = keys[PaidChanges.ResultsKey]!;
        Assert.Equal((int)PaidChangeState.Applied, paid["results"]![0]!["state"]!.GetValue<int>());
    }

    [Fact]
    public void CarriedReviewPaidSetChecksStoredScopeBeforeSubmittingAnyCost()
    {
        InstanceData.CarriedOpen = true;
        try
        {
            var travels = Travels();
            var sword = World();
            _h.Tag(sword, 1);
            var values = Store.Instances.LiveOf(sword)!.Values;
            InstanceStore.PutJson(values, _h.Mod.Info.Id, "travels", """{"Count":7}""");
            Assert.Throws<InvalidDataException>(() => { _ = Apply(Stack(Stock), Guid.NewGuid(), sword, PaidCarried(travels, 9)); });
            Assert.Empty(_table.Submitted);
            Assert.False(HasIntent(values));
        }
        finally { InstanceData.CarriedOpen = null; }
    }
}
