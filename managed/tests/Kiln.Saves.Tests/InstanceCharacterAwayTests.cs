// SPDX-License-Identifier: MIT
// A character that was played where this Kiln did not run (on an older Kiln, after going back from 1.0 to 33.x) and comes back:
// its file is newer than the last one this Kiln saw, and nothing was written about it in between. A value goes back to its own
// item, is set aside or waits; it is never lost without being listed, and never given to one of two items that look the same.
using System.Text.Json.Nodes;
using Xunit;
using static Kiln.InstanceHarness;

namespace Kiln;

[Collection("instance data")]
public sealed class InstanceCharacterAwayTests : IDisposable
{
    private static readonly InstanceFields Sword = Rec.Of(Rec.Sword, level: 5, durability: 60), Helm = Rec.Of(Rec.Ring, level: 15),
        Bow = Rec.Of(Rec.Bow, level: 9), Berries = Rec.Of(Rec.Can, durability: 0, durabilityMax: 0);

    private readonly InstanceHarness _h = new();
    private readonly bool? _open = InstanceData.CarriedOpen;
    private readonly InstanceKey<Kills> _travels;

    public InstanceCharacterAwayTests()
    {
        InstanceData.CarriedOpen = true;
        _travels = TestMods.As(_h.Mod, () => Store.Instances.Declare<Kills>(_h.Mod, "travels", new InstanceKeyOptions { Persist = Persist.Carried }));
    }

    public void Dispose()
    {
        InstanceData.CarriedOpen = _open;
        _h.Dispose();
    }

    private FakeInstanceWorld W => _h.World;

    /// <summary>Plays with <paramref name="item"/> in slot 10, puts a World value (7) and a Carried value (8) on it, saves and
    /// leaves; then the character is played elsewhere, which makes its file <paramref name="after"/>, and joins again.</summary>
    private EntityId Away(InstanceFields item, params (int Slot, InstanceFields Fields)[] after)
    {
        W.CharacterFiles[Hero] = [(256, Helm), (12, Bow)];
        W.RealLoaderOrder = true;
        var p = W.Join(Hero);
        _h.Tick();
        // made in a chest: on a player's item a Carried value waits until the visit's delivery is decided, which is not run here
        var made = W.Give(W.Chest(ChestTemplate, A), 1, item);
        _h.Tag(made, 7);
        _h.Get(made, _travels).Count = 8;
        W.Move(made, p, 10);
        _h.Tick();
        _h.Save(1);
        W.SendCharacter(p);
        W.BeginLeave(p);
        W.Step += 1;
        _h.Tick();
        _h.Save(2);
        W.SendCharacter(p);
        W.Crash(p);
        _h.Tick();
        _h.SaveFirstStagingOnly(3, SaveReason.Shutdown);
        _h.Restart(3, FakeInstanceWorld.Load(W.SaveGame()));
        W.RealLoaderOrder = true;
        W.CharacterFiles[Hero] = [.. after];
        W.FileIdentities.Remove(Hero);
        p = W.Join(Hero);
        _h.Tick();
        return p;
    }

    /// <summary>The two values on the item in this slot; null for one that is not there.</summary>
    private (int? World, int? Carried) On(EntityId p, int slot)
    {
        if (Store.Instances.LiveOf(W.At(p, slot)) is not { } live || !live.Values.ByMod.TryGetValue("sword-mod", out var keys)) return (null, null);
        int? Read(string key, bool carried) => keys.TryGetValue(key, out var s) && s.Carried == carried
            ? s.Value is Kills k ? k.Count : JsonNode.Parse(s.Json!)!["Count"]!.GetValue<int>() : null;
        return (Read("kills", false), Read("travels", true));
    }

    private ParkedState TheOneKept()
    {
        var kept = Assert.Single(_h.Parked());
        Assert.Equal(7, kept.Value!.Count);
        Assert.Equal(8, Assert.Single(TestMods.As(_h.Mod, () => InstanceData.Parked(_travels))).Value!.Count);
        return kept.State;
    }

    private void SetAsideIsSaid()
    {
        var said = Assert.Single(_h.Of<InstanceDataLostEvent>());
        Assert.Equal(InstanceLossReason.Ambiguous, said.Reason);
        Assert.Equal(["kills", "travels"], said.Keys.Order());
    }

    [Fact]
    public void AnUnchangedItemHasItsValuesAgain()
    {
        var p = Away(Sword, (256, Helm), (10, Sword), (12, Bow));
        Assert.Equal((7, 8), On(p, 10));
        Assert.Empty(_h.Parked());
        Assert.Empty(_h.Of<InstanceDataLostEvent>());
    }

    [Fact]
    public void AnItemThatWasUsedAndIsStillInItsSlotHasItsValuesAgain()
    {
        var p = Away(Sword, (256, Helm), (10, Sword with { Durability = 31 }), (12, Bow), (14, Berries));
        Assert.Equal((7, 8), On(p, 10));
        Assert.Empty(_h.Parked());
    }

    [Fact]
    public void AnItemMovedToAnotherSlotHasItsValuesAgain()
    {
        var p = Away(Sword, (256, Helm), (12, Bow), (20, Sword));
        Assert.Equal((7, 8), On(p, 20));
        Assert.Empty(_h.Parked());
        Assert.Empty(_h.Of<InstanceDataLostEvent>());
    }

    [Fact]
    public void AnItemMovedAwayWithALookAlikeInItsOldSlotIsSetAside()
    {
        var p = Away(Sword, (256, Helm), (10, Sword), (12, Bow), (20, Sword));
        Assert.Equal((null, null), On(p, 10));
        Assert.Equal((null, null), On(p, 20));
        Assert.Equal(ParkedState.SetAside, TheOneKept());
        SetAsideIsSaid();
    }

    [Fact]
    public void ASplitStackIsSetAside()
    {
        var p = Away(Berries with { Count = 5 }, (256, Helm), (10, Berries with { Count = 3 }), (12, Bow), (20, Berries with { Count = 2 }));
        Assert.Equal((null, null), On(p, 10));
        Assert.Equal((null, null), On(p, 20));
        Assert.Equal(ParkedState.SetAside, TheOneKept());
        SetAsideIsSaid();
    }

    [Fact]
    public void AnItemThatIsGoneLeavesItsValuesWaiting()
    {
        var p = Away(Sword, (256, Helm), (12, Bow));
        Assert.Equal((null, null), On(p, 12));
        Assert.Equal(ParkedState.Waiting, TheOneKept());
        Assert.Empty(_h.Of<InstanceDataLostEvent>());
    }

    /// <summary>The documented limit (docs/kiln/services/saves.md, "What nobody can detect"): the item was used up where no Kiln
    /// followed it, and the player has exactly one other of the same kind, level, perks, gem and dye. More durability is no
    /// sign of another item, since a repair does that too: the one item that fits gets the values.</summary>
    [Theory]
    [InlineData(10)]
    [InlineData(20)]
    public void TheOneItemThatFitsGetsTheValuesOfOneUsedUpElsewhere(int slot)
    {
        var p = Away(Sword, (256, Helm), (12, Bow), (slot, Sword with { Durability = 100 }));
        Assert.Equal((7, 8), On(p, slot));
        Assert.Empty(_h.Parked());
        Assert.Empty(_h.Of<InstanceDataLostEvent>());
    }
}
