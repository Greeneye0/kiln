// SPDX-License-Identifier: MIT
// Resistances past 100% (since 0.2.0-dev.32.37, lab-answers lane). The game multiplies a hit by the target's damage
// susceptibility (1 - every resistance of that type added up) and does not stop at 0: fire resist 0.9 and 0.5 from two
// statuses left -0.4, and a fire blast of 30 healed the target 12 (lab, server 27235125). Once a status, perk or talent block
// that adds a resistance is defined (the ways blocks stack them), Kiln puts one Combat.OnDamageCalculated handler in (Kiln's own,
// not a mod's, at the highest priority: it runs before every mod handler except one a mod put at int.MaxValue before it): a hit
// that is not a healing hit never heals. Its amount becomes 0, the same as resistance 1.0 (the game drops a 0 hit). Healing hits
// (heal spells) are untouched. Without such a block nothing is installed (no per-hit native call on a server that has no use for
// it); resistances stacked by C# alone or by gear are the game's, as combat.md says. A mod that wants absorption (damage that
// heals) writes it in its own OnDamageCalculated handler, which runs after this one, from the game's own result (hit.Final).
namespace Kiln;

internal static class ResistOverflow
{
    private static readonly object Gate = new();
    private static IDisposable? _handler, _tick;
    private static int _generation = -1;
    private static bool _off;

    /// <summary>The clamp: a damage hit whose health change came out positive (a heal) changes nothing.</summary>
    internal static int Clamp(bool isHealing, int healthChange) => !isHealing && healthChange > 0 ? 0 : healthChange;

    /// <summary>Whether a block's stats add a resistance (a stat the game subtracts) above 0: the way past 100% through blocks (statuses, perks, talents).</summary>
    internal static bool Adds(IDictionary<Stat, double> modifies) => modifies.Any(m => m.Key.Kind == StatKind.Resist && m.Value > 0);

    internal static bool Installed { get { lock (Gate) return _handler is not null && _generation == ServiceTick.Generation; } }

    /// <summary>Asks for the clamp (any thread): it goes in at the next service tick, on the tick thread, once a host.</summary>
    internal static void Need()
    {
        lock (Gate)
        {
            if (_off || (_handler is not null && _generation == ServiceTick.Generation) || _tick is not null) return;
            try { _tick = ServiceTick.Add("kiln resist overflow", static (in TickInfo _) => Install()); }
            catch (Exception) { /* no tick (a tool or a test): nothing to clamp */ }
        }
    }

    private static void Install()
    {
        if (!(Client.IsDedicatedServer || Client.IsHosting)) return;  // a joined client computes no hits (asked again next tick)
        IDisposable? tick;
        lock (Gate)
        {
            tick = _tick;
            _tick = null;
        }
        tick?.Dispose();
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;  // Kiln's own: no mod's unload takes it away
        try
        {
            using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a mod's
            var h = Combat.OnDamageCalculated(static (ref DamageCalculation hit) =>
            {
                var change = Clamp(hit.IsHealing, hit.HealthChange);
                if (change != hit.HealthChange) hit.HealthChange = change;
            }, int.MaxValue);
            lock (Gate)
            {
                _handler = h;
                _generation = ServiceTick.Generation;
            }
            Backend.Current.Log(0, LogLevel.Info, "blocks: a block adds a resistance: hits that are not heals never heal (resistances past 100% take all, no more)");
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            lock (Gate) _off = true;
            Backend.Current.Log(0, LogLevel.Warn, $"blocks: resistances past 100% are not clamped here ({e.Message}): a hit can heal its target, as the game computes it");
        }
        finally { ModContext.CurrentMod = outer; }
    }
}
