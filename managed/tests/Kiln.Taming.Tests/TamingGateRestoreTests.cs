// SPDX-License-Identifier: MIT
// A world's saved held refunds that land after Kiln.Taming wrote its list (1.0 review 2, R2-4): the Gate hands a saved list
// back at a turn after the world loads, and that can be after Kiln.Taming's first tick of the session (a host's world switch,
// a hold made or ended in a world's first seconds). Whatever the save brings is adopted while the window runs, even after
// Kiln.Taming wrote; an attempt held, adopted or ended in this world session is never adopted again in it, and a receipt
// given back is never held again in this process; a hold that ended only because its world did comes back with that world
// (R2-4 review 1); Kiln.Taming's own writes are never held back; the window ends and nothing is read after it.
using System.Text.Json;
using Kiln;
using Xunit;
using static Kiln.TamingTests.TamingFixture;

namespace Kiln.TamingTests;

public sealed class TamingGateRestoreTests
{
    // kiln.pets' binder as the store sees one mod's list: a write replaces the list ({"set"} / {"clear"}), at the Gate's turn
    // (Lag: queued until Turn), and the save's list replaces the whole list when it lands (BIND_F_SAVED)
    private sealed class Binder
    {
        public string List = "";
        public bool Lag;
        public int Reads;
        public readonly List<string> Writes = new();
        private readonly List<string> _queue = new();

        public bool Write(string mod, string ops)
        {
            Writes.Add(ops);
            if (Lag) _queue.Add(ops);
            else Apply(ops);
            return true;
        }

        public string Read(string mod)
        {
            Reads++;
            return List.Length == 0 ? "[]" : List;
        }

        public void Turn()
        {
            foreach (var ops in _queue) Apply(ops);
            _queue.Clear();
        }

        public void Land(params string[] saved) => List = saved.Length == 0 ? "" : "[" + string.Join(",", saved) + "]";

        public void NewWorld()  // a host's next world: its rows start empty (pets R1), the old world's queue is gone
        {
            List = "";
            _queue.Clear();
        }

        private void Apply(string ops)
        {
            using var j = JsonDocument.Parse(ops);
            List = j.RootElement.TryGetProperty("set", out var s) ? s.GetRawText() : "";
        }

        public HashSet<Guid> Attempts() =>
            List.Length == 0 ? [] : JsonSerializer.Deserialize<JsonElement[]>(List)!.Select(e => e.GetProperty("attempt").GetGuid()).ToHashSet();

        public HashSet<Guid> Written(int index) =>
            JsonDocument.Parse(Writes[index]).RootElement.TryGetProperty("set", out var s)
                ? s.EnumerateArray().Select(e => e.GetProperty("attempt").GetGuid()).ToHashSet()
                : [];
    }

    private static TamingGateStore Store(Binder b, FakeTamingWorld w) => new()
    {
        Write = b.Write, Read = b.Read, Now = () => w.Now, Mods = () => ["mod-a"], Epoch = () => w.WorldEpoch,
    };

    private const ulong Owner = 76561198000000001;

    // one saved element: one paid receipt of a hold, as Kiln.Taming writes it
    private static string Saved(Guid attempt, string definition = "mod-a:wolf", double left = 300, ulong steam = Owner, Guid? character = null) =>
        JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["item"] = "0xb59dfc2c", ["taken"] = 1, ["requested"] = 1, ["kind"] = "StackTake", ["request"] = Guid.NewGuid(), ["attempt"] = attempt,
            ["steamId"] = steam, ["character"] = character ?? Guid.Parse("6f0e2c1a-0000-4000-8000-0000000000c1"), ["definition"] = definition,
            ["secondsLeft"] = left,
        });

    private static TamingHeldRefunds Hold(Guid attempt, ulong epoch, double until) => new()
    {
        Attempt = new TameAttemptId(attempt), Owner = new PlayerRef(Owner, Guid.NewGuid(), EntityRef.None), Definition = "mod-a:wolf",
        WorldEpoch = epoch, Until = until,
        Paid = [new CostReceipt(Bait, 1, 1, true) { RequestId = Guid.NewGuid(), Kind = CostKind.StackTake }],
    };

    private static void Holds(Binder b, params Guid[] attempts) => Assert.Equal(attempts.Order(), b.Attempts().Order());

    private static TamingDefinition Escrow() =>
        Def(new FeedStep(Bait, 1), new FeedStep(Bait, 1)) with { Refund = TamingRefundPolicy.Escrow, HoldRefunds = TimeSpan.FromSeconds(600) };

    [Fact]
    public void A_saved_list_that_lands_after_a_forfeit_flush_is_adopted_and_in_the_next_write()
    {
        var b = new Binder();
        var w = new FakeTamingWorld { WorldEpoch = 1, Now = 0 };
        var store = Store(b, w);
        var a = Guid.NewGuid();
        store.Save(Hold(a, 1, 600));  // world A's hold
        // world B: its first check finds nothing yet, then A's hold is forfeited (a flush of the mod's list)
        w.WorldEpoch = 2;
        b.NewWorld();
        Assert.Empty(store.Restore(2, 0));
        store.Remove(new TameAttemptId(a));
        Assert.Equal("""{"clear":true}""", b.Writes[^1]);
        // B's save lands at a later turn
        var z = Guid.NewGuid();
        b.Land(Saved(z));
        w.Now = 1;
        var back = Assert.Single(store.Restore(2, 1));
        Assert.Equal(z, back.Attempt.Value);
        Assert.Equal((2ul, 301.0), (back.WorldEpoch, back.Until));
        // the next write of the mod's list keeps it
        var y = Guid.NewGuid();
        store.Save(Hold(y, 2, 600));
        Assert.Equal(new[] { y, z }.Order(), b.Written(b.Writes.Count - 1).Order());
        Holds(b, y, z);
    }

    [Fact]
    public void A_saved_list_that_lands_after_a_new_holds_flush_is_adopted_and_the_new_hold_is_written_again()
    {
        var b = new Binder();
        var w = new FakeTamingWorld { WorldEpoch = 2, Now = 0 };
        var store = Store(b, w);
        Assert.Empty(store.Restore(2, 0));
        var y = Guid.NewGuid();
        w.Now = 0.5;
        store.Save(Hold(y, 2, 600));  // a hold made in the world's first second
        Holds(b, y);
        var z = Guid.NewGuid();
        b.Land(Saved(z));  // the save replaces the whole list: the new hold is not in it now
        w.Now = 1;
        Assert.Equal(z, Assert.Single(store.Restore(2, 1)).Attempt.Value);
        Holds(b, y, z);  // written again: the save's hold and the new one
        var writes = b.Writes.Count;
        w.Now = 2;
        Assert.Empty(store.Restore(2, 2));
        Assert.Equal(writes, b.Writes.Count);  // the list is the mod's: not written again
    }

    [Fact]
    public void A_saved_list_that_lands_between_two_checks_is_kept_by_the_write_that_comes_first()
    {
        var b = new Binder();
        var w = new FakeTamingWorld { WorldEpoch = 2, Now = 0 };
        var store = Store(b, w);
        Assert.Empty(store.Restore(2, 0));
        var z = Guid.NewGuid();
        b.Land(Saved(z));
        var y = Guid.NewGuid();
        w.Now = 0.5;
        store.Save(Hold(y, 2, 600));  // a write before the next check: it reads first and keeps the saved hold
        Holds(b, y, z);
        Assert.Equal(z, Assert.Single(store.Restore(2, 1)).Attempt.Value);  // handed to the engine at the next check
        Assert.Empty(store.Restore(2, 2));
    }

    [Fact]
    public void A_hold_refunded_in_this_session_is_not_adopted_from_a_late_read()
    {
        var b = new Binder { Lag = true };
        var w = new FakeTamingWorld { WorldEpoch = 2, Now = 0 };
        var store = Store(b, w);
        var z = Guid.NewGuid();
        b.Land(Saved(z));
        Assert.Equal(z, Assert.Single(store.Restore(2, 0)).Attempt.Value);
        store.Remove(new TameAttemptId(z));  // given back: the cleared list waits for the Gate's turn
        Holds(b, z);
        w.Now = 1;
        Assert.Empty(store.Restore(2, 1));  // the read still shows it: never adopted again
        b.Turn();
        b.Land(Saved(z));  // the save's element again (an older copy of the list)
        w.Now = 2;
        Assert.Empty(store.Restore(2, 2));
        b.Turn();
        Holds(b);  // and written out of the list, so no later save carries it
    }

    [Fact]
    public void The_window_ends_and_nothing_is_read_after_it()
    {
        var b = new Binder();
        var w = new FakeTamingWorld { WorldEpoch = 2, Now = 0 };
        var store = Store(b, w);
        Assert.Empty(store.Restore(2, 0));
        w.Now = TamingGateStore.RestoreWindowSeconds + 1;
        var reads = b.Reads;
        b.Land(Saved(Guid.NewGuid()));
        Assert.Empty(store.Restore(2, w.Now));
        var y = Guid.NewGuid();
        store.Save(Hold(y, 2, w.Now + 600));
        Assert.Equal(reads, b.Reads);
        Holds(b, y);  // the write goes as it did: the mod's holds
    }

    [Fact]
    public void A_worlds_list_never_carries_the_holds_of_the_session_before()
    {
        // world A's hold is still held as B starts (the engine forfeits it at B's first look at its holds, or a tick later when
        // a refund of it was on its way): no write in B carries it, so no save of B can
        var b = new Binder();
        var w = new FakeTamingWorld { WorldEpoch = 1, Now = 0 };
        var store = Store(b, w);
        var x = Guid.NewGuid();
        var hold = Hold(x, 1, 600);
        store.Save(hold);
        Holds(b, x);
        w.WorldEpoch = 2;
        w.Now = 1;
        b.NewWorld();
        Assert.Empty(store.Restore(2, 1));   // B's first check, before the forfeit
        store.Save(hold with { Tries = 1 });  // A's hold kept as its refund's answer comes in B
        var y = Guid.NewGuid();
        store.Save(Hold(y, 2, 600));          // and B's own hold
        for (var i = 1; i < b.Writes.Count; i++) Assert.DoesNotContain(x, b.Written(i));
        Holds(b, y);
        store.Remove(new TameAttemptId(x));   // forfeited as its world ended
        Holds(b, y);
    }

    [Fact]
    public void The_dedicated_order_is_unchanged_the_saved_list_is_there_first()
    {
        var b = new Binder();
        var w = new FakeTamingWorld { WorldEpoch = 1, Now = 0 };
        var store = Store(b, w);
        var z = Guid.NewGuid();
        b.Land(Saved(z));
        Assert.Equal(z, Assert.Single(store.Restore(1, 0)).Attempt.Value);
        Assert.Empty(b.Writes);  // the list is the save's: nothing written
        w.Now = 1;
        Assert.Empty(store.Restore(1, 1));
        Assert.Empty(b.Writes);
        var y = Guid.NewGuid();
        store.Save(Hold(y, 1, 600));
        Assert.Equal(new[] { y, z }.Order(), b.Written(0).Order());
        Assert.Single(b.Writes);
    }

    [Fact]
    public void A_host_switch_with_world_As_holds_pending_keeps_world_Bs_saved_holds()
    {
        var b = new Binder();
        TamingFixture f = null!;
        f = new TamingFixture(new TamingGateStore
        {
            Write = b.Write, Read = b.Read, Now = () => f.World.Now, Mods = () => ["mod-a"], Epoch = () => f.World.WorldEpoch,
        }).With(Escrow());
        var p = f.Begin().Progress!;
        Assert.True(f.Advance(p, f.Stack(Bait)).Ok);
        f.World.Owners.Remove(f.A);  // the owner left: the attempt fails and its refund is held in world A
        f.Tick();
        Assert.Equal(1, f.Engine.HeldRefunds);
        Holds(b, p.Id.Value);
        // the host leaves A and hosts B (the world clock goes on where it was). B's save is handed back before Kiln.Taming's
        // first tick of B, which forfeits A's hold (a write of the mod's list) before its first check of B
        f.World.WorldEpoch = 2;
        f.World.Now += 0.25;
        b.NewWorld();
        var z = Guid.NewGuid();
        b.Land(Saved(z, steam: f.A.SteamId, character: f.A.CharacterId));
        f.Tick();
        Assert.Equal(TamingRefundsForfeitedEvent.WorldEnded, Assert.Single(f.Events.OfType<TamingRefundsForfeitedEvent>()).Cause);
        Holds(b, z);  // B's saved hold is still in the list
        f.World.Now += 1;
        f.Tick();
        Assert.Equal(1, f.Engine.HeldRefunds);  // and the engine has it from the next check
        // its owner is in game: given back once, and the list cleared
        f.World.Owners[f.A] = new TamingOwner(f.A, f.A.Entity, 9, new WorldPosition(0, 0, 0));
        f.World.Now += 1.5;
        f.Tick();
        f.Tick();
        Assert.Single(f.Costs.RefundsTo);
        Assert.Single(f.Events.OfType<TamingRefundsReturnedEvent>());
        Holds(b);
        // the host goes back to A: its save still holds the hold forfeited at the switch. That hold ended only because its world
        // did (R2-4 review 1): it comes back with A, and its owner, in game, gets it once
        f.World.WorldEpoch = 3;
        f.World.Now += 0.25;
        b.NewWorld();
        b.Land(Saved(p.Id.Value, steam: f.A.SteamId, character: f.A.CharacterId));
        f.Tick();
        f.World.Now += 1;
        f.Tick();
        f.World.Now += 1.5;
        f.Tick();
        f.Tick();
        Assert.Equal(0, f.Engine.HeldRefunds);
        Holds(b);
        Assert.Equal(2, f.Costs.RefundsTo.Count);
        Assert.Equal(2, f.Events.OfType<TamingRefundsReturnedEvent>().Count());
        Assert.Single(f.Events.OfType<TamingRefundsForfeitedEvent>());
    }

    [Fact]
    public void A_host_back_in_a_world_gets_the_hold_its_switch_forfeited_once_and_the_other_world_never_takes_one()
    {
        // the old world's last write, still waiting for the Gate's turn when the world stops, is gone (each world's rows start
        // empty: kiln.pets' reset, which a world never taking another's holds rests on; R2-4 review 2)
        var b = new Binder { Lag = true };
        TamingFixture f = null!;
        f = new TamingFixture(new TamingGateStore
        {
            Write = b.Write, Read = b.Read, Now = () => f.World.Now, Mods = () => ["mod-a"], Epoch = () => f.World.WorldEpoch,
        }).With(Escrow());
        // world A: q (player A's) and p (player B's) are held for their owners, who left
        var q = f.Begin().Progress!;
        Assert.True(f.Advance(q, f.Stack(Bait)).Ok);
        f.World.Owners.Remove(f.A);
        f.Tick();
        var p = f.Begin(who: f.B).Progress!;
        Assert.True(f.Advance(p, f.Stack(Bait, owner: f.B), who: f.B).Ok);
        f.World.Owners.Remove(f.B);
        f.Tick();
        b.Turn();
        Holds(b, p.Id.Value, q.Id.Value);
        // q's owner is back and gets it. The list without q still waits for the Gate's turn as the host leaves A, so A's save
        // (and the rows the next world starts with) still carry q
        f.World.Owners[f.A] = new TamingOwner(f.A, f.A.Entity, 9, new WorldPosition(0, 0, 0));
        f.World.Now += 1.5;
        f.Tick();
        f.Tick();
        Assert.Single(f.Costs.RefundsTo);
        var savedA = b.List;
        Holds(b, p.Id.Value, q.Id.Value);

        // world B: p is forfeited as its world ended; neither p nor q is ever B's, and B's list never carries them
        f.World.WorldEpoch = 2;
        f.World.Now += 0.25;
        b.NewWorld();
        var first = b.Writes.Count;
        for (var i = 0; i < 5; i++)
        {
            f.Tick();
            b.Turn();
            f.World.Now += 1;
        }
        Assert.Equal(0, f.Engine.HeldRefunds);
        Assert.Equal(TamingRefundsForfeitedEvent.WorldEnded, Assert.Single(f.Events.OfType<TamingRefundsForfeitedEvent>()).Cause);
        Assert.NotEqual(first, b.Writes.Count);
        for (var i = first; i < b.Writes.Count; i++) Assert.Empty(b.Written(i));
        Holds(b);
        Assert.Single(f.Costs.RefundsTo);

        // back in A, whose save lands: p comes back (its hold ended only because its world did) and its owner gets it once;
        // q, given back already, never comes back
        f.World.WorldEpoch = 3;
        f.World.Now += 0.25;
        b.NewWorld();
        b.List = savedA;
        f.Tick();
        b.Turn();
        f.World.Now += 1;
        f.Tick();
        b.Turn();
        Assert.Equal(1, f.Engine.HeldRefunds);
        Holds(b, p.Id.Value);
        f.World.Owners[f.B] = new TamingOwner(f.B, f.B.Entity, 10, new WorldPosition(1, 0, 0));
        f.World.Now += 1.5;
        f.Tick();
        f.Tick();
        b.Turn();
        Assert.Equal(0, f.Engine.HeldRefunds);
        Assert.Equal(2, f.Costs.RefundsTo.Count);
        Assert.Equal(2, f.Costs.RefundsTo.Select(r => r.Paid.RequestId).Distinct().Count());
        Assert.Equal(new[] { q.Id, p.Id }, f.Events.OfType<TamingRefundsReturnedEvent>().Select(e => e.Attempt));
        Holds(b);

        // B and A once more, A with the same save: nothing is held or given again
        foreach (var (epoch, save) in new[] { (4ul, ""), (5ul, savedA) })
        {
            f.World.WorldEpoch = epoch;
            f.World.Now += 0.25;
            b.NewWorld();
            b.List = save;
            for (var i = 0; i < 3; i++)
            {
                f.Tick();
                b.Turn();
                f.World.Now += 1;
            }
            Assert.Equal(0, f.Engine.HeldRefunds);
        }
        Assert.Equal(2, f.Costs.RefundsTo.Count);
        Assert.Single(f.Events.OfType<TamingRefundsForfeitedEvent>());
        Holds(b);
    }

    [Fact]
    public void A_receipt_given_back_is_never_held_again_and_the_rest_of_the_hold_comes_back_with_its_world()
    {
        var b = new Binder();
        var w = new FakeTamingWorld { WorldEpoch = 1, Now = 0 };
        var store = Store(b, w);
        var x = Guid.NewGuid();
        static CostReceipt Paid() => new(Bait, 1, 1, true) { RequestId = Guid.NewGuid(), Kind = CostKind.StackTake };
        var (r1, r2, r3) = (Paid(), Paid(), Paid());
        var hold = Hold(x, 1, 600) with { Paid = [r1, r2, r3] };
        store.Save(hold);
        var savedA = b.List;  // A's save, written before the owner got some of it back
        // r1 given back, r3's refund uncertain (it may have been): neither is ever held again; r2 is still held
        store.Save(hold with
        {
            Paid = [r2],
            Done = [new TamingRefund(r1, new CostReceipt(Bait, 1, 1, true) { RefundOf = r1.RequestId }),
                    new TamingRefund(r3, new CostReceipt(Bait, 1, 0, false) { RefundOf = r3.RequestId, Uncertain = true })],
        });
        // world B: the hold is forfeited as its world ended
        w.WorldEpoch = 2;
        w.Now = 10;
        b.NewWorld();
        store.Remove(new TameAttemptId(x));
        Assert.Empty(store.Restore(2, 10));
        // back in A, whose save carries all three: the hold comes back with r2 only, and the list is written again so
        w.WorldEpoch = 3;
        w.Now = 20;
        b.NewWorld();
        b.List = savedA;
        var back = Assert.Single(store.Restore(3, 20));
        Assert.Equal((x, 3ul), (back.Attempt.Value, back.WorldEpoch));
        Assert.Equal(r2.RequestId, Assert.Single(back.Paid).RequestId);
        var listed = JsonSerializer.Deserialize<JsonElement[]>(b.List)!;
        Assert.Equal(r2.RequestId, Assert.Single(listed).GetProperty("request").GetGuid());
    }

    [Fact]
    public void Two_taming_mods_each_get_their_own_holds_back_with_their_world()
    {
        var lists = new Dictionary<string, string>(StringComparer.Ordinal);
        var w = new FakeTamingWorld { WorldEpoch = 1, Now = 0 };
        var store = new TamingGateStore
        {
            Write = (mod, ops) =>
            {
                using var j = JsonDocument.Parse(ops);
                lists[mod] = j.RootElement.TryGetProperty("set", out var s) ? s.GetRawText() : "[]";
                return true;
            },
            Read = mod => lists.GetValueOrDefault(mod, "[]"), Now = () => w.Now, Mods = () => ["mod-a", "mod-b"], Epoch = () => w.WorldEpoch,
        };
        HashSet<Guid> In(string mod) =>
            JsonSerializer.Deserialize<JsonElement[]>(lists.GetValueOrDefault(mod, "[]"))!.Select(e => e.GetProperty("attempt").GetGuid()).ToHashSet();
        var (pa, pb) = (Guid.NewGuid(), Guid.NewGuid());
        store.Save(Hold(pa, 1, 600));
        store.Save(Hold(pb, 1, 600) with { Definition = "mod-b:cat" });
        var savedA = new Dictionary<string, string>(lists);
        Assert.Equal(new[] { pa }, In("mod-a"));
        Assert.Equal(new[] { pb }, In("mod-b"));
        // world B: both are forfeited as their world ended; B's lists carry neither
        w.WorldEpoch = 2;
        w.Now = 5;
        lists.Clear();
        store.Remove(new TameAttemptId(pa));
        store.Remove(new TameAttemptId(pb));
        Assert.Empty(store.Restore(2, 5));
        Assert.Empty(In("mod-a"));
        Assert.Empty(In("mod-b"));
        // back in A: each mod's saved list lands (mod-a's with a copy of mod-b's element in it). Each hold comes back under its
        // own mod, once, and each list is written again with that mod's holds only
        w.WorldEpoch = 3;
        w.Now = 10;
        lists.Clear();
        lists["mod-a"] = savedA["mod-a"].TrimEnd(']') + "," + savedA["mod-b"].TrimStart('[');
        lists["mod-b"] = savedA["mod-b"];
        var back = store.Restore(3, 10);
        Assert.Equal(new[] { pa, pb }.Order(), back.Select(h => h.Attempt.Value).Order());
        Assert.Equal("mod-b:cat", back.Single(h => h.Attempt.Value == pb).Definition);
        Assert.Equal(new[] { pa }, In("mod-a"));
        Assert.Equal(new[] { pb }, In("mod-b"));
        w.Now = 11;
        Assert.Empty(store.Restore(3, 11));
    }

    [Fact]
    public void A_list_that_is_never_the_mods_costs_one_write_a_check_and_none_after_the_window()
    {
        // the Gate takes none of the mod's writes (or another writer puts its element back each time): the list is never the
        // mod's holds. The store writes once a check while the window runs, never more, and reads nothing after it
        var (writes, reads) = (0, 0);
        var w = new FakeTamingWorld { WorldEpoch = 2, Now = 0 };
        var store = new TamingGateStore
        {
            Write = (_, _) => ++writes < 0,
            Read = _ =>
            {
                reads++;
                return """[{"note":"not a hold"}]""";
            },
            Now = () => w.Now, Mods = () => ["mod-a"], Epoch = () => w.WorldEpoch,
        };
        for (w.Now = 0; w.Now <= TamingGateStore.RestoreWindowSeconds + 30; w.Now++) Assert.Empty(store.Restore(2, w.Now));
        Assert.Equal((121, 121), (writes, reads));
    }

    [Fact]
    public void Another_mods_element_is_not_adopted()
    {
        var b = new Binder();
        var w = new FakeTamingWorld { WorldEpoch = 2, Now = 0 };
        var store = Store(b, w);
        var z = Guid.NewGuid();
        var other = Guid.NewGuid();
        // in the window: an element no save of this list holds (another taming mod's definition; not one of Kiln.Taming's
        // records) is not adopted, and the list is written again without it
        b.Land(Saved(z), Saved(other, definition: "mod-b:cat"), """{"note":"not a hold"}""");
        Assert.Equal(z, Assert.Single(store.Restore(2, 0)).Attempt.Value);
        Holds(b, z);
        // a time left that no hold has (more than the 24 hours a definition may hold) is held for 24 hours at most
        var far = Guid.NewGuid();
        b.Land(Saved(z), Saved(far, left: 1e9));
        w.Now = 1;
        Assert.Equal(1 + TamingEngine.MaxHoldRefundsSeconds, Assert.Single(store.Restore(2, 1)).Until);
        // after the window another writer's element of this mod is never read, and the mod's next write replaces it
        w.Now = TamingGateStore.RestoreWindowSeconds + 1;
        var late = Guid.NewGuid();
        b.Land(Saved(z), Saved(far), Saved(late));
        Assert.Empty(store.Restore(2, w.Now));
        store.Remove(new TameAttemptId(far));
        Holds(b, z);
    }
    // ---- R2-4 review 2: a host back in the same world (the menu, then Continue); a refund the stopping world refused; the
    // receipts kiln.item_costs says were given back; elements Kiln.Taming cannot read ----

    private static TamingFixture Engine(Binder b)
    {
        TamingFixture f = null!;
        f = new TamingFixture(new TamingGateStore
        {
            Write = b.Write, Read = b.Read, Now = () => f.World.Now, Mods = () => ["mod-a"], Epoch = () => f.World.WorldEpoch,
        }).With(Escrow());
        return f;
    }

    // world A: player A's refund is held (they left); returns A's list as A's save carries it
    private static (TamingProgress P, string SavedA) HeldInA(TamingFixture f, Binder b)
    {
        var p = f.Begin().Progress!;
        Assert.True(f.Advance(p, f.Stack(Bait)).Ok);
        f.World.Owners.Remove(f.A);
        f.Tick();
        Assert.Equal(1, f.Engine.HeldRefunds);
        Holds(b, p.Id.Value);
        return (p, b.List);
    }

    // the owner is in game: the hold is given back (a round, then its answer at the next tick)
    private static void OwnerBack(TamingFixture f, int tag)
    {
        f.World.Owners[f.A] = new TamingOwner(f.A, f.A.Entity, (ulong)tag, new WorldPosition(0, 0, 0));
        f.World.Now += 1.5;
        f.Tick();
        f.Tick();
    }

    [Fact]
    public void A_host_back_in_the_same_world_gets_the_hold_pending_at_its_stop_once_when_the_forfeit_comes_first()
    {
        var b = new Binder();
        var f = Engine(b);
        var (p, savedA) = HeldInA(f, b);
        // A again: its rows start empty (kiln.pets' reset); the new session's first tick forfeits the hold (WorldEnded), then
        // A's save lands. The hold ended only because its world did: A's save brings it back
        f.World.WorldEpoch = 2;
        f.World.Now += 0.25;
        b.NewWorld();
        f.Tick();
        Assert.Equal(TamingRefundsForfeitedEvent.WorldEnded, Assert.Single(f.Events.OfType<TamingRefundsForfeitedEvent>()).Cause);
        b.List = savedA;
        f.World.Now += 1;
        f.Tick();
        Assert.Equal(1, f.Engine.HeldRefunds);
        Holds(b, p.Id.Value);
        OwnerBack(f, 9);
        Assert.Equal(0, f.Engine.HeldRefunds);
        Assert.Single(f.Costs.RefundsTo);
        Assert.Equal(p.Id, Assert.Single(f.Events.OfType<TamingRefundsReturnedEvent>()).Attempt);
        Holds(b);
    }

    [Fact]
    public void A_host_back_in_the_same_world_gets_the_hold_pending_at_its_stop_once_when_the_save_lands_first()
    {
        var b = new Binder();
        var f = Engine(b);
        var (p, savedA) = HeldInA(f, b);
        // A again, and A's save is there at the new session's first check, which runs before the forfeit in the same tick: the
        // list keeps the save's copy while the old hold ends, and the save's copy is held from then on
        f.World.WorldEpoch = 2;
        f.World.Now += 1.5;
        b.NewWorld();
        b.List = savedA;
        f.Tick();
        Assert.Equal(TamingRefundsForfeitedEvent.WorldEnded, Assert.Single(f.Events.OfType<TamingRefundsForfeitedEvent>()).Cause);
        Holds(b, p.Id.Value);
        f.World.Now += 1;
        f.Tick();
        Assert.Equal(1, f.Engine.HeldRefunds);
        Holds(b, p.Id.Value);
        OwnerBack(f, 9);
        Assert.Equal(0, f.Engine.HeldRefunds);
        Assert.Single(f.Costs.RefundsTo);
        Assert.Single(f.Events.OfType<TamingRefundsReturnedEvent>());
        Holds(b);
        // and A once more with the same save: never again
        f.World.WorldEpoch = 3;
        f.World.Now += 0.25;
        b.NewWorld();
        b.List = savedA;
        for (var i = 0; i < 3; i++)
        {
            f.World.Now += 1;
            f.Tick();
        }
        Assert.Equal(0, f.Engine.HeldRefunds);
        Assert.Single(f.Costs.RefundsTo);
        Holds(b);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_refund_the_stopping_world_refused_comes_back_with_its_world_and_is_given_once(bool sameWorld)
    {
        var b = new Binder();
        var f = Engine(b);
        var (p, _) = HeldInA(f, b);
        // the owner is back in A's last second: a round is submitted, and A stops before its answer. kiln.item_costs answers it
        // in the next session: refused, the world ended (nothing was given back)
        f.Costs.RefundToAnswer = (paid, _, id) => new CostReceipt(paid.Item, paid.Taken, 0, false)
        {
            RequestId = id, RefundOf = paid.RequestId, Kind = CostKind.StackRefund, Refusal = CostRefusal.WorldEnded, Reason = "the server world closed",
        };
        f.World.Owners[f.A] = new TamingOwner(f.A, f.A.Entity, 7, new WorldPosition(0, 0, 0));
        f.World.Now += 1.5;
        f.Tick();
        Assert.Single(f.Costs.RefundsTo);
        var savedA = b.List;
        Holds(b, p.Id.Value);
        f.Costs.RefundToAnswer = null;
        f.World.Owners.Remove(f.A);
        if (!sameWorld)
        {
            // world B: the refused answer ends the hold there; B never holds it
            f.World.WorldEpoch = 2;
            f.World.Now += 0.25;
            b.NewWorld();
            f.Tick();
            Assert.Equal(0, f.Engine.HeldRefunds);
            f.World.Now += 1;
            f.Tick();
            Holds(b);
        }
        // A again (straight away, or after B), its save landing after the refused answer: the hold comes back and is given once
        f.World.WorldEpoch = sameWorld ? 2ul : 3ul;
        f.World.Now += 0.25;
        b.NewWorld();
        f.Tick();
        Assert.Equal(0, f.Engine.HeldRefunds);
        b.List = savedA;
        f.World.Now += 1;
        f.Tick();
        Assert.Equal(1, f.Engine.HeldRefunds);
        OwnerBack(f, 9);
        Assert.Equal(0, f.Engine.HeldRefunds);
        Assert.Equal(2, f.Costs.RefundsTo.Count);  // the refused round, then the one that gave it back
        var given = f.Events.OfType<TamingRefundsReturnedEvent>().SelectMany(e => e.Refunds).Where(r => r.Refund is { Committed: true }).ToArray();
        Assert.Single(given);
        Holds(b);
    }

    [Fact]
    public void A_receipt_answered_AlreadyRefunded_is_never_held_again()
    {
        var b = new Binder();
        var w = new FakeTamingWorld { WorldEpoch = 1, Now = 0 };
        var store = Store(b, w);
        var x = Guid.NewGuid();
        static CostReceipt Paid() => new(Bait, 1, 1, true) { RequestId = Guid.NewGuid(), Kind = CostKind.StackTake };
        var (r1, r2) = (Paid(), Paid());
        var hold = Hold(x, 1, 600) with { Paid = [r1, r2] };
        store.Save(hold);
        var savedA = b.List;
        // r1's refund: kiln.item_costs says it was given back already, or its refund runs or is uncertain. Never held again
        store.Save(hold with
        {
            Paid = [r2],
            Done = [new TamingRefund(r1, new CostReceipt(Bait, 1, 0, false) { RefundOf = r1.RequestId, Refusal = CostRefusal.AlreadyRefunded })],
        });
        w.WorldEpoch = 2;
        w.Now = 10;
        b.NewWorld();
        store.Remove(new TameAttemptId(x));
        Assert.Empty(store.Restore(2, 10));
        w.WorldEpoch = 3;
        w.Now = 20;
        b.NewWorld();
        b.List = savedA;
        var back = Assert.Single(store.Restore(3, 20));
        Assert.Equal(r2.RequestId, Assert.Single(back.Paid).RequestId);
    }

    [Fact]
    public void An_element_Kiln_Taming_cannot_read_costs_only_itself()
    {
        var b = new Binder();
        var w = new FakeTamingWorld { WorldEpoch = 2, Now = 0 };
        var store = Store(b, w);
        var (z, y) = (Guid.NewGuid(), Guid.NewGuid());
        // elements that are no objects (a number, a string, null, an array), and an object with a field of another type
        var odd = Saved(y).Replace("\"taken\":1", "\"taken\":\"one\"", StringComparison.Ordinal);
        Assert.Contains("\"taken\":\"one\"", odd, StringComparison.Ordinal);
        b.Land(Saved(z), "5", "\"text\"", "null", "[1,2]", odd);
        Assert.Equal(z, Assert.Single(store.Restore(2, 0)).Attempt.Value);
        Holds(b, z);  // written again without them
    }
}
