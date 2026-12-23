// SPDX-License-Identifier: MIT
// Vfx.Usage (since 0.2.0-dev.33.28): how full the game's three effect pools are on this client. kiln.vfx reads them at the
// game's effect update and keeps a snapshot (kiln_vfx.h usage; docs/kiln/services/vfx.md "How many effects run").
namespace Kiln;

/// <summary>One of the game's effect pools on this client.</summary>
/// <param name="Running">How many are in it now.</param>
/// <param name="Max">How many it holds.</param>
/// <param name="Peak">The most seen in it since this world loaded.</param>
public readonly record struct VfxPoolUse(int Running, int Max, int Peak);

/// <summary>How full the game's effect pools are (<see cref="Vfx.Usage"/>). A full pool does not end the game. Since
/// 0.2.0-dev.33.28.</summary>
public readonly record struct VfxUsage
{
    /// <summary>Effects and sounds that game objects and mods play, visual effects and audio together. A full pool starts
    /// nothing more.</summary>
    public VfxPoolUse Effects { get; init; }

    /// <summary>Visual effects in the world. A full pool starts nothing more.</summary>
    public VfxPoolUse Instances { get; init; }

    /// <summary>The visual effects the graphics card is simulating. A full pool drops what matters least to the camera
    /// first.</summary>
    public VfxPoolUse Simulating { get; init; }
}

public static unsafe partial class Vfx
{
    /// <summary>How full the game's effect pools are on this game client, as the last frame read them. Null where nobody
    /// knows: a dedicated server, the main menu, a game build where Kiln does not find the pools. Since 0.2.0-dev.33.28.</summary>
    [AnyThread]
    public static VfxUsage? Usage
    {
        get
        {
            var read = VfxNative.UsageFn;
            if (read == null) return null;
            var p = new VfxNative.Pools { Size = (uint)sizeof(VfxNative.Pools) };
            if (read(&p) != VfxNative.Ok) return null;
            return new VfxUsage
            {
                Effects = new VfxPoolUse((int)p.Effects, (int)p.EffectsMax, (int)p.EffectsPeak),
                Instances = new VfxPoolUse((int)p.Instances, (int)p.InstancesMax, (int)p.InstancesPeak),
                Simulating = new VfxPoolUse((int)p.Simulating, (int)p.SimulatingMax, (int)p.SimulatingPeak),
            };
        }
    }
}
