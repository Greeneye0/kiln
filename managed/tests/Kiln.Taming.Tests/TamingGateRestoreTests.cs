// SPDX-License-Identifier: MIT
// A world's saved held refunds that land after Kiln.Taming wrote its list (1.0 review 2, R2-4): the Gate hands a saved list
// back at a turn after the world loads, and that can be after Kiln.Taming's first tick of the session (a host's world switch,
// a hold made or ended in a world's first seconds). Whatever the save brings is adopted while the window runs, even after
// Kiln.Taming wrote; an attempt this process already held is never adopted again; Kiln.Taming's own writes are never held
// back; the window ends and nothing is read after it.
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
        // the host goes back to A: its save still holds the hold forfeited at the switch, never adopted again
        f.World.WorldEpoch = 3;
        f.World.Now += 0.25;
        b.NewWorld();
        b.Land(Saved(p.Id.Value, steam: f.A.SteamId, character: f.A.CharacterId));
        f.Tick();
        f.World.Now += 2;
        f.Tick();
        Assert.Equal(0, f.Engine.HeldRefunds);
        Holds(b);
        Assert.Single(f.Costs.RefundsTo);
        Assert.Single(f.Events.OfType<TamingRefundsForfeitedEvent>());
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
}
