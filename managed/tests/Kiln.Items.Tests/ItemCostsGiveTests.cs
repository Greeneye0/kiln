// SPDX-License-Identifier: MIT
// ItemCosts.Give and Arrival (0.2.0-dev.33.28): an item given to a player under a request id, over ItemCostsTests' made-up
// kiln.item_costs and a made-up character's own copy of the numbers. The same number after a crash gives nothing twice. The
// number is kept in the world's save and with the character, since a bag can come back older than the world: where the two
// disagree or nothing can be known the answer is "cannot tell", and asking again with the number gives (rather twice than
// lost). What the game does is the native service's own tests; what travels with a character is Kiln.Saves' ItemGivesTests.
using Kiln;
using Xunit;

namespace Kiln.ItemsTests;

public sealed unsafe class ItemCostsGiveTests : IDisposable
{
    private const uint Barding = 0xabcd, Other = 0x1234;
    private static readonly EntityRef Player = new(new EntityId(3), 77);
    private static readonly Guid Character = new("11111111-2222-3333-4444-555555555555");

    private sealed class Backend : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public nint Service(string name, uint minVersion) => 0;
        public void Log(ulong owner, LogLevel level, string text) { }
    }

    /// <summary>The character's own copy of the numbers: what travels with its bag.</summary>
    private sealed class Own : ItemCosts.Gives.ICharacters
    {
        public readonly Dictionary<Guid, int> Numbers = new();
        public bool Travels = true, Awaited;
        public ItemCosts.Gives.Holder? Of(EntityId player) => Travels && player == Player.Id ? new(0x11, Character, Awaited) : null;
        public int? Read(ItemCosts.Gives.Holder holder, Guid request) => Numbers.TryGetValue(request, out var n) ? n : null;
        public void Write(ItemCosts.Gives.Holder holder, Guid request, int taken) => Numbers[request] = taken;
    }

    private ItemCostsTests.FakeTable _table = new();
    private readonly Own _own = new();
    private readonly List<KilnEvent> _events = new();
    private readonly IKilnBackend _was = Kiln.Backend.Current;
    private readonly ModContext? _caller = HostAccess.Current;
    private bool _inGame = true;

    public ItemCostsGiveTests()
    {
        Kiln.Backend.Current = new Backend();
        Boot(_table);
        HostAccess.Current = HostAccess.CreateContext(new ModInfo("mod-a", "mod-a", "1", ""), 11, "");
    }

    private void Boot(ItemCostsTests.FakeTable table)
    {
        ItemCosts.Runtime.Reset();
        _table = table;
        ItemCosts.Runtime.Table = table;
        ItemCosts.Runtime.StacksOn = () => true;
        ItemCosts.Runtime.Sink = _events.Add;
        ItemCosts.Runtime.SessionOf = e => e == Player.Id ? (true, _inGame, 0x99ul) : (false, false, 0ul);
        ItemCosts.Runtime.Alive = _ => true;
        ItemCosts.Runtime.AddTick = (_, _) => new NoTick();
        ItemCosts.Gives.Characters = _own;
    }

    /// <summary>The server stops and starts again: a new process with a new table, which loads what was saved.</summary>
    private void Restart()
    {
        var saved = ItemCosts.Durable.Stage(settled: true);
        Boot(new ItemCostsTests.FakeTable { Epoch = 9 });
        ItemCosts.Durable.Restore(saved, exact: true);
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

    private Task<CostReceipt> Give(Guid id, int count = 2, uint item = Barding) => ItemCosts.Give(Player, new ItemId(item), count, id);

    private static ItemArrival Arrival(Guid id) => ItemCosts.Arrival(Player, id);

    private CostReceipt Settle(Task<CostReceipt> task, uint state = ItemCostsNative.Committed, uint taken = 2, uint refusal = 0, uint disposition = 0)
    {
        _table.Settle(_table.NextTicket - 1, state, taken: taken, refusal: refusal, disposition: disposition);
        ItemCosts.Runtime.Pump();
        return task.Result;
    }

    [Fact]
    public void A_give_puts_the_amount_into_the_players_inventories_under_its_request_id()
    {
        var id = Guid.NewGuid();
        Assert.Equal(ItemArrival.NotArrived, Arrival(id));
        var task = Give(id);
        var c = Assert.Single(_table.Submitted);
        // the native table's give-back: the game picks the slot, no expected count, and a native id of this attempt's own
        Assert.Equal((ItemCostsNative.StackRefund, 3u, 0ul, Barding, 0u, 2u, 0x99ul), (c.Kind, c.Holder, c.Slot, c.Item, c.ExpectedCount, c.Amount, c.CharacterSession));
        Assert.NotEqual(id, ItemCosts.RequestIdOf(c.RequestLo, c.RequestHi));
        Assert.Equal(ItemArrival.CannotTell, Arrival(id));  // on its way
        var r = Settle(task);
        Assert.Equal((CostKind.StackGive, id, new ItemId(Barding), 2, 2, true), (r.Kind, r.RequestId, r.Item, r.Requested, r.Taken, r.Committed));
        Assert.Equal(2, _own.Numbers[id]);
        Assert.Equal(ItemArrival.Arrived, Arrival(id));
        var given = Assert.Single(_events.OfType<ItemsGivenEvent>());  // what listens for given items hears of it
        Assert.Equal((Player.Id, new ItemId(Barding), 2, "mod-a", 0), (given.Target, given.Item, given.Count, given.Origin, given.Result.Changes.Count));
    }

    [Fact]
    public void The_same_number_gives_nothing_twice_also_after_a_restart()
    {
        var id = Guid.NewGuid();
        var first = Give(id);
        Assert.Same(first, Give(id));  // while it runs
        var r = Settle(first);
        Assert.Equal(r, Give(id).Result);
        Assert.Single(_table.Submitted);
        Restart();
        Assert.Equal(ItemArrival.Arrived, Arrival(id));
        var again = Give(id).Result;
        Assert.Equal((true, 2, CostKind.StackGive), (again.Committed, again.Taken, again.Kind));
        Assert.Empty(_table.Submitted);
    }

    [Fact]
    public void A_bag_older_than_the_world_cannot_tell_and_the_number_gives_again()
    {
        var id = Guid.NewGuid();
        Settle(Give(id));
        _own.Numbers.Clear();  // the character that came back never got it
        Restart();
        Assert.Equal(ItemArrival.CannotTell, Arrival(id));
        var task = Give(id);
        Assert.Single(_table.Submitted);
        Assert.True(Settle(task).Committed);
        Assert.Equal(ItemArrival.Arrived, Arrival(id));
    }

    [Fact]
    public void A_world_older_than_the_bag_gives_nothing()
    {
        var id = Guid.NewGuid();
        _own.Numbers[id] = 2;  // the world's save has no receipt of it
        Assert.Equal(ItemArrival.Arrived, Arrival(id));
        var r = Give(id).Result;
        Assert.Equal((true, 2, CostKind.StackGive, id), (r.Committed, r.Taken, r.Kind, r.RequestId));
        Assert.Empty(_table.Submitted);
    }

    [Fact]
    public void A_full_bag_gives_nothing_and_the_same_number_gives_later()
    {
        var id = Guid.NewGuid();
        var r = Settle(Give(id), ItemCostsNative.Refused, taken: 0, refusal: (uint)CostRefusal.NoRoom);
        Assert.Equal((false, CostRefusal.NoRoom, 0), (r.Committed, r.Refusal, r.Taken));
        Assert.Empty(_own.Numbers);
        Assert.Equal(ItemArrival.NotArrived, Arrival(id));
        var later = Give(id);
        Assert.Equal(2, _table.Submitted.Count);
        var (a, b) = (_table.Submitted[0], _table.Submitted[1]);
        Assert.NotEqual((a.RequestLo, a.RequestHi), (b.RequestLo, b.RequestHi));
        Assert.True(Settle(later).Committed);
        Assert.Equal(ItemArrival.Arrived, Arrival(id));
    }

    [Fact]
    public void A_part_that_fit_has_arrived_and_the_number_gives_no_more()
    {
        var id = Guid.NewGuid();
        var r = Settle(Give(id, count: 5), taken: 3, disposition: ItemCostsNative.Partial);
        Assert.Equal((true, 5, 3, CostDisposition.Partial), (r.Committed, r.Requested, r.Taken, r.Disposition));
        Assert.Equal(3, _own.Numbers[id]);
        Assert.Equal(r, Give(id, count: 5).Result);
        Assert.Single(_table.Submitted);
    }

    [Fact]
    public void An_uncertain_give_cannot_tell_and_the_number_gives_again()
    {
        var id = Guid.NewGuid();
        var r = Settle(Give(id), ItemCostsNative.Uncertain, taken: 0);
        Assert.Equal(CostState.Uncertain, r.State);
        Assert.Empty(_own.Numbers);
        Assert.Equal(ItemArrival.CannotTell, Arrival(id));
        Give(id);
        Assert.Equal(2, _table.Submitted.Count);
    }

    [Fact]
    public void A_give_still_waiting_at_the_save_never_ran_and_the_number_gives_after_the_restart()
    {
        var id = Guid.NewGuid();
        Give(id);
        Restart();
        Assert.Equal(ItemArrival.NotArrived, Arrival(id));
        Give(id);
        Assert.Single(_table.Submitted);
    }

    [Fact]
    public void While_the_players_own_copy_is_on_its_way_nothing_is_given()
    {
        var id = Guid.NewGuid();
        _own.Awaited = true;
        Assert.Equal(ItemArrival.CannotTell, Arrival(id));
        var r = Give(id).Result;
        Assert.Equal((false, CostRefusal.Busy), (r.Committed, r.Refusal));
        Assert.Empty(_table.Submitted);
        _own.Awaited = false;
        Give(id);
        Assert.Single(_table.Submitted);
    }

    [Fact]
    public void Where_nothing_travels_with_the_player_the_worlds_receipt_answers()
    {
        _own.Travels = false;
        var id = Guid.NewGuid();
        Settle(Give(id));
        Assert.Empty(_own.Numbers);
        Assert.Equal(ItemArrival.Arrived, Arrival(id));
        Give(id);
        Assert.Single(_table.Submitted);
    }

    [Fact]
    public void A_player_who_is_not_in_game_gets_nothing()
    {
        _inGame = false;
        var id = Guid.NewGuid();
        var r = Give(id).Result;
        Assert.Equal((false, CostRefusal.StaleSession), (r.Committed, r.Refusal));
        Assert.Equal(ItemArrival.CannotTell, Arrival(id));
        Assert.Empty(_table.Submitted);
    }

    [Fact]
    public void A_number_is_one_give_and_a_give_is_not_refunded()
    {
        var id = Guid.NewGuid();
        var r = Settle(Give(id));
        Assert.Equal(CostRefusal.RequestConflict, Give(id, count: 3).Result.Refusal);
        Assert.Equal(CostRefusal.RequestConflict, Give(id, item: Other).Result.Refusal);
        var stack = new ItemSelection(Player, SlotId.Of(new EntityId(2001), 3), new ItemId(Barding), 5, ItemInstanceRef.None);
        Assert.Equal(CostRefusal.RequestConflict, ItemCosts.Take(stack, 2, id).Result.Refusal);
        Assert.Throws<ArgumentException>(() => { _ = ItemCosts.Refund(r, Guid.NewGuid()); });
        Assert.Single(_table.Submitted);
        Assert.Throws<ArgumentException>(() => { _ = Give(Guid.Empty); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = Give(Guid.NewGuid(), count: 0); });
    }
}
