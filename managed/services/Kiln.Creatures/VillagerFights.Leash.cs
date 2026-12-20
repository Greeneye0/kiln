// SPDX-License-Identifier: MIT
// A Hold's Leash (since 1.0): how far from the post he goes after an enemy. The game has the limit itself
// (EnemySettings.maxTargetDistanceToHomeZone, set by IVillagerCombatGame.Post): he attacks no target that stands farther from his home
// zone than that. But he keeps that target, walks about inside the leash for as long as it stays there and looks at no one else. So
// Kiln ends it: he forgets the enemy and ignores it until it is back, and with no target the game walks him home and he takes on
// whoever comes within his Radius.
//   - Ignoring is between him and that enemy alone (kiln.npcai's KILN_REL_OVER, a mark on top of what a mod's Factions.RelatePair
//     says, which comes back as it is by then).
//   - The enemy is his again once it is well inside the leash (LeashBackAt of it), or has stayed inside it for LeashBackAfterMs: one that
//     walks to and fro across the edge does not turn him round each time.
//   - Every mark goes with the order (another one, Stand, his downing, his mod's unload), and kiln.npcai drops a mark itself with either
//     of the two and with the world, so an entity id that is used again has none.
// Measured as the game does it: from the post to where the enemy stands, in a straight line. Without a leash none of this runs.
namespace Kiln;

internal sealed partial class VillagerFights
{
    // kiln-game-value: not game values: Kiln's own rule for when an enemy who left the leash is his again.
    internal const double LeashBackAt = 0.8;
    internal const long LeashBackAfterMs = 10_000;

    /// <summary>An enemy who left his leash: since when it is inside it again (-1: it is not).</summary>
    internal sealed class Beyond
    {
        public long InsideSinceMs = -1;
    }

    /// <summary>A leash the game can hold him to: its field is a float. Anything above is no limit, as infinity is.</summary>
    internal static bool Limits(double leash) => leash <= float.MaxValue;

    private readonly List<EntityId> _back = [];

    private void KeepLeash(Entry f, VillagerFightOrder.Hold hold, long now)
    {
        if (!Limits(hold.Leash)) return;
        var e = f.V.Entity;
        if (f.Ignored is { Count: > 0 } ignored)
        {
            _back.Clear();
            foreach (var (enemy, b) in ignored)
                if (Returned(enemy, b, hold, now)) _back.Add(enemy);
            foreach (var enemy in _back)
            {
                ignored.Remove(enemy);
                _game.Ignore(e, enemy, false);
            }
        }
        var target = _game.Target(e);
        if (target.IsNone || !_game.TryGetPosition(target, out var at) || at.DistanceTo(hold.Post) <= hold.Leash) return;
        // also when it is marked already: the id may be another entity's since, and that one has no mark
        if (!_game.Ignore(e, target, true)) return;  // not here: the game's own limit alone holds him
        (f.Ignored ??= [])[target] = new Beyond();
        _game.Leave(e, target);
    }

    // Back inside for good, or gone: a dead one's body stays in the world for a while
    private bool Returned(EntityId enemy, Beyond b, VillagerFightOrder.Hold hold, long now)
    {
        if (!_game.TryGetPosition(enemy, out var at) || !_game.Alive(enemy)) return true;
        var away = at.DistanceTo(hold.Post);
        if (away > hold.Leash)
        {
            b.InsideSinceMs = -1;
            return false;
        }
        if (b.InsideSinceMs < 0) b.InsideSinceMs = now;
        return away <= hold.Leash * LeashBackAt || now - b.InsideSinceMs >= LeashBackAfterMs;
    }

    private void IgnoreNone(Entry f)
    {
        if (f.Ignored is not { Count: > 0 } ignored) return;
        ignored.Clear();
        _game.IgnoreNone(f.V.Entity);
    }
}
