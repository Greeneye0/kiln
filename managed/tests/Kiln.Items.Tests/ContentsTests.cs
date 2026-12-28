// SPDX-License-Identifier: MIT
// ContainerContentsEvent (1.0.0): the mirror's layout against kiln_items_received.h v4, the events built from native rows, and
// the whole way on the test kit (subscribe, change, one event per container and step). What the game's commit says is
// native/services/items/tests/contents_test.cpp (the rule) and move_test.cpp "received" (the hook).
using System.Runtime.InteropServices;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.ItemsTests;

public sealed class ContentsTests
{
    private const ulong AdaSteam = 76561198000000101, BoSteam = 76561198000000102;

    [Fact]
    public unsafe void The_mirror_has_the_headers_layout()
    {
        Assert.Equal((48, 56), (sizeof(ReceivedNative.ContentsRow), sizeof(ReceivedNative.TableV4)));
        Assert.Equal(16, (int)Marshal.OffsetOf<ReceivedNative.ContentsRow>(nameof(ReceivedNative.ContentsRow.Player)));
        Assert.Equal(24, (int)Marshal.OffsetOf<ReceivedNative.ContentsRow>(nameof(ReceivedNative.ContentsRow.Owner)));
        Assert.Equal(32, (int)Marshal.OffsetOf<ReceivedNative.ContentsRow>(nameof(ReceivedNative.ContentsRow.Step)));
        Assert.Equal(48, (int)Marshal.OffsetOf<ReceivedNative.TableV4>(nameof(ReceivedNative.TableV4.ListenContents)));
    }

    [Fact]
    public void Rows_of_one_container_make_one_event()
    {
        ReceivedNative.ContentsRow[] rows =
        [
            new() { Container = 5000, Item = 1, Came = 10, Player = 3, Step = 7 },
            new() { Container = 5000, Item = 2, Came = 1, Went = 1, Player = 3, Step = 7, Flags = ReceivedNative.ContentsIncomplete },
            new() { Container = 5001, Item = 1, Went = 4, Player = 9, Step = 7, Flags = ReceivedNative.ContentsManyPlayers },
            new() { Container = 5002, Item = 1, Went = uint.MaxValue, Step = 7, Flags = ReceivedNative.ContentsByKiln },
        ];
        var events = ContainerContents.Of(rows, new ItemsReceived.ModNames());

        Assert.Equal([5000u, 5001u, 5002u], events.Select(e => e.Container.Value));
        Assert.Equal([new ItemCount(new ItemId(1), 10), new ItemCount(new ItemId(2), 1)], events[0].Came);
        Assert.Equal([new ItemCount(new ItemId(2), 1)], events[0].Went);
        Assert.Equal((new EntityId(3), false, true, null, 7ul), (events[0].Player, events[0].SeveralPlayers, events[0].Incomplete, events[0].Mod, events[0].Step));
        Assert.Equal((10, 0, 0), (events[0].NetOf(new ItemId(1)), events[0].NetOf(new ItemId(2)), events[0].NetOf(new ItemId(99))));
        Assert.True(events[0].Involves(new EntityId(5000)) && events[0].Involves(new EntityId(3)) && !events[0].Involves(EntityId.None));
        Assert.True(events[1].SeveralPlayers && events[1].Player.IsNone && !events[1].Involves(EntityId.None));
        Assert.Equal((int.MaxValue, "kiln"), (events[2].Went[0].Count, events[2].Mod));
        Assert.All(events, e => Assert.NotEmpty(e.ToString()));
    }

    [Fact]
    public void One_event_per_container_and_step_whoever_changed_it()
    {
        using var kiln = new KilnHarness();
        var ada = kiln.Players.Join("Ada", AdaSteam, position: new WorldPosition(0, 0, 0));
        var bo = kiln.Players.Join("Bo", BoSteam, position: new WorldPosition(1, 0, 0));
        kiln.Step();
        var twigs = kiln.Items.AddItem("Material_T1_Twigs", 50);
        var sword = kiln.Items.AddItem("Weapon_Sword", 1, ItemCategory.Weapons, gear: true);
        var chest = kiln.Items.AddContainer(kiln.Entities.Create(new WorldPosition(2, 0, 0)), 2);
        var other = kiln.Items.AddContainer(kiln.Entities.Create(new WorldPosition(3, 0, 0)));
        chest.Put(twigs, 5);
        ada.Inventory.Put(twigs, 200);
        ada.Inventory.Put(sword);
        bo.Inventory.Put(twigs, 10);
        Assert.True(kiln.Run(() => Items.ContentsEventsAvailable));

        var seen = new List<ContainerContentsEvent>();
        using var on = kiln.Run(() => Events.On<ContainerContentsEvent>(seen.Add));
        kiln.Step(2);
        Assert.Empty(seen);  // what was there when somebody began to listen is no change

        // a player's drags: 120 in three stacks and a sword in one step
        ada.Inventory.MoveTo(chest, twigs, 60);
        ada.Inventory.MoveTo(chest, twigs, 60);
        ada.Inventory.MoveTo(chest, sword);
        kiln.Step();
        var e = Assert.Single(seen);
        Assert.Equal((chest.Owner, ada.Entity, 120, 1), (e.Container, e.Player, e.NetOf(twigs), e.NetOf(sword)));
        Assert.Empty(e.Went);

        // in and out again in one step: nothing; a move inside nothing either
        seen.Clear();
        ada.Inventory.MoveTo(chest, twigs, 7);
        chest.MoveTo(ada.Inventory, twigs, 7);
        chest.MoveTo(ada.Inventory, sword);
        ada.Inventory.MoveTo(chest, sword);
        kiln.Step(2);
        Assert.Empty(seen);

        // two players, two containers, and a move between containers that names nobody
        bo.Inventory.MoveTo(chest, twigs, 1);
        ada.Inventory.MoveTo(chest, twigs, 1);
        chest.MoveTo(other, twigs, 20);
        kiln.Step();
        Assert.Equal(2, seen.Count);
        Assert.True(seen[0].SeveralPlayers && seen[0].Player.IsNone);
        Assert.Equal((-18, 20), (seen[0].NetOf(twigs), seen[1].NetOf(twigs)));
        Assert.True(seen[1].Player.IsNone && !seen[1].SeveralPlayers);

        // a Kiln call, and the test's hand, which is none
        seen.Clear();
        var given = kiln.Run(() => Items.Give(other.Owner, twigs, 3));
        chest.Put(twigs, 30);
        kiln.Step(2);
        Assert.Equal(ItemsStatus.Done, given.Result.Status);
        Assert.Equal((other.Owner, 3, "kiln"), (Assert.Single(seen).Container, seen[0].NetOf(twigs), seen[0].Mod));

        // nobody listens: the native listener ends, and what happened meanwhile is not told later
        seen.Clear();
        on.Dispose();
        kiln.Step(2);
        ada.Inventory.MoveTo(chest, twigs, 1);
        kiln.Step(2);
        using var again = kiln.Run(() => Events.On<ContainerContentsEvent>(seen.Add));
        kiln.Step(2);
        Assert.Empty(seen);
    }

    [Fact]
    public void A_failed_listener_stays_unavailable_when_the_build_supports_it()
    {
        using var kiln = new KilnHarness();
        kiln.Step();
        using var sub = kiln.Run(() => Events.On<ContainerContentsEvent>(static _ => { }));
        try
        {
            kiln.Capabilities.Override("items.contents", false);
            kiln.Step();
            kiln.Capabilities.Override("items.contents", true);
            Assert.False(kiln.Run(() => Items.ContentsEventsAvailable));
        }
        finally
        {
            ContainerContents.ResetForTests();
        }
    }

    [Fact]
    public void A_test_that_switched_the_row_off_leaves_nothing_behind()
    {
        using (var kiln = new KilnHarness())
        {
            kiln.Step();
            Assert.True(kiln.Run(() => Items.ContentsEventsAvailable));
            kiln.Capabilities.Override("items.contents", false, "off in this test");
            Assert.False(kiln.Run(() => Items.ContentsEventsAvailable));
            Assert.Equal("off in this test", kiln.Run(() => Capabilities.Get("items.contents").ReasonText));
            kiln.Capabilities.ClearOverride("items.contents");
            Assert.True(kiln.Run(() => Items.ContentsEventsAvailable));
            kiln.Capabilities.Override("items.contents", false);
        }
        using var next = new KilnHarness();
        next.Step();
        Assert.True(next.Run(() => Items.ContentsEventsAvailable));
    }

    [Fact]
    public void One_kind_or_one_container_only()
    {
        using var kiln = new KilnHarness();
        var ada = kiln.Players.Join("Ada", AdaSteam, position: new WorldPosition(0, 0, 0));
        kiln.Step();
        var twigs = kiln.Items.AddItem("Material_T1_Twigs", 50);
        ada.Inventory.Put(twigs, 50);
        var shelf = kiln.Items.AddContainer(kiln.Entities.Create(new WorldPosition(2, 0, 0)));
        var chest = kiln.Items.AddContainer(kiln.Entities.Create(new WorldPosition(3, 0, 0)));
        var kind = Guid.NewGuid();
        ContainerContents.TestTemplate = e => e == shelf.Owner ? kind : e == chest.Owner ? Guid.NewGuid() : null;
        try
        {
            List<EntityId> kinds = [], ones = [];
            using var a = kiln.Run(() => Items.OnContentsChanged(kind, e => kinds.Add(e.Container)));
            using var b = kiln.Run(() => Events.On<ContainerContentsEvent>(e => ones.Add(e.Container), EventFilter.ForEntity(chest.Owner)));
            kiln.Step(2);
            ada.Inventory.MoveTo(shelf, twigs, 2);
            ada.Inventory.MoveTo(chest, twigs, 2);
            kiln.Step();
            Assert.Equal([shelf.Owner], kinds);
            Assert.Equal([chest.Owner], ones);
            Assert.Throws<ArgumentException>(() => kiln.Run(() => Items.OnContentsChanged(Guid.Empty, _ => { })));
        }
        finally
        {
            ContainerContents.TestTemplate = null;
        }
    }
}
