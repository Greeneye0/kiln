// SPDX-License-Identifier: MIT
// Items.Salvage offline, over a made-up table: the layout shared with kiln_items.h, what a call asks kiln.items, and the
// answer arriving on a tick. The request in the player's input is native/services/items/tests/salvage_runtime_test.cpp.
using Kiln;
using Xunit;

namespace Kiln.ItemsTests;

[Collection("items table")]
public sealed class SalvageTests : IDisposable
{
    private sealed class Backend : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public nint Service(string name, uint minVersion) => 0;
        public void Log(ulong owner, LogLevel level, string text) { }
    }

    private sealed class Tick(Action stopped) : IDisposable
    {
        public void Dispose() => stopped();
    }

    private sealed class FakeTable : ISalvageTable
    {
        public readonly List<(ulong Owner, uint Player, ulong Slot, ulong Ticket)> Asked = [];
        public readonly Dictionary<ulong, (uint State, uint Item, (uint Item, uint Count)[] Got)> Answers = [];
        public int Answer = ItemsNative.Ok;
        private ulong _next = 1;

        public uint Status() => 1;

        public int Salvage(ulong owner, uint player, ulong slot, out ulong ticket)
        {
            ticket = 0;
            if (Answer != ItemsNative.Ok) return Answer;
            ticket = _next++;
            Asked.Add((owner, player, slot, ticket));
            Answers[ticket] = (ItemSalvageNative.Pending, 40, []);
            return ItemsNative.Ok;
        }

        public unsafe int Take(ulong ticket, out ItemSalvageNative.Result result)
        {
            result = default;
            if (!Answers.TryGetValue(ticket, out var answer)) return ItemsNative.NotFound;
            result.State = answer.State;
            result.Item = answer.Item;
            result.GotCount = (uint)answer.Got.Length;
            for (var i = 0; i < answer.Got.Length; i++)
            {
                result.Got[2 * i] = answer.Got[i].Item;
                result.Got[2 * i + 1] = answer.Got[i].Count;
            }
            if (answer.State != ItemSalvageNative.Pending) Answers.Remove(ticket);
            return ItemsNative.Ok;
        }
    }

    private readonly FakeTable _table = new();
    private readonly IKilnBackend _was = Kiln.Backend.Current;
    private readonly ModContext? _caller = HostAccess.Current;
    private readonly ModContext _a = HostAccess.CreateContext(new ModInfo("mod-a", "mod-a", "1", ""), 11, "");
    private readonly Func<string, bool> _capability = Items.SalvageCapabilityOn;
    private readonly Func<string, Action<ulong>, IDisposable?> _tick = Items.SalvageAddTick;
    private Action<ulong>? _step;
    private bool _on = true;

    public SalvageTests()
    {
        Kiln.Backend.Current = new Backend();
        Items.ResetSalvage();
        Items.SalvageTable = _table;
        Items.SalvageCapabilityOn = _ => _on;
        Items.SalvageAddTick = (_, step) =>
        {
            _step = step;
            return new Tick(() => _step = null);
        };
        HostAccess.Current = _a;
    }

    public void Dispose()
    {
        Items.ResetSalvage();
        Items.SalvageCapabilityOn = _capability;
        Items.SalvageAddTick = _tick;
        HostAccess.Current = _caller;
        Kiln.Backend.Current = _was;
    }

    private static readonly EntityId Player = new(7);
    private static readonly SlotId Slot = SlotId.Of(new EntityId(900), 3);

    [Fact]
    public unsafe void The_records_are_the_headers()
    {
        Assert.Equal(144, sizeof(ItemSalvageNative.Result));
        Assert.Equal(528, sizeof(ItemSalvageNative.Table));
    }

    [Fact]
    public async Task A_salvage_asks_kiln_items_and_answers_on_a_later_tick()
    {
        var first = Items.Salvage(Player, Slot);
        var second = Items.Salvage(Player, SlotId.Of(new EntityId(900), 4));
        Assert.Equal((11UL, 7u, Slot.Value), (_table.Asked[0].Owner, _table.Asked[0].Player, _table.Asked[0].Slot));
        Assert.NotNull(_step);
        _step!(1);
        Assert.False(first.IsCompleted);

        _table.Answers[_table.Asked[0].Ticket] = (1, 40, [(50, 6), (51, 1)]);
        _step!(2);
        var done = await first;
        Assert.Equal((SalvageOutcome.Salvaged, new ItemId(40)), (done.Outcome, done.Item));
        Assert.Equal([new SalvageGot(new ItemId(50), 6), new SalvageGot(new ItemId(51), 1)], done.Got);
        Assert.False(string.IsNullOrEmpty(done.DisplayName));
        Assert.False(string.IsNullOrEmpty(done.Got[0].DisplayName));
        Assert.False(second.IsCompleted);

        _table.Answers[_table.Asked[1].Ticket] = (2, 41, []);
        _step!(3);
        Assert.Equal((SalvageOutcome.Refused, 0), ((await second).Outcome, (await second).Got.Count));
        Assert.Null(_step);  // nothing waits: no tick
    }

    [Theory]
    [InlineData(3, SalvageOutcome.Gone)]
    [InlineData(4, SalvageOutcome.NotRun)]
    [InlineData(5, SalvageOutcome.Worn)]
    public async Task The_game_s_other_answers_come_through(int state, SalvageOutcome outcome)
    {
        var asked = Items.Salvage(Player, Slot);
        _table.Answers[_table.Asked[0].Ticket] = ((uint)state, 40, []);
        _step!(1);
        Assert.Equal(outcome, (await asked).Outcome);
    }

    [Fact]
    public async Task A_ticket_that_went_with_the_world_ends_as_not_run()
    {
        var asked = Items.Salvage(Player, Slot);
        _step!(1);  // pending: the piece is named
        _table.Answers.Clear();
        _step!(2);
        Assert.Equal((SalvageOutcome.NotRun, new ItemId(40)), ((await asked).Outcome, (await asked).Item));
    }

    [Fact]
    public void A_salvage_that_cannot_be_asked_says_so_and_asks_nothing()
    {
        Assert.Throws<ArgumentException>(() => { _ = Items.Salvage(EntityId.None, Slot); });
        Assert.Throws<ArgumentException>(() => { _ = Items.Salvage(Player, default); });
        foreach (var rc in new[] { ItemsNative.InvalidArgument, ItemsNative.NotFound })
        {
            _table.Answer = rc;
            Assert.Throws<ArgumentException>(() => { _ = Items.Salvage(Player, Slot); });
        }
        _table.Answer = ItemsNative.Unavailable;
        Assert.Throws<KilnUnavailableException>(() => { _ = Items.Salvage(Player, Slot); });
        _on = false;
        Assert.False(Items.SalvageAvailable);
        Assert.Throws<KilnUnavailableException>(() => { _ = Items.Salvage(Player, Slot); });
        Assert.Empty(_table.Asked);
        Assert.Null(_step);
    }
}
