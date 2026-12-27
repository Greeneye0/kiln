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
namespace Kiln;

internal static class SummonLoot
{
    private static int _warned, _subscribed;
    /// <summary>Dead NoLoot summons and when the sweep found them, until their drops are reported or this long has passed.</summary>
    internal const long DropsMs = 60_000;
    // with the serial at death (0: not known): a creature that got the id since keeps its drops
    private static readonly Dictionary<uint, (long At, ulong Serial)> Bodies = new();
    private static long _world;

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
        lock (Bodies)
        {
            CheckWorld();
            foreach (var id in Bodies.Where(kv => now - kv.Value.At > DropsMs).Select(kv => kv.Key).ToList()) Bodies.Remove(id);
            Bodies[summon.Value] = (now, serial);
        }
    }

    /// <summary>Whether a container from <paramref name="victim"/>'s death is taken away: a NoLoot summon's body.</summary>
    internal static bool Takes(EntityId victim, SummonTable table)
    {
        var noLoot = table.IsNoLoot(victim);
        lock (Bodies)
        {
            CheckWorld();
            if (!Bodies.ContainsKey(victim.Value)) return noLoot;
        }
        var body = BodyOf(victim);
        lock (Bodies) return Takes(Bodies, victim, Environment.TickCount64, body.Serial, noLoot, body.IsNone);
    }

    /// <summary>A body remembered within <see cref="DropsMs"/> whose serial is the victim's, or unknown by now (the body is
    /// gone and its drops come late): once. Else whether the victim is a NoLoot summon still tracked. Pure.</summary>
    internal static bool Takes(IDictionary<uint, (long At, ulong Serial)> bodies, EntityId victim, long now, ulong serialNow, bool noLoot,
        bool gone = false)
    {
        if (bodies.TryGetValue(victim.Value, out var b))
        {
            if (now - b.At > DropsMs) bodies.Remove(victim.Value);
            else if (gone || serialNow == b.Serial)
            {
                bodies.Remove(victim.Value);
                return true;
            }
        }
        return noLoot;
    }

    private static EntityRef BodyOf(EntityId e)
    {
        try { return EntityRef.Of(e); }
        catch (Exception x) when (x is KilnUnavailableException or InvalidOperationException) { return new(e, 0); }
    }

    private static void OnDrops(EntityDropsEvent e)
    {
        if (Takes(e.Victim, SummonRuntime.Table)) e.Cancel();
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
