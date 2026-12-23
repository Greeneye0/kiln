// SPDX-License-Identifier: MIT
// since 0.2.0-dev.33.28: the model a living creature is drawn with. A mod chooses it with CreatureRef.Model
// (Kiln.Creatures, on the server); this is what every side reads. Docs: docs/kiln/services/creature-model.md.
namespace Kiln;

/// <summary>Where a creature's look stands in this game. Since 0.2.0-dev.33.28.</summary>
public enum CreatureModelState
{
    /// <summary>Drawn with its template's own model.</summary>
    Own = 0,
    /// <summary>Another model is chosen and loading; the creature still shows the one it had.</summary>
    Loading = 1,
    /// <summary>Drawn with the chosen model.</summary>
    Chosen = 2,
    /// <summary>The chosen model can't be used here (<see cref="CreatureModelInfo.Reason"/> says why); the creature wears
    /// its own model.</summary>
    Refused = 3,
}

/// <summary>Display names of <see cref="CreatureModelState"/> values. Since 0.2.0-dev.33.28.</summary>
public static class CreatureModelStates
{
    /// <summary>A readable name of <paramref name="state"/>, never null or empty.</summary>
    /// <param name="state">The state; an unknown number gives "Unknown state".</param>
    public static string DisplayName(CreatureModelState state) => state switch
    {
        CreatureModelState.Own => "Own model",
        CreatureModelState.Loading => "Loading",
        CreatureModelState.Chosen => "Chosen model",
        CreatureModelState.Refused => "Refused",
        _ => "Unknown state",
    };
}

/// <summary>One creature's look as this game has it (<see cref="CreatureModels.TryGet"/>). A copy: it does not change
/// with the creature. Since 0.2.0-dev.33.28.</summary>
public readonly struct CreatureModelInfo
{
    private readonly string? _templateName, _reason;

    internal CreatureModelInfo(EntityId entity, Guid template, string templateName, GameModelRef model, GameModelRef ownModel,
        GameModelRef chosen, CreatureModelState state, string reason, string? variant)
    {
        Entity = entity;
        Template = template;
        _templateName = templateName;
        Model = model;
        OwnModel = ownModel;
        Chosen = chosen;
        State = state;
        _reason = reason;
        Variant = variant;
    }

    /// <summary>The creature.</summary>
    public EntityId Entity { get; }

    /// <summary>Its template's GUID.</summary>
    public Guid Template { get; }

    /// <summary>The template's name, "" when unknown.</summary>
    public string TemplateName => _templateName ?? "";

    /// <summary>A name to show for the creature, never null or empty.</summary>
    public string DisplayName => DisplayNames.FromDebugName(_templateName) is { Length: > 0 } n ? n : "Creature";

    /// <summary>The model it is drawn with now. On a dedicated server, which draws nothing: the model it tells everyone
    /// to draw.</summary>
    public GameModelRef Model { get; }

    /// <summary>Its template's own model.</summary>
    public GameModelRef OwnModel { get; }

    /// <summary>The model a mod chose for it; <see cref="GameModelRef.None"/> without one.</summary>
    public GameModelRef Chosen { get; }

    /// <summary>Where the look stands.</summary>
    public CreatureModelState State { get; }

    /// <summary>Why the chosen model is not used (<see cref="CreatureModelState.Refused"/>), "" otherwise.</summary>
    public string Reason => _reason ?? "";

    /// <summary>The id of the <c>CreatureVariant</c> the server applied to it, null without one.</summary>
    public string? Variant { get; }
}

/// <summary>A creature is now drawn with another model in this game. Raised on each player's game when the new model is
/// drawn (not when it was chosen), and not for a creature that only comes into view: ask
/// <see cref="CreatureModels.TryGet"/> for those you follow. Never raised on a dedicated server. Since
/// 0.2.0-dev.33.28.</summary>
public sealed class CreatureModelChangedEvent : KilnEvent, IEntityEvent
{
    internal CreatureModelChangedEvent(EntityId entity, GameModelRef before, GameModelRef now)
    {
        Entity = entity;
        Before = before;
        Now = now;
    }

    /// <summary>The creature.</summary>
    public EntityId Entity { get; }

    /// <summary>The model it was drawn with.</summary>
    public GameModelRef Before { get; }

    /// <summary>The model it is drawn with now.</summary>
    public GameModelRef Now { get; }

    /// <inheritdoc/>
    public bool Involves(EntityId entity) => !entity.IsNone && entity == Entity;
}

/// <summary>Which model each living creature is drawn with, on the server and on every player's game. A mod chooses a
/// creature's model on the server with <c>CreatureRef.Model</c> (Kiln.Creatures). Since 0.2.0-dev.33.28.</summary>
public static class CreatureModels
{
    /// <summary>The capability that says a creature's model can be changed on this build.</summary>
    public const string Capability = "visuals.creature_model";

    /// <summary>Whether a creature's model can be changed (or, on a dedicated server, chosen for the players).</summary>
    [CapabilityGuard(Capability)]
    public static bool Available => CreatureModelSync.Available;

    /// <summary>The creature's look in this game, also for one nobody changed (then <see cref="CreatureModelInfo.Model"/>
    /// is its template's own). Works on a joined client. Tick thread.</summary>
    /// <param name="creature">The creature.</param>
    /// <param name="info">The look; default when false is returned.</param>
    /// <returns>False when the creature is not in this game's world, its template has no model, or creature models are
    /// off (<see cref="Available"/>).</returns>
    [TickThreadOnly, RequiresCapability(Capability)]
    public static bool TryGet(EntityId creature, out CreatureModelInfo info)
    {
        Services.RequireTickThread("CreatureModels.TryGet");
        return CreatureModelSync.TryGet(creature, out info);
    }
}
