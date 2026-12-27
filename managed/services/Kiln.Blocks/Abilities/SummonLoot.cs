// SPDX-License-Identifier: MIT
// SummonBlock.NoLoot (since 0.2.0-dev.32.37, orchestrator 12-11): a summon killed by its own caster gave the game's full experience
// (lab: an allied Vukah summon +100, as a plain Vukah) and kept its loot table, so a caster could farm their summons. Kiln.Abilities'
// summon table calls this on the tick thread as it tracks a summon whose rule says NoLoot: the creature's XP factor goes to 0 and its
// random loot off (Kiln.Creatures, per entity). Docs: docs/kiln/modding/blocks.md, "Summons: caster, cap and lifetime".
// The change is owned by "blocks:<mod>" (as an NPC block's values compiled outside the mod's code): the hook runs on Kiln's tick,
// where no mod's code runs, and Kiln.Creatures refuses an unowned change ("call it from mod code"; review lab, 12-11).
// Its body's drops go too (the review lab: with random loot off, an allied Vukah's body still gave its drop-table item, 1 where a
// plain Vukah gave 3): the EntityDropsEvent of a NoLoot summon's body is canceled, which destroys the container with its items.
// Bodies are kept for DropsMs after the sweep finds them dead (the event comes within 30 s of a death, about 1 s after the
// container appears, or at a player's first open), and a summon still tracked counts too (an open before that sweep).
// A kept body is told from a creature that got its id since by the serial, and where no serial can tell (the body is gone
// by the time its drops come, or the game gives none) by the place: only a container near where the summon died is its.
namespace Kiln;

internal static class SummonLoot
{
    private static int _warned, _subscribed;
    /// <summary>Dead NoLoot summons and when the sweep found them, until their drops are reported or this long has passed.</summary>
    internal const long DropsMs = 60_000;
    /// <summary>Where no serial tells a dead summon from a creature that got its id since, a container this far (metres)
    /// from where the summon died is the other creature's. The game puts a death's container within 4 m of the body
    /// (EntityDropsEvent); twice that leaves room for a body that still moves after the sweep saw it dead.</summary>
    internal const double PlaceM = 8; // kiln-game-value: not a game value: Kiln's own 8 m match radius for a dead summon's drops when no serial is available
    // with the serial at death (0: not known) and where it died (null: not read): a creature that got the id since keeps its drops
    private static readonly Dictionary<uint, (long At, ulong Serial, WorldPosition? Place)> Bodies = new();
    private static long _world;

    /// <summary>Where an entity is (tick thread), null when that cannot be read. Tests replace it.</summary>
    internal static Func<EntityId, WorldPosition?> PlaceOf { get; set; } = ReadPlace;

    private static WorldPosition? ReadPlace(EntityId e)
    {
        try { return World.Position(e); }
        catch (Exception x) when (x is NotSupportedException or KilnUnavailableException or InvalidOperationException) { return null; }
    }

    private static void CheckWorld()
    {
        if (_world == Lifecycle.ServerSession) return;
        Bodies.Clear();
        _world = Lifecycle.ServerSession;
    }

    /// <summary>Tick thread: the table's sweep found a NoLoot summon dead.</summary>
    internal static void Died(EntityId summon)
    {
        var now = Environment.TickCount64;
        var serial = BodyOf(summon).Serial;
        var place = PlaceOf(summon);
        lock (Bodies)
        {
            CheckWorld();
            foreach (var id in Bodies.Where(kv => now - kv.Value.At > DropsMs).Select(kv => kv.Key).ToList()) Bodies.Remove(id);
            Bodies[summon.Value] = (now, serial, place);
        }
    }

    /// <summary>Whether a container from <paramref name="victim"/>'s death is taken away: a NoLoot summon's body.</summary>
    internal static bool Takes(EntityId victim, SummonTable table, WorldPosition? container = null)
    {
        var noLoot = table.IsNoLoot(victim);
        lock (Bodies)
        {
            CheckWorld();
            if (!Bodies.ContainsKey(victim.Value)) return noLoot;
        }
        var body = BodyOf(victim);
        lock (Bodies) return Takes(Bodies, victim, Environment.TickCount64, body.Serial, noLoot, body.IsNone, container);
    }

    /// <summary>A body remembered within <see cref="DropsMs"/>, once: when the victim's serial is the remembered one, or
    /// when no serial tells them apart (the body is gone and its drops come late, or the game gives no serials) and
    /// <paramref name="container"/> is within <see cref="PlaceM"/> of where the summon died (either place unread: as
    /// before). Else whether the victim is a NoLoot summon still tracked. Pure.</summary>
    internal static bool Takes(IDictionary<uint, (long At, ulong Serial, WorldPosition? Place)> bodies, EntityId victim, long now,
        ulong serialNow, bool noLoot, bool gone = false, WorldPosition? container = null)
    {
        if (bodies.TryGetValue(victim.Value, out var b))
        {
            if (now - b.At > DropsMs) bodies.Remove(victim.Value);
            else if ((serialNow != 0 && serialNow == b.Serial) || ((gone || serialNow == b.Serial) && Near(b.Place, container)))
            {
                bodies.Remove(victim.Value);
                return true;
            }
        }
        return noLoot;
    }

    private static bool Near(WorldPosition? died, WorldPosition? container) =>
        died is not { } d || container is not { } c || d.DistanceTo(c) <= PlaceM;

    private static EntityRef BodyOf(EntityId e)
    {
        try { return EntityRef.Of(e); }
        catch (Exception x) when (x is KilnUnavailableException or InvalidOperationException) { return new(e, 0); }
    }

    private static void OnDrops(EntityDropsEvent e)
    {
        // a drop claimed at a player's first open whose container's place could not be read comes at 0,0,0 (t_drop_claim)
        WorldPosition? at = e.Position == default ? null : e.Position;
        if (Takes(e.Victim, SummonRuntime.Table, at)) e.Cancel();
    }

    // Kiln's own handler (not the mod whose summon came first: it would go with that mod's unload), once a NoLoot summon is there
    private static void Subscribe()
    {
        if (Interlocked.Exchange(ref _subscribed, 1) != 0) return;
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        try
        {
            Events.On<EntityDropsEvent>(OnDrops, EventPriority.High);
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            BlocksBridge.Log(LogLevel.Warn, $"blocks: summons' bodies keep their drops here (EntityDropsEvent: {e.Message})");
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
    }

    /// <summary>Tick thread: no experience and no loot from <paramref name="summon"/> when its rule says so.</summary>
    internal static void Apply(EntityId summon, SummonRule rule)
    {
        if (!rule.NoLoot) return;
        Subscribe();
        try
        {
            var c = Creatures.Of(summon).As(Creatures.OwnerKey.Named($"blocks:{rule.Mod ?? "kiln"}"));
            c.XpFactor = 0;
            c.Loot.Disabled = true;
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException)
        {
            // not a creature (a totem, a zone: nothing to farm), or kiln.creatures is off here
            if (Interlocked.Exchange(ref _warned, 1) == 0)
                BlocksBridge.Log(LogLevel.Info, $"blocks: {rule.Group}: no experience/loot change on summon {summon}: {e.Message}");
        }
    }
}
