// SPDX-License-Identifier: MIT
// A villager world that plays the game's rules for home, leash and bed (server 26430253, docs/re/creatures.md 7.6
// "Home, leash and bed"), so Follow and Stay are tested against what the game would do with their commands:
//   - Reset (NpcCommandEvent 0) teleports the villager and makes the point its home (ActiveNpcStateSaved.spawnPosition);
//   - GoToPosition (1) walks it there (here: it arrives in the next step, 3 m short, as villagers do);
//   - the engine's Teleport component moves it and leaves the home alone;
//   - npc_active_behavior's leash: while its routine runs (a player near), a villager farther than
//     max(targetRadius, bedRadius) + 1 m from home is teleported home;
//   - npc_bed's upkeep: a bed farther from the home than bedRadius is unassigned, on both ends, for good.
// bedRadius is the one the villager reads now: Kiln's private template copy when it has one.

namespace Kiln.CreaturesTests;

internal sealed class FakeVillagerWorld : IVillagerGame
{
    internal sealed class Npc
    {
        public WorldPosition Position, Home;
        public WorldPosition? Bed;           // its bed, while assigned
        public WorldPosition? Walking;       // a GoTo it is following
        public double TargetRadius = 8, BedRadius = 50;
        public double? CopyBedRadius;        // Kiln's private ActiveNpcState copy
        public int Copies;                   // how many times a copy was made
        public bool NoPath;                  // since 0.2.0-dev.32.3: his walks end where he stands (no path to the point)
        public VillagerState State = VillagerState.Idle;  // since 0.2.0-dev.32.3
    }

    public long NowMs { get; set; }
    public long Session { get; set; } = 1;

    /// <summary>Whether the villager's routine runs (a player near): the leash only acts then.</summary>
    public bool RoutineRuns { get; set; } = true;

    /// <summary>False: the game refuses Kiln's template copy (reflection or the slot unreadable).</summary>
    public bool CopiesWork { get; set; } = true;

    /// <summary>False: the engine teleport is unavailable on this build.</summary>
    public bool TeleportWorks { get; set; } = true;

    /// <summary>A teleport takes this many steps (the engine's takes 2-3).</summary>
    public int TeleportSteps { get; set; }

    public readonly Dictionary<EntityId, WorldPosition> Others = [];

    /// <summary>Targets in the air now (a player gliding, falling or flying).</summary>
    public readonly HashSet<EntityId> Airborne = [];
    public readonly Dictionary<EntityId, Npc> Npcs = [];
    public readonly List<string> Commands = [];
    public readonly List<string> Warnings = [];
    private readonly List<(EntityId E, WorldPosition At, int Steps, TaskCompletionSource<bool> Done)> _teleports = [];

    public Villager Add(uint entity, WorldPosition at, WorldPosition? bed = null)
    {
        Npcs[new EntityId(entity)] = new Npc { Position = at, Home = at, Bed = bed ?? at };
        return new Villager(new EntityId(entity), 0xabc00000u + entity);
    }

    public Npc Of(Villager v) => Npcs[v.Entity];

    public double Leash(Npc n) => Math.Max(n.TargetRadius, n.CopyBedRadius ?? n.BedRadius) + 1;

    // ---- IVillagerGame ----

    public bool TryGetPosition(EntityId entity, out WorldPosition position)
    {
        if (Npcs.TryGetValue(entity, out var n))
        {
            position = n.Position;
            return true;
        }
        return Others.TryGetValue(entity, out position);
    }

    public bool InAir(EntityId entity) => Airborne.Contains(entity);

    public VillagerState StateOf(EntityId entity) => Npcs.TryGetValue(entity, out var n) ? n.State : VillagerState.Invalid;

    public bool TryGetHome(EntityId entity, out WorldPosition home)
    {
        home = default;
        if (!Npcs.TryGetValue(entity, out var n)) return false;
        home = n.Home;
        return true;
    }

    public void GoTo(Villager v, WorldPosition at)
    {
        Commands.Add($"goto {v.Entity.Value} {at}");
        if (Npcs.TryGetValue(v.Entity, out var n)) n.Walking = at;
    }

    public void Reset(Villager v, WorldPosition at)
    {
        Commands.Add($"reset {v.Entity.Value} {at}");
        if (!Npcs.TryGetValue(v.Entity, out var n)) return;
        n.Position = at;
        n.Home = at;
        n.Walking = null;
    }

    public Task? Move(Villager v, WorldPosition at, EntityId nextTo)
    {
        Commands.Add($"teleport {v.Entity.Value} {at}");
        if (!TeleportWorks || !Npcs.ContainsKey(v.Entity)) return null;
        if (_teleports.Any(t => t.E == v.Entity)) return Task.FromResult(false);  // one in flight: refused
        var dest = nextTo.IsNone ? at : at with { X = at.X + 1.5 };
        var done = new TaskCompletionSource<bool>();
        _teleports.Add((v.Entity, dest, TeleportSteps, done));
        if (TeleportSteps == 0) Land();
        return done.Task;
    }

    public double LeashOf(Villager v) => Npcs.TryGetValue(v.Entity, out var n) ? Leash(n) : double.NaN;

    public bool Widen(Villager v, double bedRadius)
    {
        Commands.Add($"widen {v.Entity.Value} {bedRadius}");
        if (!CopiesWork || !Npcs.TryGetValue(v.Entity, out var n)) return false;
        if (n.CopyBedRadius is null) n.Copies++;
        n.CopyBedRadius = bedRadius;
        return true;
    }

    /// <summary>False: kiln.creatures refuses a narrow now (a mod unloading off the tick thread as a hosted world
    /// closes).</summary>
    public bool NarrowWorks { get; set; } = true;

    public bool Narrow(Villager v)
    {
        Commands.Add($"narrow {v.Entity.Value}");
        if (!NarrowWorks) return false;
        if (Npcs.TryGetValue(v.Entity, out var n)) n.CopyBedRadius = null;
        return true;
    }

    /// <summary>Kiln's layers kiln.creatures still holds after a world closed, by entity id: they come back on the
    /// entity of the next world with that id (kiln.creatures re-points a copy for an entity of the same template).</summary>
    public readonly Dictionary<EntityId, double> NativeLayers = [];

    public void NarrowAll()
    {
        Commands.Add("narrow-all");
        NativeLayers.Clear();
        foreach (var n in Npcs.Values) n.CopyBedRadius = null;
    }

    private readonly Dictionary<object, List<Action>> _retirers = [];

    public bool TryWhenRetired(object owner, Action retired)
    {
        if (!_retirers.TryGetValue(owner, out var l)) _retirers[owner] = l = [];
        l.Add(retired);
        return true;
    }

    /// <summary>The mod unloads: its Retiring handlers run (once).</summary>
    public void Unload(object owner)
    {
        if (!_retirers.Remove(owner, out var l)) return;
        foreach (var a in l) a();
    }

    /// <summary>The server world closes and the next one loads (a hosted world loaded again): every villager is gone,
    /// Kiln's layers kiln.creatures did not drop stay behind, and the next world's villager with the same entity id
    /// reads such a layer again.</summary>
    public void NextWorld()
    {
        foreach (var (e, n) in Npcs)
            if (n.CopyBedRadius is { } r)
                NativeLayers[e] = r;
        Npcs.Clear();
        Session++;
    }

    /// <summary>A villager of the next world: a layer left behind on his entity id is read by him.</summary>
    public Villager AddInNextWorld(uint entity, WorldPosition at, WorldPosition? bed = null)
    {
        var v = Add(entity, at, bed);
        if (NativeLayers.TryGetValue(v.Entity, out var r)) Of(v).CopyBedRadius = r;
        return v;
    }

    public void Warn(string text) => Warnings.Add(text);

    // ---- the game's step ----

    private void Land()
    {
        foreach (var t in _teleports.Where(t => t.Steps <= 0).ToList())
        {
            _teleports.Remove(t);
            if (Npcs.TryGetValue(t.E, out var n))
            {
                n.Position = t.At;
                n.Walking = null;
            }
            t.Done.SetResult(true);
        }
    }

    /// <summary>One game update: teleports land, walks arrive, the leash and the bed upkeep run.</summary>
    public void Step()
    {
        for (var i = 0; i < _teleports.Count; i++) _teleports[i] = _teleports[i] with { Steps = _teleports[i].Steps - 1 };
        Land();
        foreach (var n in Npcs.Values)
        {
            if (n.Walking is not null && RoutineRuns && n.NoPath) n.Walking = null;  // the walk ends where he stands
            if (n.Walking is { } w && RoutineRuns)
            {
                // arrives 3 m short of the target, on the side it came from
                var d = n.Position.DistanceTo(w);
                n.Position = d <= 3 ? n.Position : new WorldPosition(w.X + (n.Position.X - w.X) * 3 / d, w.Y, w.Z + (n.Position.Z - w.Z) * 3 / d);
                n.Walking = null;
            }
            if (RoutineRuns && n.Position.DistanceTo(n.Home) > Leash(n)) n.Position = n.Home;  // the leash: home
            if (n.Bed is { } b && b.DistanceTo(n.Home) > (n.CopyBedRadius ?? n.BedRadius)) n.Bed = null;  // bed upkeep
        }
    }

    /// <summary>Kiln's pump once a second and the game's updates in between.</summary>
    public void Run(VillagerFollows follows, int seconds)
    {
        for (var s = 0; s < seconds; s++)
        {
            follows.Pump();
            Step();
            Step();
            NowMs += 1000;
        }
    }
}
