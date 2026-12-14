// SPDX-License-Identifier: MIT
namespace Kiln.TestKit;

public sealed partial class KilnHarness
{
    private HarnessExplosions? _explosions;

    /// <summary>The recording world behind <c>Explosions.Explode</c> in this harness (since 0.2.0-dev.33.3 in the kit): the blasts
    /// started and whether each path's guard input is there.</summary>
    public HarnessExplosions Explosions => _explosions ??= new HarnessExplosions(this);
}

/// <summary>One blast <c>Explosions.Explode</c> started in a harness (<see cref="HarnessExplosions.Blasts"/>).</summary>
/// <param name="Path">The path it took: the game's carrier or Kiln's exact program.</param>
/// <param name="At">Its centre.</param>
/// <param name="Owner">Its owner (the impact's root), or none.</param>
/// <param name="Template">The carrier template's debug name; empty for the exact program.</param>
/// <param name="Blockable">What the blast's own configs pass to the game's guard input: null when nothing was written (the
/// path's own: an exact blast can be blocked, a carrier cannot), else <c>ExplosionSpec.Blockable</c>'s value.</param>
/// <param name="Step">The harness step it started in.</param>
public readonly record struct FakeExplosion(ExplosionPath Path, WorldPosition At, EntityId Owner, string Template, bool? Blockable, ulong Step)
{
    /// <summary>A guarding target blocks this blast's hit, by the game's rule for applyDamage's canBeBlocked input
    /// (unconnected or not false: it may block): an exact blast without a choice can be blocked, a carrier without one
    /// cannot. False for a target that does not guard.</summary>
    public bool BlockedBy(bool guarding) => guarding && (Blockable ?? Path == ExplosionPath.Exact);

    /// <summary>A name for logs, never null or empty ("carrier Explosion_Player_Tool_TNT_T1, unblockable").</summary>
    public string DisplayName =>
        (Path == ExplosionPath.Exact ? "exact blast" : $"carrier {(!string.IsNullOrWhiteSpace(Template) ? Template : "blast")}") +
        (BlockedBy(true) ? ", blockable" : ", unblockable") + (Blockable is null ? " (the path's own)" : "");
}

/// <summary>
/// The recording world of a harness behind <c>Explosions.Explode</c> (<see cref="KilnHarness.Explosions"/>). Explode's
/// own code runs on it: the path, the carrier, the configs, the per-mod budget, <c>ExplosionSpec.Blockable</c>'s check
/// and its <c>TerrainRefusal.Unsupported</c> before any effect.
/// </summary>
/// <remarks><b>Not modelled.</b> Hits, damage and guarding themselves (<see cref="FakeExplosion.BlockedBy"/> applies the
/// game's rule to what a blast passed), the look, Kiln's zones and the ground (a crater always digs).</remarks>
public sealed class HarnessExplosions
{
    private readonly KilnHarness _harness;

    internal HarnessExplosions(KilnHarness harness) => _harness = harness;

    private ExplosionsFakeState State => KitFakes.State<ExplosionsFakeState>(_harness);

    /// <summary>A name for logs, never null or empty.</summary>
    public string DisplayName => "Explosions (test kit)";

    /// <summary>The exact path's guard input is there (row <c>abilities.explosion_guard.exact</c>). False: an explicit
    /// <c>ExplosionSpec.Blockable</c> on that path is refused before anything happens; an unset one still runs. Default true.</summary>
    public bool GuardExact
    {
        get { lock (State.Lock) return State.GuardExact; }
        set
        {
            lock (State.Lock) State.GuardExact = value;
            ExplosionsFake.Refresh(_harness);
        }
    }

    /// <summary>As <see cref="GuardExact"/>, for the carrier path (row <c>abilities.explosion_guard.carrier</c>).</summary>
    public bool GuardCarrier
    {
        get { lock (State.Lock) return State.GuardCarrier; }
        set
        {
            lock (State.Lock) State.GuardCarrier = value;
            ExplosionsFake.Refresh(_harness);
        }
    }

    /// <summary>Every blast started so far, in order (a copy). A refused one is not here.</summary>
    public IReadOnlyList<FakeExplosion> Blasts { get { lock (State.Lock) return [.. State.Blasts]; } }
}
