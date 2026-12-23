// SPDX-License-Identifier: MIT
// Held taming refunds through the Gate save (lane G7, owner 11-27): TamingGateStore writes each taming mod's held refunds as
// one list (petState taming.heldRefunds, list ops), and in a new world session reads the list the Gate's load handed back,
// so the holds go on with the time they had left; the refunds of a restored hold are given back as new items.
using System.Text.Json;
using Kiln;
using Xunit;
using static Kiln.TamingTests.TamingFixture;

namespace Kiln.TamingTests;

public sealed class TamingGateStoreTests
{
    // the Gate as the store sees it: one list per mod (what kiln.pets' binder keeps; the save carries it over a restart)
    private sealed class FakeGate
    {
        public readonly Dictionary<string, string> Lists = new(StringComparer.Ordinal);
        public readonly List<string> Writes = new();
        public bool Apply(string mod, string ops)
        {
            Writes.Add($"{mod}: {ops}");
            using var j = JsonDocument.Parse(ops);
            if (j.RootElement.TryGetProperty("clear", out _)) Lists[mod] = "[]";
            else Lists[mod] = j.RootElement.GetProperty("set").GetRawText();
            return true;
        }
    }

    private static TamingGateStore Store(FakeGate gate, FakeTamingWorld world, Func<IEnumerable<string>> mods) => new()
    {
        Write = gate.Apply, Read = mod => gate.Lists.TryGetValue(mod, out var l) ? l : null, Now = () => world.Now, Mods = mods,
    };

    private static TamingDefinition Escrow() =>
        Def(new FeedStep(Bait, 1), new FeedStep(Bait, 1)) with { Refund = TamingRefundPolicy.Escrow, HoldRefunds = TimeSpan.FromSeconds(600) };

    [Fact]
    public void A_held_refund_is_written_as_its_mods_list_and_goes_on_after_a_restart()
    {
        var gate = new FakeGate();
        var world1 = new FakeTamingWorld();
        var f = new TamingFixture(Store(gate, world1, () => ["mod-a"])).With(Escrow());
        var p = f.Begin().Progress!;
        Assert.True(f.Advance(p, f.Stack(Bait)).Ok);
        f.World.Owners.Remove(f.A);  // the owner left: the attempt fails and its refund is held
        f.Tick();
        Assert.Equal(1, f.Engine.HeldRefunds);
        var saved = Assert.Single(JsonSerializer.Deserialize<JsonElement[]>(gate.Lists["mod-a"])!);
        Assert.Equal("0xb59dfc2c", saved.GetProperty("item").GetString());
        Assert.Equal(p.Id.Value, saved.GetProperty("attempt").GetGuid());
        Assert.Equal(f.A.SteamId, saved.GetProperty("steamId").GetUInt64());
        Assert.InRange(saved.GetProperty("secondsLeft").GetDouble(), 590, 600);

        // a restart: a new process (a new engine, an empty store) in a new world session; the Gate's load handed the list back
        var world2 = new FakeTamingWorld { WorldEpoch = 2, Now = 5 };
        var store2 = Store(gate, world2, () => ["mod-a"]);
        var costs2 = new FakeTamingCosts();
        var events = new List<KilnEvent>();
        var again = new TamingEngine(world2, costs2, store2) { Tell = events.Add, Ask = ev => ev };
        again.Define(Escrow(), "mod-a");
        Assert.Equal(0, again.HeldRefunds);
        again.Tick();
        Assert.Equal(1, again.HeldRefunds);  // restored: the same attempt, owner and items, the time it had left from now
        Assert.Empty(events.OfType<TamingRefundsForfeitedEvent>());
        // the owner comes back: given back (a receipt of no ledger of this process: the costs' RefundTo decides how)
        world2.Owners[f.A] = new TamingOwner(f.A, f.A.Entity, 9, new WorldPosition(0, 0, 0));
        world2.Now += 2;
        again.Tick();
        again.Tick();
        var refund = Assert.Single(costs2.RefundsTo);
        Assert.Equal(0ul, refund.Paid.WorldEpoch);  // restored receipts carry no world: RefundTo gives new items for them
        Assert.Single(events.OfType<TamingRefundsReturnedEvent>());
        Assert.Equal("[]", gate.Lists["mod-a"]);  // given back: the mod's list is cleared
    }

    [Fact]
    public void A_list_not_restored_yet_is_not_overwritten_and_a_hold_out_of_time_is_forfeited()
    {
        var gate = new FakeGate();
        gate.Lists["mod-a"] = """[{"item":"0xb59dfc2c","taken":1,"requested":1,"kind":"StackTake","request":"6f0e2c1a-0000-4000-8000-000000000001","attempt":"6f0e2c1a-0000-4000-8000-0000000000a1","steamId":76561198000000001,"character":"6f0e2c1a-0000-4000-8000-0000000000c1","definition":"mod-a:wolf","secondsLeft":3}]""";
        var world = new FakeTamingWorld { WorldEpoch = 3, Now = 0 };
        var store = Store(gate, world, () => ["mod-a"]);
        store.Restore(3, 0);  // the session starts (the list is there: restored)
        var held = TamingGateStore.Parse(gate.Lists["mod-a"], 3, 0);
        var h = Assert.Single(held);
        Assert.Equal((3ul, 3.0, "mod-a:wolf"), (h.WorldEpoch, h.Until, h.Definition));
        Assert.Empty(TamingGateStore.Parse("not json", 3, 0));
        // a hold whose time ran out while the server was down: forfeited as Expired at the first check
        var engine = new TamingEngine(world, new FakeTamingCosts(), Store(gate, world, () => ["mod-a"])) { Tell = _ => { }, Ask = ev => ev };
        var events = new List<KilnEvent>();
        engine.Tell = events.Add;
        world.Now = 1;
        engine.Tick();
        Assert.Equal(1, engine.HeldRefunds);
        world.Now = 10;
        engine.Tick();
        Assert.Equal(TamingRefundsForfeitedEvent.Expired, Assert.Single(events.OfType<TamingRefundsForfeitedEvent>()).Cause);
    }

    [Fact]
    public void A_hold_saved_without_a_Steam_id_is_returned_when_the_player_later_has_one_over_a_restart()
    {
        var gate = new FakeGate();
        var world1 = new FakeTamingWorld();
        var f = new TamingFixture(Store(gate, world1, () => ["mod-a"])).With(Escrow());
        var noSteam = new PlayerRef(0, Guid.NewGuid(), new EntityRef(new EntityId(30), 1));
        f.World.Owners[noSteam] = new TamingOwner(noSteam, noSteam.Entity, 12, new WorldPosition(0, 0, 0));
        var p = f.Begin(who: noSteam).Progress!;
        Assert.True(f.Advance(p, f.Stack(Bait, owner: noSteam), who: noSteam).Ok);
        f.World.Owners.Remove(noSteam);
        f.Tick();
        Assert.Equal(1, f.Engine.HeldRefunds);
        var saved = Assert.Single(JsonSerializer.Deserialize<JsonElement[]>(gate.Lists["mod-a"])!);
        Assert.Equal(0ul, saved.GetProperty("steamId").GetUInt64());
        Assert.Equal(noSteam.CharacterId, saved.GetProperty("character").GetGuid());

        // after restart, the same character rejoins with a known Steam id: first try fails NoRoom (upgrading the saved
        // Steam id without duplicating the hold), second try returns the refund once and clears the Gate list
        var world2 = new FakeTamingWorld { WorldEpoch = 2, Now = 5 };
        var store2 = Store(gate, world2, () => ["mod-a"]);
        var room = false;
        var costs2 = new FakeTamingCosts
        {
            RefundToAnswer = (paid, holder, id) => room
                ? new CostReceipt(paid.Item, paid.Taken, paid.Taken, true) { RequestId = id, RefundOf = paid.RequestId, Kind = CostKind.StackRefund }
                : new CostReceipt(paid.Item, paid.Taken, 0, false) { RequestId = id, RefundOf = paid.RequestId, Kind = CostKind.StackRefund, Refusal = CostRefusal.NoRoom },
        };
        var events = new List<KilnEvent>();
        var again = new TamingEngine(world2, costs2, store2) { Tell = events.Add, Ask = ev => ev };
        again.Define(Escrow(), "mod-a");
        again.Tick();
        Assert.Equal(1, again.HeldRefunds);

        var withSteam = new PlayerRef(76561198000000099, noSteam.CharacterId, new EntityRef(new EntityId(31), 2));
        world2.Owners[withSteam] = new TamingOwner(withSteam, withSteam.Entity, 13, new WorldPosition(0, 0, 0));
        world2.Now += 2;
        again.Tick();
        again.Tick();
        Assert.Single(costs2.RefundsTo);
        Assert.Equal(1, again.HeldRefunds);
        var upgraded = Assert.Single(JsonSerializer.Deserialize<JsonElement[]>(gate.Lists["mod-a"])!);
        Assert.Equal(withSteam.SteamId, upgraded.GetProperty("steamId").GetUInt64());

        room = true;
        world2.Now += 4;
        again.Tick();
        again.Tick();
        Assert.Equal(2, costs2.RefundsTo.Count);
        Assert.Equal(withSteam.Entity, costs2.RefundsTo[1].Holder);
        var returned = Assert.Single(events.OfType<TamingRefundsReturnedEvent>());
        Assert.Equal(withSteam.SteamId, returned.Owner.SteamId);
        Assert.Equal(0, again.HeldRefunds);
        Assert.Equal("[]", gate.Lists["mod-a"]);
        world2.Now += 10;
        again.Tick();
        Assert.Equal(2, costs2.RefundsTo.Count);
    }

    [Fact]
    public void Keys_are_stable_per_mod()
    {
        Assert.Equal(TamingGateStore.RecordOf("Mod-A"), TamingGateStore.RecordOf("mod-a"));
        Assert.NotEqual(TamingGateStore.KeyOf(TamingGateStore.RecordOf("mod-a")), TamingGateStore.KeyOf(TamingGateStore.RecordOf("mod-b")));
        Assert.StartsWith("petState[pet:", TamingGateStore.RefOf("mod-a"));
        Assert.Equal("mod-a", TamingGateStore.ModOf("mod-a:wolf"));
    }
}
