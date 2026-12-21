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
//
// A villager can have a leash of his own besides (NpcBlock.AI's leash, OwnLeash): it counts in every Hold, the shorter of the two, in a
// Watch's fight from its post, and in an Escort from the player he is with, wherever that is. The game has no such limit for an escort (his
// home zone is not where the player is), so there Kiln's part alone holds him. An Attack order names its one enemy: no leash.
namespace Kiln;

internal sealed partial class VillagerFights
{
    // kiln-game-value: not a game value: Kiln's own rule for when an enemy who left the leash is his again.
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

    private readonly Dictionary<EntityId, (object Owner, double Leash)> _own = [];

    /// <summary>The leash of his own <paramref name="owner"/> (his NPC block's mind) gives him: <paramref name="metres"/>, or null for none
    /// any more (only whoever gave it takes it). It counts at once.</summary>
    internal void OwnLeash(EntityId e, object owner, double? metres)
    {
        Sync();
        if (metres is { } m) _own[e] = (owner, m);
        else if (!_own.TryGetValue(e, out var had) || !ReferenceEquals(had.Owner, owner)) return;
        else _own.Remove(e);
        if (_all.TryGetValue(e, out var f) && f is { Mode: VillagerCombatMode.Fighting, WakeUntilMs: 0, Order: VillagerFightOrder.Hold or VillagerFightOrder.Watch })
            Quietly(f, "his own leash", () => _game.Leash(e, LeashOf(f)));
    }

    /// <summary>How far he goes after an enemy under his order now; infinite: no limit.</summary>
    private double LeashOf(Entry f)
    {
        var own = _own.Count > 0 && _own.TryGetValue(f.V.Entity, out var o) ? o.Leash : double.PositiveInfinity;
        return f.Order switch
        {
            VillagerFightOrder.Hold h => Math.Min(h.Leash, own),
            VillagerFightOrder.Watch or VillagerFightOrder.Escort => own,
            _ => double.PositiveInfinity,
        };
    }

    private void KeepLeash(Entry f, WorldPosition from, long now)
    {
        var leash = LeashOf(f);
        if (!Limits(leash))
        {
            IgnoreNone(f);  // his own leash was taken off meanwhile
            return;
        }
        var e = f.V.Entity;
        if (f.Ignored is { Count: > 0 } ignored)
        {
            _back.Clear();
            foreach (var (enemy, b) in ignored)
                if (Returned(enemy, b, from, leash, now)) _back.Add(enemy);
            foreach (var enemy in _back)
            {
                ignored.Remove(enemy);
                _game.Ignore(e, enemy, false);
            }
        }
        var target = _game.Target(e);
        if (target.IsNone || !_game.TryGetPosition(target, out var at) || at.DistanceTo(from) <= leash) return;
        // also when it is marked already: the id may be another entity's since, and that one has no mark
        if (!_game.Ignore(e, target, true)) return;  // not here: the game's own limit alone holds him
        (f.Ignored ??= [])[target] = new Beyond();
        _game.Leave(e, target);
    }

    /// <summary>He lets this enemy be for now: it left his leash.</summary>
    internal bool Ignores(EntityId e, EntityId enemy) => _all.TryGetValue(e, out var f) && f.Ignored?.ContainsKey(enemy) == true;

    // Back inside for good, or gone: a dead one's body stays in the world for a while
    private bool Returned(EntityId enemy, Beyond b, WorldPosition from, double leash, long now)
    {
        if (!_game.TryGetPosition(enemy, out var at) || !_game.Alive(enemy)) return true;
        var away = at.DistanceTo(from);
        if (away > leash)
        {
            b.InsideSinceMs = -1;
            return false;
        }
        if (b.InsideSinceMs < 0) b.InsideSinceMs = now;
        return away <= leash * LeashBackAt || now - b.InsideSinceMs >= LeashBackAfterMs;
    }

    private void IgnoreNone(Entry f)
    {
        if (f.Ignored is not { Count: > 0 } ignored) return;
        ignored.Clear();
        _game.IgnoreNone(f.V.Entity);
    }
}
