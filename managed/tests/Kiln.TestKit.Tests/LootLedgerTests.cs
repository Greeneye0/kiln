// SPDX-License-Identifier: MIT
// The LootLedger sample (mods/samples/LootLedger): a player's ledger is theirs. A player's entity id is their slot and the
// next player in it gets the same id, so the ledger of a player who left must not be shown to whoever comes next.
using System.Reflection;
using Xunit;

namespace Kiln.TestKit.Tests;

public sealed class LootLedgerTests
{
    private static string Said(CommandResult r) => string.Join("\n", r.Error is null ? r.Output : r.Output.Append(r.Error));

    // the event as kiln.items raises it for an item that entered a player's inventory (its constructor is Kiln's own)
    private static ItemsReceivedEvent Received(EntityId player, ItemId item, int count) =>
        (ItemsReceivedEvent)typeof(ItemsReceivedEvent).GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance).Single().Invoke(
        [
            player, item, count, default(SlotId), EntityId.None, default(ItemInstanceRef), null, null, ReceivedKind.Created,
            EntityId.None, false, null, 1UL, default(ItemInstanceRef), SourceOrigin.Unknown, null,
            0UL, GatherSource.None, false,
        ]);

    [Fact]
    public void The_ledger_of_a_player_who_left_is_not_shown_to_the_next_player_in_their_slot()
    {
        using var kiln = new KilnHarness();
        kiln.LoadFolder(TestMods.Folder("LootLedger"));
        var wood = kiln.Items.AddItem("Wood", 100);
        var ada = kiln.Players.Join("Ada", 76561198000000901);
        kiln.Step(2);
        kiln.Run(() => Events.Post(Received(ada.Entity, wood, 5)));
        kiln.Step(1);
        Assert.Contains("5 x", Said(kiln.RunCommand(ada, "ledger")));
        ada.Leave();
        kiln.Step(2);
        var bo = kiln.Players.Join("Bo", 76561198000000902);
        kiln.Step(2);
        Assert.Equal(ada.Entity, bo.Entity);  // her slot, her id
        Assert.Equal("nothing yet", Said(kiln.RunCommand(bo, "ledger")));
    }
}
