// SPDX-License-Identifier: MIT
// Durable cost receipts (kiln#248, 0.2.0-dev.32.35): ItemCosts' receipts and request ids leave with a world's save
// (ItemCosts.Durable.Stage, the JSON Kiln.Saves keeps in the bundle service/kiln.item_costs/world) and come back after a
// restart (Durable.Restore): the same request id with the same cost gives the same receipt and never debits again, another
// cost under it is a conflict, a cost that waited at the save becomes what the save can prove (not run, or uncertain), a
// restored paid take refunds once while its holder is a world holder on an exact load, and a world's receipts never go to
// another world. Over a made-up kiln.item_costs table that keeps closed ids with fingerprints as the native one does
// (native/services/items/tests/costs_test.cpp tests that one). Kiln.Saves' side (the bundle in real generations, a
// restart through the store) is Kiln.Saves.Tests' PaidChangesTests.
using System.Text.Json.Nodes;
using Kiln;
using Xunit;

namespace Kiln.ItemsTests;

public sealed unsafe class ItemCostsDurableTests : IDisposable
{
    private const uint Bait = 0xabcd, Pick = 0x2525bb44;
    private static readonly EntityRef Chest = new(new EntityId(2500), 0);
    private static readonly EntityRef Player = new(new EntityId(3), 77);
    private static readonly SlotId Slot = SlotId.Of(new EntityId(2001), 3);

    private sealed class Backend : IKilnBackend
    {
        public readonly List<string> Logged = new();
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public nint Service(string name, uint minVersion) => 0;
        public void Log(ulong owner, LogLevel level, string text) => Logged.Add(text);
    }

    /// <summary>kiln.item_costs as the native table keeps it: held receipts, closed ids with their fingerprint and world,
    /// export and import (kiln_item_costs.h's tail).</summary>
    internal sealed class DurableTable : ItemCosts.ITable
    {
        public readonly List<ItemCostsNative.SelectedCost> Submitted = new();
        public readonly Dictionary<ulong, (ItemCostsNative.SelectedCost Cost, ItemCostsNative.CostResult Result)> Held = new();
        public readonly Dictionary<(ulong, ulong), (ulong Fp, uint State, uint Kind, ulong World, bool Restored)> Closed = new();
        public readonly List<(ulong, ulong)> ClosedOrder = new();
        public List<ItemCostsNative.CostSettled>? Imported;
        public int Imports;
        public ulong NextTicket = 100;
        public ulong Epoch = 5;
        public bool Exports = true;

        public bool Durable => Exports;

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
            if (Closed.TryGetValue(key, out var closed))
                return closed.Fp == ItemCostsNative.Fingerprint(c.Kind, c.Item, c.Amount, c.AllowBreak) ? ItemCostsNative.RequestClosed : ItemCostsNative.RequestConflict;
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
            if (!Held.TryGetValue(ticket, out var h)) return ItemCostsNative.NotFound;
            if (h.Result.State == ItemCostsNative.Queued) return ItemCostsNative.InvalidArgument;
            Held.Remove(ticket);
            var key = (h.Cost.RequestLo, h.Cost.RequestHi);
            Closed[key] = (ItemCostsNative.Fingerprint(h.Cost.Kind, h.Cost.Item, h.Cost.Amount, h.Cost.AllowBreak), h.Result.State, h.Cost.Kind, h.Cost.WorldEpoch, false);
            ClosedOrder.Add(key);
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
            foreach (var key in ClosedOrder)
                if (Closed.TryGetValue(key, out var c) && (c.Restored || c.World == world))
                    list.Add(new ItemCostsNative.CostSettled
                    {
                        Size = (uint)sizeof(ItemCostsNative.CostSettled), State = c.State, Kind = c.Kind, Flags = c.Restored ? ItemCostsNative.SettledRestored : 0,
                        RequestLo = key.Item1, RequestHi = key.Item2, Fingerprint = c.Fp, WorldEpoch = c.Restored ? 0 : c.World,
                    });
            foreach (var (t, h) in Held.OrderBy(kv => kv.Key))
                if (h.Cost.WorldEpoch == world)
                    list.Add(new ItemCostsNative.CostSettled
                    {
                        Size = (uint)sizeof(ItemCostsNative.CostSettled), State = h.Result.State, Kind = h.Cost.Kind, Flags = ItemCostsNative.SettledHeld,
                        RequestLo = h.Cost.RequestLo, RequestHi = h.Cost.RequestHi, Fingerprint = ItemCostsNative.Fingerprint(h.Cost.Kind, h.Cost.Item, h.Cost.Amount, h.Cost.AllowBreak),
                        WorldEpoch = world,
                    });
            entries = list.ToArray();
            return ItemCostsNative.Ok;
        }

        public int ImportSettled(ReadOnlySpan<ItemCostsNative.CostSettled> entries)
        {
            foreach (var e in entries)
                if (e.State is not (ItemCostsNative.Committed or ItemCostsNative.Refused or ItemCostsNative.Uncertain)) return ItemCostsNative.InvalidArgument;
            Imports++;
            Imported = entries.ToArray().ToList();
            foreach (var k in Closed.Where(kv => kv.Value.Restored).Select(kv => kv.Key).ToList()) Closed.Remove(k);
            ClosedOrder.RemoveAll(k => !Closed.ContainsKey(k));
            var order = new List<(ulong, ulong)>();
            foreach (var e in entries)
            {
                var key = (e.RequestLo, e.RequestHi);
                if (Closed.ContainsKey(key) || Held.Values.Any(h => (h.Cost.RequestLo, h.Cost.RequestHi) == key)) continue;
                Closed[key] = (e.Fingerprint, e.State, e.Kind, 0, true);
                order.Add(key);
            }
            ClosedOrder.InsertRange(0, order);
            return ItemCostsNative.Ok;
        }

        public void Settle(ulong ticket, uint state, uint taken = 0, int applied = 0, uint refusal = 0, string reason = "")
        {
            var (c, r) = Held[ticket];
            r.State = state;
            r.QuantityTaken = taken;
            r.WearApplied = applied;
            r.Refusal = refusal;
            r.Step = 42;
            var bytes = System.Text.Encoding.UTF8.GetBytes(reason);
            for (var i = 0; i < bytes.Length && i < 159; i++) r.Reason[i] = bytes[i];
            Held[ticket] = (c, r);
        }
    }

    private DurableTable _table = new();
    private readonly List<KilnEvent> _events = new();
    private readonly Backend _backend = new();
    private readonly IKilnBackend _was = Kiln.Backend.Current;
    private readonly ModContext? _caller = HostAccess.Current;
    private readonly ModContext _mod = HostAccess.CreateContext(new ModInfo("mod-a", "mod-a", "1", ""), 11, "");

    public ItemCostsDurableTests()
    {
        Kiln.Backend.Current = _backend;
        Boot(_table);
        HostAccess.Current = _mod;
    }

    /// <summary>A process: ItemCosts' memory empty, this table, players in game as the test says.</summary>
    private void Boot(DurableTable table)
    {
        ItemCosts.Runtime.Reset();
        _table = table;
        ItemCosts.Runtime.Table = table;
        ItemCosts.Runtime.StacksOn = () => true;
        ItemCosts.Runtime.WearOn = () => true;
        ItemCosts.Runtime.Sink = _events.Add;
        ItemCosts.Runtime.SessionOf = e => e == Player.Id ? (true, true, 0x99ul) : (false, false, 0ul);
        ItemCosts.Runtime.Alive = _ => true;
        ItemCosts.Runtime.AddTick = (_, _) => new NoTick();
    }

    /// <summary>A restart: a new process (empty ItemCosts, a fresh native table, another world epoch) loads a save.</summary>
    private void Restart(string? saved, bool exact = true, ulong epoch = 9)
    {
        Boot(new DurableTable { Epoch = epoch });
        ItemCosts.Durable.Restore(saved, exact);
    }

    private sealed class NoTick : IDisposable
    {
        public void Dispose() { }
    }

    public void Dispose()
    {
        ItemCosts.Runtime.Reset();
        HostAccess.Current = _caller;
        Kiln.Backend.Current = _was;
    }

    private static ItemSelection FromChest(EntityRef chest, SlotId slot, int count = 30) => new(chest, slot, new ItemId(Bait), count, ItemInstanceRef.None);
    private static ItemSelection FromPlayer(int count = 30) => new(Player, Slot, new ItemId(Bait), count, ItemInstanceRef.None);

    /// <summary>A chest of the next session: another entity, another slot id, fewer items (the take happened).</summary>
    private static readonly EntityRef ChestLater = new(new EntityId(7700), 0);
    private static readonly SlotId SlotLater = SlotId.Of(new EntityId(7701), 3);

    private CostReceipt Pay(ItemSelection sel, int count, Guid id, uint state = ItemCostsNative.Committed)
    {
        var task = ItemCosts.Take(sel, count, id);
        var ticket = _table.Held.Single(kv => ItemCosts.RequestIdOf(kv.Value.Cost.RequestLo, kv.Value.Cost.RequestHi) == id).Key;
        _table.Settle(ticket, state, taken: state == ItemCostsNative.Committed ? (uint)count : 0, refusal: state == ItemCostsNative.Refused ? 1u : 0);
        ItemCosts.Runtime.Pump();
        return task.Result;
    }

    [Fact]
    public void A_retry_after_a_restart_gets_the_same_receipt_and_never_debits_twice()
    {
        var id = Guid.NewGuid();
        var paid = Pay(FromChest(Chest, Slot), 20, id);
        Assert.True(paid.Committed);
        var saved = ItemCosts.Durable.Stage(settled: true);
        Assert.NotNull(saved);

        Restart(saved);
        // the mod sends the same request again, read in the new session: another chest entity and slot id, 10 left
        var again = ItemCosts.Take(FromChest(ChestLater, SlotLater, 10), 10, id);
        Assert.True(again.IsCompleted);
        Assert.Equal(CostRefusal.RequestConflict, again.Result.Refusal);  // 10 is another amount: a conflict, not a debit
        var same = ItemCosts.Take(FromChest(ChestLater, SlotLater, 25), 20, id);
        Assert.True(same.IsCompletedSuccessfully);
        Assert.Equal(paid, same.Result);  // the receipt of before the restart, value for value
        Assert.Empty(_table.Submitted);  // nothing reached the table: no second debit
        // the native table has the id back too (a caller that skips ItemCosts' memory is refused there)
        var imported = Assert.Single(_table.Imported!, e => ItemCosts.RequestIdOf(e.RequestLo, e.RequestHi) == id);
        Assert.Equal(ItemCostsNative.Committed, imported.State);
    }

    [Fact]
    public void Another_cost_under_a_restored_request_id_is_a_conflict_and_a_closed_one_beyond_memory_is_refused_natively()
    {
        var id = Guid.NewGuid();
        Pay(FromChest(Chest, Slot), 20, id);
        var saved = ItemCosts.Durable.Stage(settled: true);
        Restart(saved);
        var wear = ItemCosts.Take(FromChest(ChestLater, SlotLater, 30), 5, id).Result;
        Assert.Equal((false, CostRefusal.RequestConflict), (wear.Committed, wear.Refusal));
        Assert.Empty(_table.Submitted);

        // ids the save had only natively (receipts ItemCosts no longer kept) still never run: the native table says so
        var old = Guid.NewGuid();
        var (lo, hi) = ItemCosts.Halves(old);
        var doc = JsonNode.Parse(saved!)!.AsObject();
        doc["ids"] = Convert.ToBase64String(ItemCosts.Durable.PackIds([new ItemCostsNative.CostSettled
        {
            Size = (uint)sizeof(ItemCostsNative.CostSettled), State = ItemCostsNative.Committed, Kind = ItemCostsNative.StackTake, RequestLo = lo, RequestHi = hi,
            Fingerprint = ItemCostsNative.Fingerprint(ItemCostsNative.StackTake, Bait, 3, 0),
        }]));
        Restart(doc.ToJsonString());
        var r = ItemCosts.Take(FromChest(ChestLater, SlotLater, 30), 3, old).Result;
        Assert.Equal((false, CostRefusal.RequestClosed), (r.Committed, r.Refusal));
        var c = ItemCosts.Take(FromChest(ChestLater, SlotLater, 30), 4, old).Result;
        Assert.Equal((false, CostRefusal.RequestConflict), (c.Committed, c.Refusal));
        Assert.Empty(_table.Submitted);
    }

    [Fact]
    public void A_cost_waiting_at_a_settled_save_never_ran_in_that_world_and_at_an_early_save_is_uncertain()
    {
        var waiting = Guid.NewGuid();
        var task = ItemCosts.Take(FromChest(Chest, Slot), 2, waiting);
        Assert.False(task.IsCompleted);
        var settled = ItemCosts.Durable.Stage(settled: true);   // the snapshot staging: the cost runs after the game's snapshot
        var early = ItemCosts.Durable.Stage(settled: false);    // a staging a simulation step may follow before the snapshot

        Restart(settled);
        var r = ItemCosts.Take(FromChest(ChestLater, SlotLater), 2, waiting).Result;
        Assert.Equal((CostState.Refused, CostRefusal.WorldEnded, 0), (r.State, r.Refusal, r.Taken));
        Assert.Contains("saved before the cost ran", r.Reason);
        Assert.Empty(_table.Submitted);
        Assert.Equal(ItemCostsNative.Refused, Assert.Single(_table.Imported!).State);

        Restart(early);
        var u = ItemCosts.Take(FromChest(ChestLater, SlotLater), 2, waiting).Result;
        Assert.Equal(CostState.Uncertain, u.State);
        Assert.Equal(ItemCostsNative.Uncertain, Assert.Single(_table.Imported!).State);

        Restart(settled, exact: false);  // the world file is newer than this save: the cost may have run after it
        Assert.Equal(CostState.Uncertain, ItemCosts.Take(FromChest(ChestLater, SlotLater), 2, waiting).Result.State);
        Assert.Empty(_table.Submitted);
    }

    [Fact]
    public void A_restored_paid_take_from_a_chest_is_refunded_once_to_the_chest_of_now()
    {
        var id = Guid.NewGuid();
        Pay(FromChest(Chest, Slot), 20, id);
        Restart(ItemCosts.Durable.Stage(settled: true));
        var paid = ItemCosts.Take(FromChest(ChestLater, SlotLater), 20, id).Result;  // the mod gets its receipt back
        var back = ItemCosts.Refund(paid, Guid.NewGuid(), ChestLater);
        var c = Assert.Single(_table.Submitted);
        Assert.Equal((ItemCostsNative.StackRefund, ChestLater.Id.Value, 20u, Bait), (c.Kind, c.Holder, c.Amount, c.Item));
        var ticket = _table.Held.Keys.Single();
        _table.Settle(ticket, ItemCostsNative.Committed, taken: 20);
        ItemCosts.Runtime.Pump();
        Assert.True(back.Result.Committed);
        var twice = ItemCosts.Refund(paid, Guid.NewGuid(), ChestLater).Result;
        Assert.Equal(CostRefusal.AlreadyRefunded, twice.Refusal);

        // and that refund itself is kept with the next save: after another restart the receipt is still refunded
        Restart(ItemCosts.Durable.Stage(settled: true));
        var paidAgain = ItemCosts.Take(FromChest(ChestLater, SlotLater), 20, id).Result;
        Assert.Equal(CostRefusal.AlreadyRefunded, ItemCosts.Refund(paidAgain, Guid.NewGuid(), ChestLater).Result.Refusal);
        Assert.Empty(_table.Submitted);
    }

    [Fact]
    public void A_restored_take_from_a_player_or_from_an_older_load_is_never_refunded()
    {
        var fromPlayer = Guid.NewGuid();
        var fromChest = Guid.NewGuid();
        Pay(FromPlayer(), 2, fromPlayer);
        Pay(FromChest(Chest, Slot), 3, fromChest);
        var saved = ItemCosts.Durable.Stage(settled: true);

        Restart(saved);
        var p = ItemCosts.Take(FromPlayer(), 2, fromPlayer).Result;
        Assert.True(p.Committed);
        var r = ItemCosts.Refund(p, Guid.NewGuid(), Player).Result;
        Assert.Equal(CostRefusal.NothingToRefund, r.Refusal);
        Assert.Contains("player", r.Reason);

        Restart(saved, exact: false);
        var c = ItemCosts.Take(FromChest(ChestLater, SlotLater), 3, fromChest).Result;
        var o = ItemCosts.Refund(c, Guid.NewGuid(), ChestLater).Result;
        Assert.Equal(CostRefusal.NothingToRefund, o.Refusal);
        Assert.Contains("older", o.Reason);
        Assert.Empty(_table.Submitted);
    }

    [Fact]
    public void A_receipt_an_older_load_could_not_prove_stays_unrefundable_after_a_later_save_and_an_exact_load()
    {
        var id = Guid.NewGuid();
        Pay(FromChest(Chest, Slot), 3, id);
        // the world file was newer than the data: a refund in between may be in the world and not in the data
        Restart(ItemCosts.Durable.Stage(settled: true), exact: false);
        // the next save of that world pairs with its own world file, and a restart loads it exactly
        Restart(ItemCosts.Durable.Stage(settled: true));
        var take = ItemCosts.Take(FromChest(ChestLater, SlotLater), 3, id);
        Assert.True(take.IsCompleted);  // the restored receipt, never a new debit
        var c = take.Result;
        Assert.True(c.Committed);
        var refund = ItemCosts.Refund(c, Guid.NewGuid(), ChestLater);
        Assert.True(refund.IsCompleted, "a refund Kiln cannot prove is answered at once, never submitted");
        var o = refund.Result;
        Assert.Equal(CostRefusal.NothingToRefund, o.Refusal);
        Assert.Contains("older", o.Reason);
        Assert.Empty(_table.Submitted);
    }

    [Fact]
    public void A_receipt_the_table_settled_before_the_staging_is_saved_whole_and_its_events_wait_for_the_tick()
    {
        var id = Guid.NewGuid();
        var task = ItemCosts.Take(FromChest(Chest, Slot), 4, id);
        _table.Settle(_table.Held.Keys.Single(), ItemCostsNative.Committed, taken: 4);  // ran in the last simulation step
        CostReceipt? seen = null;
        ItemCosts.Runtime.Observer = r => seen = r;
        var saved = ItemCosts.Durable.Stage(settled: true);
        Assert.True(task.IsCompleted);
        Assert.True(task.Result.Committed);
        Assert.Equal(task.Result, seen);  // the observer (PaidChanges) hears it inside the staging
        Assert.Empty(_events);  // no mod handler runs inside a save's staging
        ItemCosts.Runtime.Pump();
        Assert.Single(_events.OfType<ItemCostSettledEvent>());
        Assert.Single(_events.OfType<ItemsTakenEvent>());

        Restart(saved);
        Assert.Equal(task.Result, ItemCosts.Take(FromChest(ChestLater, SlotLater), 4, id).Result);
    }

    // a receipt the table let go unread was written as "waiting" in every later save, and an exact load then said the cost
    // never ran, although it may have been paid
    [Fact]
    public void A_receipt_the_table_let_go_unread_is_saved_as_uncertain_never_as_one_that_did_not_run()
    {
        var id = Guid.NewGuid();
        var task = ItemCosts.Take(FromChest(Chest, Slot), 4, id);
        var ticket = _table.Held.Keys.Single();
        _table.Settle(ticket, ItemCostsNative.Committed, taken: 4);
        _table.Acknowledge(ticket);  // as its expiry does: the ticket goes, the request id stays closed
        CostReceipt? seen = null;
        ItemCosts.Runtime.Observer = r => seen = r;
        var saved = ItemCosts.Durable.Stage(settled: true);
        Assert.True(task.IsCompleted, "the cost waits for ever");
        Assert.Equal((CostState.Uncertain, task.Result), (task.Result.State, seen));
        Assert.Empty(_events);  // no mod handler runs inside a save's staging
        ItemCosts.Runtime.Pump();
        Assert.Single(_events.OfType<ItemCostSettledEvent>());

        Restart(saved);
        var again = ItemCosts.Take(FromChest(ChestLater, SlotLater), 4, id);
        Assert.True(again.IsCompleted);
        Assert.Equal((CostState.Uncertain, 0), (again.Result.State, _table.Submitted.Count));
    }

    [Fact]
    public void Restored_receipts_go_with_every_later_save_of_the_world_and_never_into_another_world()
    {
        var id = Guid.NewGuid();
        Pay(FromChest(Chest, Slot), 2, id);
        Restart(ItemCosts.Durable.Stage(settled: true));
        var next = ItemCosts.Durable.Stage(settled: true);
        Assert.Contains(id.ToString(), next!);
        ItemCosts.Durable.Forget();  // the world closed: another one opens in this process
        _table.Epoch = 10;
        Assert.Null(ItemCosts.Durable.Stage(settled: true));
        Assert.Empty(_table.Imported!);  // the native side let them go as well
        // a receipt of an earlier world of this process stays out of this world's save
        var here = Guid.NewGuid();
        _table.Epoch = 11;
        Pay(FromChest(ChestLater, SlotLater), 1, here);
        _table.Epoch = 12;
        Assert.Null(ItemCosts.Durable.Stage(settled: true));
    }

    [Fact]
    public void At_most_4096_receipts_are_kept_the_oldest_forgotten_first()
    {
        var doc = new JsonObject { ["format"] = 1, ["settled"] = true, ["receipts"] = new JsonArray() };
        var ids = new List<Guid>();
        Assert.Null(ItemCosts.Durable.Stage(settled: true));  // nothing paid yet: nothing to keep
        Pay(FromChest(Chest, Slot), 1, Guid.NewGuid());
        var template = JsonNode.Parse(ItemCosts.Durable.Stage(settled: true)!)!["receipts"]![0]!;
        for (var i = 0; i < ItemCosts.Durable.ReceiptsKept + 3; i++)
        {
            var id = Guid.NewGuid();
            ids.Add(id);
            var r = template.DeepClone();
            r["request"] = id.ToString();
            ((JsonArray)doc["receipts"]!).Add(r);
        }
        Restart(doc.ToJsonString());
        Assert.Equal(ItemCosts.Durable.ReceiptsKept, ItemCosts.Durable.RestoredCount);
        Assert.Null(ItemCosts.Durable.Lookup(ids[0]));
        Assert.NotNull(ItemCosts.Durable.Lookup(ids[^1]));
    }

    [Fact]
    public void A_save_from_a_kiln_whose_table_cannot_export_keeps_the_ids_from_what_itemcosts_knows()
    {
        Boot(new DurableTable { Exports = false });
        var id = Guid.NewGuid();
        Pay(FromChest(Chest, Slot), 2, id);
        var saved = ItemCosts.Durable.Stage(settled: true);
        Restart(saved);
        Assert.Contains(_table.Imported!, e => ItemCosts.RequestIdOf(e.RequestLo, e.RequestHi) == id &&
                                              e.Fingerprint == ItemCostsNative.Fingerprint(ItemCostsNative.StackTake, Bait, 2, 0));
    }

    [Fact]
    public void Lookup_tells_a_restored_receipt_its_payer_and_whether_the_load_proves_it()
    {
        var chest = Guid.NewGuid();
        var player = Guid.NewGuid();
        Pay(FromChest(Chest, Slot), 2, chest);
        Pay(FromPlayer(), 2, player);
        Restart(ItemCosts.Durable.Stage(settled: true));
        var c = ItemCosts.Durable.Lookup(chest)!;
        Assert.Equal((true, false, true, CostState.Committed), (c.Restored, c.Player, c.Exact, c.Receipt.State));
        var p = ItemCosts.Durable.Lookup(player)!;
        Assert.Equal((true, true), (p.Restored, p.Player));
        Assert.True(ItemCosts.Durable.Knows(chest));
        Assert.False(ItemCosts.Durable.Knows(Guid.NewGuid()));
    }
}
