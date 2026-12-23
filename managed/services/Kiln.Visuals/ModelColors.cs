// SPDX-License-Identifier: MIT
// Colour and glow of one creature's own model (Visuals.SetModelColors, since 0.2.0-dev.33.28): the public types and calls.
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>Colour and glow of one creature's own model (<see cref="Visuals.SetModelColors"/>). Both colours are
/// multipliers: white is the creature as the game draws it, darker dims. Alpha is not used. Since 0.2.0-dev.33.28.</summary>
public sealed record ModelColors
{
    /// <summary>Multiplies the light the model's materials give off (their emissive). White: all of their glow; black:
    /// none. A material with no emissive never glows, and none glows brighter than it was made. Default white.</summary>
    public Color Glow { get; init; } = Color.White;

    /// <summary>Multiplies the model's colour. White: as drawn. Default white.</summary>
    public Color Tint { get; init; } = Color.White;

    /// <summary>Seconds each client takes from what it shows to these colours, 0 to 60. Default 0: at once.</summary>
    public float FadeSeconds { get; init; }

    /// <summary>How long they stay; null (the default) until cleared. From <see cref="Visuals.ModelColorsOf"/> on the
    /// server: what is left.</summary>
    public TimeSpan? Duration { get; init; }

    /// <summary>Between mods on one creature the higher priority shows, at the same priority the later call. Default 0.</summary>
    public int Priority { get; init; }

    /// <summary>A beat of the glow that each client works out by itself; null (the default): steady.</summary>
    public ModelPulse? Pulse { get; init; }
}

/// <summary>A beat of the glow (<see cref="ModelColors.Pulse"/>): it swells and falls between all of
/// <see cref="ModelColors.Glow"/> and <paramref name="Low"/> of it, once every <paramref name="Seconds"/>. The beat is
/// counted on the server's clock, so all players see it together and every creature with the same
/// <paramref name="Seconds"/> beats in step; nothing is sent while it runs. Since 0.2.0-dev.33.28.</summary>
/// <param name="Low">The share of the glow at the bottom, 0 to 1.</param>
/// <param name="Seconds">One beat, 0.1 to 60.</param>
public readonly record struct ModelPulse(float Low, float Seconds);

/// <summary>What one creature is shown with (<see cref="Visuals.ModelColorsOf"/>). Since 0.2.0-dev.33.28.</summary>
public sealed record ShownModelColors
{
    /// <summary>The colours that show.</summary>
    public required ModelColors Colors { get; init; }

    /// <summary>True when they are the calling mod's; false when another mod's show, and always on a joined client.</summary>
    public bool Mine { get; init; }
}

public static partial class Visuals
{
    /// <summary>Capability row for <see cref="SetModelColors"/>: on servers (dedicated ones too), which keep the colours
    /// and send them to Kiln clients, and on Kiln clients that found where the game packs a drawn model. Since
    /// 0.2.0-dev.33.28.</summary>
    public const string ModelColorsCapability = "visuals.model_colors";

    /// <summary>True when model colours (<see cref="ModelColorsCapability"/>) are available in this process. Any thread.
    /// Since 0.2.0-dev.33.28.</summary>
    [AnyThread, CapabilityGuard(ModelColorsCapability)]
    public static bool ModelColorsAvailable => VisualsRuntime.IsModelColorsAvailable();

    /// <summary>Gives one creature's own model a colour and glow of its own, for every player with this
    /// Kiln; a game without Kiln, or with an older one, shows it as usual. It replaces what the calling mod had set for
    /// this entity. It stays until <see cref="ClearModelColors"/>, its <see cref="ModelColors.Duration"/>, the mod's
    /// unload, or the entity is gone (a dead creature's body keeps it); a later entity with the same id does not get it.
    /// Nothing is saved: set it again after a load. It does not show on a player's or a villager's body, nor on things
    /// attached to the creature. May be called every step: clients are sent at most about four changes a second for one
    /// entity and fade between them. A late call (code of a mod that already unloaded: its own thread, a timer or an await
    /// that resumed after it) changes nothing. Since 0.2.0-dev.33.28.</summary>
    /// <param name="entity">The creature.</param>
    /// <param name="colors">The colours.</param>
    /// <exception cref="ArgumentException"><paramref name="entity"/> is none, or a value of <paramref name="colors"/> is
    /// out of its range.</exception>
    /// <exception cref="InvalidOperationException">Not on the server tick thread, or not from mod code.</exception>
    /// <exception cref="KilnUnavailableException"><see cref="ModelColorsCapability"/> is unavailable.</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability(ModelColorsCapability)]
    public static void SetModelColors(EntityId entity, ModelColors colors) => VisualsRuntime.SetModelColors(entity, colors);

    /// <summary>Ends the calling mod's colours on <paramref name="entity"/>. What shows then (another mod's, or the
    /// creature as the game draws it) is reached over <paramref name="fadeSeconds"/>. Does nothing when the mod has set
    /// none. A late call (code of a mod that already unloaded: its own thread, a timer or an await that resumed after it)
    /// changes nothing. Since 0.2.0-dev.33.28.</summary>
    /// <param name="entity">The creature or object.</param>
    /// <param name="fadeSeconds">0 to 60; 0: at once.</param>
    /// <exception cref="ArgumentException"><paramref name="entity"/> is none, or <paramref name="fadeSeconds"/> is out of
    /// range.</exception>
    /// <exception cref="InvalidOperationException">Not on the server tick thread, or not from mod code.</exception>
    [ServerOnly, TickThreadOnly]
    public static void ClearModelColors(EntityId entity, float fadeSeconds = 0f) => VisualsRuntime.ClearModelColors(entity, fadeSeconds);

    /// <summary>The colours that show on <paramref name="entity"/> now, and whether they are the calling mod's; null when
    /// it is drawn as the game draws it. On a joined client: what the server sent. A late call
    /// (code of a mod that already unloaded) answers null. Any thread. Since 0.2.0-dev.33.28.</summary>
    /// <param name="entity">The creature or object.</param>
    [AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: whose colours are "mine"
    public static ShownModelColors? ModelColorsOf(EntityId entity) => VisualsRuntime.ModelColorsOf(entity, Assembly.GetCallingAssembly());
}
