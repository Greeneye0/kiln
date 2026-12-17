// SPDX-License-Identifier: MIT
// Public value type for held-weapon mesh glows (Kiln.Visuals, kiln#325, since 0.2.0-dev.33.10).
namespace Kiln;

/// <summary>
/// Emissive glow parameters for an entity's held weapon mesh (<see cref="Visuals.SetHeldGlow"/>).
/// Rendered directly on the held weapon's own 3D mesh on Kiln clients (swords, axes, hammers, bows, staves, wands,
/// tools, and both blades of dual-wield daggers) without altering item stats, saves, or vanilla clients.
/// Since 0.2.0-dev.33.10.
/// </summary>
/// <param name="Color">Tint colour of the glow (RGB channels; alpha is ignored).</param>
/// <param name="Intensity">Positive HDR radiance scale (default <c>1.5</c>; around <c>1.0</c> gives a clear enchant
/// sheen, <c>2.0</c>–<c>4.0</c> drives vivid HDR bloom, and values up to <c>16.0</c> scale radiance smoothly in the
/// shader).</param>
/// <param name="PulseSpeed">Pulse frequency in cycles per second (<c>0</c> for a steady glow, e.g. <c>0.75</c> for a
/// gentle breathing enchant).</param>
/// <param name="PulseMinFactor">Minimum intensity fraction at the bottom of each pulse cycle, in <c>[0, 1]</c>
/// (default <c>0.4</c>; ignored when <paramref name="PulseSpeed"/> is <c>0</c>).</param>
/// <param name="ClearOnUnequip">When <see langword="true"/> (the default), the server automatically clears this glow
/// if the entity unequips or switches away from the weapon held when <see cref="Visuals.SetHeldGlow"/> was called.
/// Set to <see langword="false"/> to keep the glow across weapon swaps until explicitly cleared.</param>
/// <param name="Priority">Layer priority across mods; higher priority wins (default <c>0</c>).</param>
public readonly record struct WeaponGlow(
    Color Color,
    float Intensity = 1.5f,
    float PulseSpeed = 0f,
    float PulseMinFactor = 0.4f,
    bool ClearOnUnequip = true,
    int Priority = 0)
{
    /// <summary>Creates a steady (non-pulsing) held-weapon glow. Since 0.2.0-dev.33.10.</summary>
    /// <param name="color">Tint colour of the glow (RGB channels).</param>
    /// <param name="intensity">Positive HDR radiance scale (default <c>1.5</c>).</param>
    /// <param name="clearOnUnequip">True to auto-clear when the entity unequips or switches weapons (default true).</param>
    /// <param name="priority">Layer priority across mods; higher wins (default 0).</param>
    /// <returns>A steady <see cref="WeaponGlow"/>.</returns>
    public static WeaponGlow Steady(Color color, float intensity = 1.5f, bool clearOnUnequip = true, int priority = 0) =>
        new(color, intensity, 0f, 1f, clearOnUnequip, priority);

    /// <summary>Creates a pulsing held-weapon glow whose intensity breathes smoothly between
    /// <c>intensity * minFactor</c> and <c>intensity</c>. Since 0.2.0-dev.33.10.</summary>
    /// <param name="color">Tint colour of the glow (RGB channels).</param>
    /// <param name="intensity">Positive peak HDR radiance scale (default <c>1.5</c>).</param>
    /// <param name="pulseSpeed">Pulse frequency in cycles per second (default <c>0.8</c>).</param>
    /// <param name="minFactor">Minimum intensity fraction at the bottom of each cycle, in <c>[0, 1]</c> (default <c>0.4</c>).</param>
    /// <param name="clearOnUnequip">True to auto-clear when the entity unequips or switches weapons (default true).</param>
    /// <param name="priority">Layer priority across mods; higher wins (default 0).</param>
    /// <returns>A pulsing <see cref="WeaponGlow"/>.</returns>
    public static WeaponGlow Pulsing(Color color, float intensity = 1.5f, float pulseSpeed = 0.8f,
        float minFactor = 0.4f, bool clearOnUnequip = true, int priority = 0) =>
        new(color, intensity, pulseSpeed, minFactor, clearOnUnequip, priority);

    internal uint Rgb24 => ((uint)Color.R << 16) | ((uint)Color.G << 8) | Color.B;

    internal static void Validate(in WeaponGlow glow, string api)
    {
        if (!float.IsFinite(glow.Intensity) || glow.Intensity <= 0f)
            throw new ArgumentOutOfRangeException(nameof(glow), glow.Intensity, $"{api}: Intensity must be finite and > 0");
        if (!float.IsFinite(glow.PulseSpeed) || glow.PulseSpeed < 0f)
            throw new ArgumentOutOfRangeException(nameof(glow), glow.PulseSpeed, $"{api}: PulseSpeed must be finite and >= 0");
        if (!float.IsFinite(glow.PulseMinFactor) || glow.PulseMinFactor < 0f || glow.PulseMinFactor > 1f)
            throw new ArgumentOutOfRangeException(nameof(glow), glow.PulseMinFactor, $"{api}: PulseMinFactor must be finite in [0, 1]");
    }
}
