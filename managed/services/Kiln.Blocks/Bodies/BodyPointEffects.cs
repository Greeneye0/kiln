// SPDX-License-Identifier: MIT
// Effects at a body's named points (BodyBlock.AttachmentPoints, docs/kiln/modding/vfx.md, "Where a joint is drawn"): the name
// looked up in the cooked points, then kiln.vfx's own calls with the point's slot and offset.
using System.Numerics;

namespace Kiln;

/// <summary>Effects and places at a body's named points: the <c>AttachmentPoints</c> of a creature or NPC block's handle.
/// Since 0.2.0-dev.33.28.</summary>
public static class BodyPointEffects
{
    /// <summary><see cref="Vfx.PlayOn"/> at the point named <paramref name="point"/>: the effect follows that joint of
    /// <paramref name="body"/>. Call it where <see cref="Vfx.PlayOn"/> is called (a client, or the server's tick thread).
    /// Since 0.2.0-dev.33.28.</summary>
    /// <param name="points">The body's points (<c>handle.AttachmentPoints</c>).</param>
    /// <param name="point">The point's name. Case-sensitive.</param>
    /// <param name="vfx">The effect.</param>
    /// <param name="body">A creature of that body.</param>
    /// <param name="scale">The body's scale now: a point's offset is written for scale 1. It moves the offset only, not the
    /// effect's size.</param>
    /// <param name="parameters">As <see cref="Vfx.PlayOn"/>.</param>
    /// <param name="lifetime">As <see cref="Vfx.PlayOn"/>.</param>
    /// <param name="radius">As <see cref="Vfx.PlayOn"/>.</param>
    /// <returns>The effect's handle, as <see cref="Vfx.PlayOn"/>.</returns>
    /// <exception cref="ArgumentException">The body has no point of that name (the message lists the ones it has), or the scale
    /// is not a positive number.</exception>
    public static VfxHandle PlayOn(this IReadOnlyDictionary<string, BodyAttachmentPoint> points, string point, VfxId vfx, EntityId body,
        float scale = 1f, VfxParams? parameters = null, TimeSpan? lifetime = null, float radius = 0)
    {
        var at = Named(points, point);
        return Vfx.PlayOn(vfx, body, at.Slot, new Offset(Local: at.OffsetMetres(scale)), parameters, lifetime, radius);
    }

    /// <summary><see cref="Vfx.ScreenSlotOf"/> for the point named <paramref name="point"/>: where this screen draws it, and how
    /// fast it goes. The body's scale is in what is drawn, so none is given here. Since 0.2.0-dev.33.28.</summary>
    /// <param name="points">The body's points (<c>handle.AttachmentPoints</c>).</param>
    /// <param name="point">The point's name. Case-sensitive.</param>
    /// <param name="body">A creature of that body, by the id this client knows it by.</param>
    /// <param name="state">Why there is an answer or none.</param>
    /// <returns>Null unless <paramref name="state"/> is <see cref="ScreenSlotState.Drawn"/>.</returns>
    /// <exception cref="ArgumentException">The body has no point of that name (the message lists the ones it has).</exception>
    [ClientOnly]
    [AnyThread]
    public static ScreenSlot? ScreenSlotOf(this IReadOnlyDictionary<string, BodyAttachmentPoint> points, string point, EntityId body,
        out ScreenSlotState state)
    {
        var at = Named(points, point);
        return Vfx.ScreenSlotOf(body, at.Slot, out state, at.OffsetUnscaled);
    }

    internal static BodyAttachmentPoint Named(IReadOnlyDictionary<string, BodyAttachmentPoint> points, string point)
    {
        ArgumentNullException.ThrowIfNull(points);
        ArgumentNullException.ThrowIfNull(point);
        if (points.TryGetValue(point, out var found)) return found;
        throw new ArgumentException(points.Count == 0
            ? $"this body declares no attachmentPoints, so none is named \"{point}\""
            : $"this body has no point \"{point}\"; it has {string.Join(", ", points.Keys.Order(StringComparer.Ordinal))}", nameof(point));
    }
}
