// SPDX-License-Identifier: MIT
// since 0.2.0-dev.33.28: what Kiln.Creatures asks of this side, and what CreatureModels reads.
namespace Kiln;

internal static class CreatureModelSync
{
    internal static bool Available => false;

    internal static bool TryGet(EntityId creature, out CreatureModelInfo info)
    {
        info = default;
        return false;
    }

    /// <summary>Throws <see cref="KilnUnavailableException"/> while creature models are off.</summary>
    internal static void Require() => throw ServiceCaps.Unavailable(CreatureModels.Capability, "not built yet");

    /// <summary>The model GUID <paramref name="model"/> names in this game.</summary>
    /// <exception cref="ArgumentException">A live visual, or a reference that names no model here.</exception>
    internal static Guid ModelOf(GameModelRef model)
    {
        if (model.Kind == GameModelRefKind.Model) return model.ModelId;
        throw new ArgumentException($"no model for {model.Key}", nameof(model));
    }

    /// <summary>Tells every game what <paramref name="creature"/> (of <paramref name="template"/>) is drawn with:
    /// <paramref name="model"/> (<see cref="Guid.Empty"/>: its own) and its variant id (null: none). Returns why this
    /// game can't draw the model (then nothing changed), else null.</summary>
    internal static string? Publish(EntityId creature, Guid template, Guid model, string? variant) => null;
}
