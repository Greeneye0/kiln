// SPDX-License-Identifier: MIT
// Visuals.Seen and SeenGearChangedEvent on the kit: a mod sees a piece put on, a wing opened and a player who can't be read.
using Xunit;

namespace Kiln.TestKit.Tests;

public sealed class SeenGearFakeMod : Mod;

public sealed class SeenGearFakeTests
{
    [Fact]
    public void A_mod_follows_a_chest_piece_and_the_wing()
    {
        using var kiln = new KilnHarness();
        var loaded = kiln.Load<SeenGearFakeMod>(new ModManifest("seen-gear"));
        kiln.Boot();
        kiln.Step();
        var seen = new List<SeenGearChangedEvent>();
        kiln.As(loaded, () => Events.On<SeenGearChangedEvent>(seen.Add));
        var player = kiln.Players.Join("Tester");
        kiln.Step(8);
        Assert.Empty(seen);

        Assert.Equal(player.Entity, kiln.Visuals.Wear(player.Entity, VisualSlot.UpperBody, new ItemId(71)));
        kiln.Step(4);
        var chest = Assert.Single(seen);
        Assert.Equal((player.Entity, SeenGearState.OnBody, 71u, Slot.Chest),
            (chest.Player, chest.Now.State, chest.Now.Item.Value, chest.Now.AttachSlot));

        var wing = kiln.Visuals.OpenWing(player.Entity, new ItemId(60));
        kiln.Step(4);
        Assert.Equal(2, seen.Count);
        Assert.Equal((wing, wing, Slot.Root), (seen[1].Now.Entity, seen[1].Now.AttachTo, seen[1].Now.AttachSlot));
        kiln.Visuals.CloseWing(player.Entity);
        kiln.Step(4);
        Assert.Equal(SeenGearState.Empty, seen[2].Now.State);
        Assert.False(kiln.Entities.Exists(wing));

        kiln.Visuals.SetReadable(player.Entity, false);
        kiln.Step(4 * 5);
        Assert.Equal(SeenGearState.Unknown, seen[3].Now.State);
        Assert.Equal(4, seen.Count);
    }

    [Fact]
    public void A_look_a_mod_sets_is_what_is_seen_at_the_next_step()
    {
        using var kiln = new KilnHarness();
        var loaded = kiln.Load<SeenGearFakeMod>(new ModManifest("seen-gear"));
        kiln.Boot();
        kiln.Step();
        var seen = new List<SeenGearChangedEvent>();
        kiln.As(loaded, () => Events.On<SeenGearChangedEvent>(seen.Add));
        var player = kiln.Players.Join("Tester");
        Assert.Throws<ArgumentException>(() => kiln.Visuals.Wear(player.Entity, VisualSlot.Head, new ItemId(70)));  // not in game yet
        kiln.Step();
        kiln.Visuals.Wear(player.Entity, VisualSlot.Head, new ItemId(70));
        kiln.Step(8);
        Assert.Equal(70u, Assert.Single(seen).Now.Item.Value);
        kiln.As(loaded, () => Visuals.Set(player.Entity, VisualOverride.Show(VisualSlot.Head, new ItemId(77))));
        kiln.Step(2);
        Assert.Equal(77u, seen[1].Now.Item.Value);
        SeenGear now = default;
        kiln.As(loaded, () => now = Visuals.Seen(player.Entity, VisualSlot.Head));
        Assert.Equal(seen[1].Now, now);
    }
}
