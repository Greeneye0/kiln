// SPDX-License-Identifier: MIT
// TestKit harness facade for creature models (KilnHarness.CreatureModels, since 0.2.0-dev.33.28).
namespace Kiln.TestKit;

public sealed partial class KilnHarness
{
    private HarnessCreatureModels? _creatureModels;

    /// <summary>The fake game's creature models (<see cref="global::Kiln.CreatureModels"/>, <c>CreatureRef.Model</c>,
    /// <c>CreatureSpawnOptions.Model</c>): what is drawn, what still loads and what is refused.</summary>
    public HarnessCreatureModels CreatureModels => _creatureModels ??= new HarnessCreatureModels(this);
}

/// <summary>Why the fake game keeps a creature's own look (<see cref="HarnessCreatureModels.Refuse"/>). The first two
/// and the last make setting the model throw <see cref="ArgumentException"/>, as the game does; the others show as
/// <see cref="CreatureModelState.Refused"/> afterwards.</summary>
public enum FakeCreatureModelRefusal
{
    /// <summary>This game has no such model.</summary>
    UnknownModel = 1,
    /// <summary>The model has another skeleton than the creature's own.</summary>
    Skeleton = 2,
    /// <summary>The model wasn't loaded after 10 seconds.</summary>
    NotLoaded = 3,
    /// <summary>The game couldn't load the model.</summary>
    LoadFailed = 4,
    /// <summary>The game kept the old body.</summary>
    NotSwapped = 5,
    /// <summary>The creature's own model can't be named.</summary>
    NoOwnModel = 6,
}

/// <summary>Scripts and reads the fake game's creature models. The harness stands for a host that draws: a model set on
/// a creature is drawn at the next step (with <c>CreatureModelChangedEvent</c> for a creature that was already there),
/// unless the test holds or refuses it. Off:
/// <c>kit.Capabilities.Override(CreatureModels.Capability, false)</c>. Every creature's own model is made up from its
/// template, so <c>CreatureModelInfo.OwnModel</c> and the event name a stable model reference for it.</summary>
public sealed class HarnessCreatureModels
{
    private readonly KilnHarness _harness;

    internal HarnessCreatureModels(KilnHarness harness) => _harness = harness;

    private CreatureModelsFakeState State => KitFakes.State<CreatureModelsFakeState>(_harness);

    /// <summary>The creature's next model is still loading: it stays <see cref="CreatureModelState.Loading"/> with its
    /// old look until <see cref="Draw"/>.</summary>
    public void Hold(EntityId creature)
    {
        lock (State.Gate) State.Held.Add(creature.Value);
    }

    /// <summary>Ends <see cref="Hold"/>: the model is there and is drawn at the next step.</summary>
    public void Draw(EntityId creature)
    {
        lock (State.Gate) State.Held.Remove(creature.Value);
    }

    /// <summary>The fake game refuses <paramref name="model"/> for every creature.</summary>
    /// <exception cref="ArgumentException">No model (<see cref="GameModelRef.None"/>) or a live visual.</exception>
    public void Refuse(GameModelRef model, FakeCreatureModelRefusal reason)
    {
        if (model.IsNone || model.Kind == GameModelRefKind.LiveVisual)
            throw new ArgumentException("name a model, a prop or an item", nameof(model));
        lock (State.Gate)
        {
            if (reason == FakeCreatureModelRefusal.UnknownModel && model.Kind != GameModelRefKind.Model)
                State.Unknown.Add(model);
            else
                State.Refused[CreatureModelsFake.GuidOf(model)] = reason;
        }
    }

    /// <summary>What the fake game draws for the creature now; <see cref="GameModelRef.None"/> before it drew one.</summary>
    public GameModelRef Drawn(EntityId creature)
    {
        lock (State.Gate)
            return State.Bodies.TryGetValue(creature.Value, out var body) ? GameModelRef.Model(body.Drawn) : GameModelRef.None;
    }

    /// <summary>The model the fake game draws for <paramref name="model"/> (a prop or an item draws a made-up one):
    /// compare <see cref="Drawn"/> or <c>CreatureModelInfo.Model</c> with it.</summary>
    public GameModelRef ModelOf(GameModelRef model) => GameModelRef.Model(CreatureModelsFake.GuidOf(model));
}
