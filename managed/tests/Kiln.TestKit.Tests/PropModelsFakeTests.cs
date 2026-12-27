// SPDX-License-Identifier: MIT
// Placed pieces' models (PropModels) in a harness.
using Xunit;

namespace Kiln.TestKit.Tests;

public sealed class PropModelsModA : Mod;

public sealed class PropModelsFakeTests
{
    private static readonly GameModelRef Full = GameModelRef.Prop("Bookshelf_Full");

    [Fact]
    public void A_placed_piece_changes_and_goes_back()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<PropModelsModA>(new ModManifest("props-a"));
        kiln.Boot();
        kiln.Spawned.AddTemplate("Prop_Bookshelf", TemplateKind.Prop);
        var seen = new List<PropModelChangedEvent>();
        kiln.As(mod, () => Events.On<PropModelChangedEvent>(seen.Add));
        var shelf = kiln.As(mod, () => Spawn.TryEntity("Prop_Bookshelf", new WorldPosition(1, 2, 3))).Entity.Id;
        kiln.Step();
        Assert.Equal(PropModelState.Own, Info().State);
        var own = Info().OwnModel;

        kiln.CreatureModels.Hold(shelf);
        kiln.As(mod, () => PropModels.Set(shelf, Full));
        kiln.Step(3);
        Assert.Equal(PropModelState.Loading, Info().State);
        Assert.Equal(own, Info().Model);
        Assert.Empty(seen);

        kiln.CreatureModels.Draw(shelf);
        kiln.Step(3);
        Assert.Equal(PropModelState.Chosen, Info().State);
        Assert.Equal(kiln.CreatureModels.ModelOf(Full), Info().Model);
        Assert.Equal((shelf, own, Info().Model), (Assert.Single(seen).Entity, seen[0].Before, seen[0].Now));
        Assert.Equal("Bookshelf", Info().DisplayName);

        kiln.As(mod, () => PropModels.Set(shelf, GameModelRef.None));
        kiln.Step(3);
        Assert.Equal(PropModelState.Own, Info().State);
        Assert.True(Info().Chosen.IsNone);
        Assert.Equal(2, seen.Count);

        PropModelInfo Info() => kiln.As(mod, () =>
        {
            Assert.True(PropModels.TryGet(shelf, out var info));
            return info;
        });
    }

    [Fact]
    public void With_the_capability_off_nothing_is_chosen()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<PropModelsModA>(new ModManifest("props-a"));
        kiln.Boot();
        kiln.Spawned.AddTemplate("Prop_Bookshelf", TemplateKind.Prop);
        var shelf = kiln.As(mod, () => Spawn.TryEntity("Prop_Bookshelf", new WorldPosition(1, 2, 3))).Entity.Id;
        kiln.Capabilities.Override(PropModels.Capability, false);
        kiln.Step();
        Assert.False(kiln.As(mod, () => PropModels.Available));
        Assert.True(kiln.As(mod, () => CreatureModels.Available));
        Assert.Throws<KilnUnavailableException>(() => kiln.As(mod, () => PropModels.Set(shelf, Full)));
        Assert.False(kiln.As(mod, () => PropModels.TryGet(shelf, out _)));
    }
}
