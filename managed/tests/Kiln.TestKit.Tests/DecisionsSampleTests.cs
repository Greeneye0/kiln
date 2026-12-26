// SPDX-License-Identifier: MIT
// The Decisions sample (mods/samples/Decisions): each player's choice applies to that player only. A player's entity id is
// their slot and the next player in it gets the same id, so a choice must go when its player leaves.
using Xunit;

namespace Kiln.TestKit.Tests;

public sealed class DecisionsSampleTests
{
    private static string Said(CommandResult r) => string.Join("\n", r.Error is null ? r.Output : r.Output.Append(r.Error));

    [Fact]
    public void A_watch_of_a_player_who_left_is_not_the_next_player_in_their_slots()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.LoadFolder(TestMods.Folder("Decisions"));
        var ada = kiln.Players.Join("Ada", 76561198000000911);
        kiln.Step(2);
        var first = Said(kiln.RunCommand(ada, "watchme"));
        Assert.True(first.Contains("watching", StringComparison.Ordinal), first + "\n" + string.Join("\n", kiln.LogsOf(mod).Select(l => l.Text)));
        ada.Leave();
        kiln.Step(2);
        var bo = kiln.Players.Join("Bo", 76561198000000912);
        kiln.Step(2);
        Assert.Equal(ada.Entity, bo.Entity);  // her slot, her id
        // Bo never asked: his first /watchme starts a watch of his own, it does not end hers
        Assert.StartsWith("watching", Said(kiln.RunCommand(bo, "watchme")), StringComparison.Ordinal);
    }
}
