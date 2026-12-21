// SPDX-License-Identifier: MIT
// Villagers.AppearedOrPresent (since 0.2.0-dev.31.34, Living Legends #30): every villager in the world once, first those
// already there, then each one that appears (a world load, a villager streamed in, a spawn), as Players.JoinedOrPresent
// does for players. The game raises nothing when a villager's entity comes into the server world, so Kiln looks: one pass
// over the entities with DynamicActiveNpcState (Villagers.List) about once a second while a handler is subscribed, and at
// once for a handler's first pass. A villager is (entity, NpcId) in one server world: one that went (streamed out,
// destroyed) and comes back is raised again, and the next world (a hosted world loaded again) starts over.
// The rules are here over seams (managed/tests/Kiln.Creatures.Tests); the mods' ticks in Villagers below.

namespace Kiln;

/// <summary>The roster and each handler's pass. Not thread-safe: the tick thread only.</summary>
internal sealed class VillagerArrivals
{
    internal const long ScanMs = 1000;

    internal Func<long> NowMs = static () => Environment.TickCount64;
    internal Func<long> Session = static () => Lifecycle.ServerSession;
    /// <summary>The villagers of the server world now; null when the world could not be looked at this time.</summary>
    internal Func<IReadOnlyList<Villager>?> Scan = static () => Villagers.ScanForArrivals();

    /// <summary>One AppearedOrPresent handler: whom it was given in this world.</summary>
    internal sealed class Handler(Action<Villager> action)
    {
        public readonly Action<Villager> Action = action;
        public long Session = long.MinValue;  // the world of Seen; MinValue: its first pass is still to come
        public readonly HashSet<(uint Entity, uint Npc)> Seen = [];
    }

    private IReadOnlyList<Villager> _roster = [];
    private long _scannedMs = long.MinValue, _scannedSession = long.MinValue;

    /// <summary>The villagers now: scanned again when <see cref="ScanMs"/> passed, in another world, or when
    /// <paramref name="fresh"/> (a handler's first pass). A look that fails keeps this world's last roster (nobody went;
    /// none of another world) and is tried again <see cref="ScanMs"/> later.</summary>
    internal IReadOnlyList<Villager> Roster(bool fresh)
    {
        var now = NowMs();
        var session = Session();
        if (fresh || session != _scannedSession || now - _scannedMs >= ScanMs)
        {
            var got = Scan();
            if (got is not null) _roster = got;
            else if (session != _scannedSession) _roster = [];
            _scannedMs = now;
            _scannedSession = session;
        }
        return _roster;
    }

    /// <summary>Raises each handler for the villagers it was not given yet, and forgets the ones gone, so a villager that
    /// comes back is raised again. <paramref name="live"/> says whether a handler is still subscribed (an earlier one of
    /// this pump may have taken it off).</summary>
    internal void Pump(IReadOnlyList<Handler> handlers, Func<Handler, bool> live)
    {
        if (handlers.Count == 0) return;
        var session = Session();
        var fresh = false;
        foreach (var h in handlers)
            if (h.Session != session) fresh = true;
        var roster = Roster(fresh);
        var here = new HashSet<(uint, uint)>();
        foreach (var v in roster) here.Add((v.Entity.Value, v.NpcId));
        foreach (var h in handlers)
        {
            if (h.Session != session)
            {
                h.Session = session;
                h.Seen.Clear();  // a first pass, or another world: its villagers arrive anew
            }
            else h.Seen.RemoveWhere(k => !here.Contains(k));
            foreach (var v in roster)
            {
                if (!live(h)) break;
                if (h.Seen.Add((v.Entity.Value, v.NpcId))) h.Action(v);
            }
        }
    }
}

public static partial class Villagers
{
    // one per mod: its AppearedOrPresent handlers, pumped in its own tick (ModContext.CurrentMod is the mod's, so a
    // Follow started in a handler belongs to it)
    private sealed class ArrivalMod
    {
        public readonly List<VillagerArrivals.Handler> Handlers = [];
        public TickHandler? Pump;
    }

    internal static readonly VillagerArrivals Arrivals = new();
    private static readonly Dictionary<ModContext, ArrivalMod> ArrivalMods = [];

    /// <summary>Tests: how many mods' arrival handlers are kept.</summary>
    internal static int ArrivalModsForTest => ArrivalMods.Count;

    /// <summary>Every villager in the world, once: first those already there when you subscribe (at the start of the next
    /// step), then each one that appears: the world loading, a villager streamed in as a player comes near, a spawn
    /// (<c>Spawn.Entity</c> of an NPC template), a recruited NPC arriving. Kiln looks about once a second, so a villager
    /// is raised within about a second of appearing. One that goes (streamed out, destroyed) and comes back is raised
    /// again; another server world (a hosted world loaded again) starts over. Raised on the tick thread in your mod's tick;
    /// each handler gets its own pass. Dropped when your mod unloads. Server world only: on a joined client nothing is
    /// raised. Since 0.2.0-dev.31.34 (Living Legends #30), the villagers' form of <c>Players.JoinedOrPresent</c>. A late
    /// subscription (code of the mod after it unloaded: from a thread, a timer or an await) adds nothing (since 1.0).
    /// <para><see cref="VillagerStateEvent"/> stays as it was: it reports state changes of villagers already known and
    /// never a villager's arrival.</para></summary>
    /// <exception cref="InvalidOperationException">Not subscribed from a mod's code.</exception>
    [TickThreadOnly]
    public static event Action<Villager> AppearedOrPresent
    {
        add
        {
            if (value is null) return;
            // a late call (code of the mod after it unloaded: its thread, a timer, an await) subscribes nothing, before the
            // tick check, so it never throws there; the handler (the gone mod's code) is not kept
            if (!ModContext.TryCaller("Villagers.AppearedOrPresent", out var ctx)) return;
            if (ctx is null) throw new InvalidOperationException(
                "Villagers.AppearedOrPresent: subscribe from your mod's code on the tick thread (OnLoad, a tick handler, Scheduler.Post)");
            Services.RequireTickThread("Villagers.AppearedOrPresent");
            if (!ArrivalMods.TryGetValue(ctx, out var m))
            {
                m = new ArrivalMod();
                var mine = m;
                // refused when the mod is gone (a dead instance on the tick): nothing of it is kept
                if (!ctx.TryOnRetiring(() =>
                    {
                        ArrivalMods.Remove(ctx);
                        mine.Handlers.Clear();
                        mine.Pump = null;
                    }))
                    return;
                ArrivalMods[ctx] = m;
                m.Pump = (in TickInfo _) => PumpArrivals(mine);
                ctx.Tick.Pre += m.Pump;
            }
            m.Handlers.Add(new VillagerArrivals.Handler(value));
        }
        remove
        {
            if (value is null || ModContext.CurrentMod is not { } ctx) return;
            Services.RequireTickThread("Villagers.AppearedOrPresent");
            if (!ArrivalMods.TryGetValue(ctx, out var m)) return;
            var i = m.Handlers.FindLastIndex(h => h.Action == value);
            if (i >= 0) m.Handlers.RemoveAt(i);
        }
    }

    private static void PumpArrivals(ArrivalMod m)
    {
        if (m.Handlers.Count == 0 || !Lifecycle.IsServerRunning) return;
        Arrivals.Pump(m.Handlers.ToArray(), h => m.Handlers.Contains(h));
    }

    /// <summary>The villagers of the server world now, for AppearedOrPresent; null when the world cannot be read this time
    /// (World.Find's "the entity count kept growing" while a world loads, kiln.creatures unavailable).</summary>
    internal static IReadOnlyList<Villager>? ScanForArrivals()
    {
        try { return List(); }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException) { return null; }
    }
}
