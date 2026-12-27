// SPDX-License-Identifier: MIT
// Visuals.Seen and SeenGearChangedEvent on the kit: a mod sees a piece put on, a wing opened and a player who can't be read.
using Xunit;

namespace Kiln.TestKit.Tests;

public sealed class SeenGearFakeMod : Mod
{
    public readonly List<SeenGearChangedEvent> Seen = [];
    public override void OnLoad() => Events.On<SeenGearChangedEvent>(Seen.Add);
}

public sealed class SeenGearFakeTests
{
    [Fact]
    public void A_mod_follows_a_chest_piece_and_the_wing()
    {
        using var kiln = new KilnHarness();
        var loaded = kiln.Load<SeenGearFakeMod>(new ModManifest("seen-gear"));
        kiln.Boot();
        var player = kiln.Players.Join("Tester");
        kiln.Step(8);
        var mod = (SeenGearFakeMod)loaded.Instance!;
        Assert.Empty(mod.Seen);

        Assert.Equal(player.Entity, kiln.Visuals.Wear(player.Entity, VisualSlot.UpperBody, new ItemId(71)));
        kiln.Step(4);
        var chest = Assert.Single(mod.Seen);
        Assert.Equal((player.Entity, SeenGearState.OnBody, 71u, Slot.Chest),
            (chest.Player, chest.Now.State, chest.Now.Item.Value, chest.Now.AttachSlot));

        var wing = kiln.Visuals.OpenWing(player.Entity, new ItemId(60));
        kiln.Step(4);
        Assert.Equal(2, mod.Seen.Count);
        Assert.Equal((wing, wing, Slot.Root), (mod.Seen[1].Now.Entity, mod.Seen[1].Now.AttachTo, mod.Seen[1].Now.AttachSlot));
        kiln.Visuals.CloseWing(player.Entity);
        kiln.Step(4);
        Assert.Equal(SeenGearState.Empty, mod.Seen[2].Now.State);
        Assert.False(kiln.Entities.Exists(wing));

        kiln.Visuals.SetReadable(player.Entity, false);
        kiln.Step(4 * 5);
        Assert.Equal(SeenGearState.Unknown, mod.Seen[3].Now.State);
        Assert.Equal(4, mod.Seen.Count);
    }

    [Fact]
    public void A_look_a_mod_sets_is_what_is_seen_at_the_next_step()
    {
        using var kiln = new KilnHarness();
        var loaded = kiln.Load<SeenGearFakeMod>(new ModManifest("seen-gear"));
        kiln.Boot();
        var player = kiln.Players.Join("Tester");
        kiln.Visuals.Wear(player.Entity, VisualSlot.Head, new ItemId(70));
        kiln.Step(8);
        var mod = (SeenGearFakeMod)loaded.Instance!;
        Assert.Equal(70u, Assert.Single(mod.Seen).Now.Item.Value);
        kiln.As(loaded, () => Visuals.Set(player.Entity, VisualOverride.Show(VisualSlot.Head, new ItemId(77))));
        kiln.Step(2);
        Assert.Equal(77u, mod.Seen[1].Now.Item.Value);
        SeenGear now = default;
        kiln.As(loaded, () => now = Visuals.Seen(player.Entity, VisualSlot.Head));
        Assert.Equal(mod.Seen[1].Now, now);
    }
}
