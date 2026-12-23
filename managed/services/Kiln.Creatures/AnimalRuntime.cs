// SPDX-License-Identifier: MIT
// What Animals keeps running over the steps after a call (since 0.2.0-dev.32.37, kiln#257):
//   - Reset's job: the bed and target search's range query (NpcCommon.queryId) is never dropped behind the game's back.
//     The game keeps every range query in a world-wide table (at most 2048 live, freed only by its cancel or when the
//     owning entity is destroyed), so a query id cleared without the cancel would stay in that table for as long as the
//     animal lives. The job hands the query to the feeder search's slot with status Canceled, where the game's own food
//     program cancels it the same way the bed search does (docs/re/creatures.md 20), then makes the search forget it and
//     starts a new feeder search. A step at a time, each edit on the live bytes and only when they are still as seen.
//   - The watch: one pass over the tamed animals once a second while a mod listens to AnimalHungryChangedEvent or
//     AnimalBedLostEvent, or while AutoRepair is on. Per animal it reads a few bytes in place (no copies), keeps them in a
//     map of plain values, and posts the changes.
//   - AutoRepair (opt-in, off by default): an animal whose feeder search has waited on the same query past the threshold
//     is Reset (keeping its bed).
// Pumped from Kiln's service tick (AnimalsStartup); the tests pump it over a fake game.
using System.Buffers.Binary;

namespace Kiln;

/// <summary>One <see cref="Animals.Reset"/> under way: its writes and the steps after them.</summary>
internal sealed class AnimalResetJob
{
    internal enum Phase { Links, HandOff, HandedOff, Forget, Start, Starting }

    public required EntityId Animal;
    public required EntityId Bed, Displaced;
    /// <summary>The bed and target search's query when Reset was called (0: none to cancel).</summary>
    public uint Query;
    /// <summary>The feeder search's and path check's queries Reset ended (to see that the game did end them).</summary>
    public uint FoodQuery, PathQuery;
    public Phase At = Phase.Links;
    /// <summary>Set inside the hand-off's edit (the game's step), read after its answer.</summary>
    public bool TookQuery;
    public int Pumps;
    public long StartMs;
    public readonly List<Task<WorldWriteResult>> Waiting = [];
    public readonly List<WorldWriteResult> Results = [];
    public readonly TaskCompletionSource<AnimalResult> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>The jobs, the watch and AutoRepair over <see cref="IAnimalGame"/>. Tick thread only.</summary>
internal static class AnimalRuntime
{
    /// <summary>A Reset that is not through after this long answers not ok.</summary>
    internal const long ResetMs = 30_000;
    /// <summary>The watch's pass: once a second (the server steps 30 to 60 times a second).</summary>
    internal const long WatchMs = 1_000;
    /// <summary>AutoRepair's default threshold.</summary>
    internal static readonly TimeSpan DefaultStuck = TimeSpan.FromSeconds(60);

    internal static Func<long> NowMs = static () => Environment.TickCount64;

    private static readonly List<AnimalResetJob> Jobs = [];
    private static long _lookedMs = long.MinValue / 2;

    // ---- the service tick ----

    private static readonly object TickGate = new();
    private static IDisposable? _tick, _stopping;
    private static int _tickGeneration = -1;

    /// <summary>Puts <see cref="Pump"/> on Kiln's service tick (again after a host reload). Any thread.</summary>
    internal static void EnsureTick()
    {
        lock (TickGate)
        {
            if (_tick is not null && _tickGeneration == ServiceTick.Generation) return;
            var owner = ModContext.CurrentMod;
            ModContext.CurrentMod = null;  // the service owns the hook even if a mod asks first
            try
            {
                using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a mod's
                _stopping?.Dispose();
                _stopping = Events.On<ServerStoppingEvent>(static _ => WorldEnded(), EventPriority.Monitor);
                _tickGeneration = ServiceTick.Generation;
                _tick = ServiceTick.Add("kiln animals", static (in TickInfo _) => Pump());
            }
            finally { ModContext.CurrentMod = owner; }
        }
    }

    // A host can open another world with the same animal and query ids. Only the mods' repair settings carry over.
    private static void WorldEnded()
    {
        foreach (var job in Jobs.ToArray()) Finish(job, "the world closed during the reset");
        Watch.Clear();
        _lookedMs = long.MinValue / 2;
    }

    /// <summary>Tests: forget every job, the watch and every AutoRepair.</summary>
    internal static void Clear()
    {
        WorldEnded();
        lock (RepairGate) Repairs.Clear();
    }

    internal static int Running => Jobs.Count;

    /// <summary>One step: the jobs, then (once a second, <see cref="WatchMs"/>) the watch. Tick thread, no mod context.</summary>
    internal static void Pump()
    {
        var now = NowMs();
        var look = now - _lookedMs >= WatchMs;
        if (look)
        {
            _lookedMs = now;
            look = Watching || AutoRepairAfter is not null;
        }
        if (Jobs.Count == 0 && !look) return;
        var g = AnimalCaps.Game;
        var l = g.Layout(out _);
        if (l is null)
        {
            foreach (var j in Jobs.ToArray()) Finish(j, "animals.read went off");
            return;
        }
        foreach (var j in Jobs.ToArray())
        {
            try { Step(g, l, j); }
            catch (Exception e) { Finish(j, e.Message); }
        }
        if (look) Look(g, l);
    }

    // ---- Reset ----

    /// <summary>Starts a Reset (the call's checks are done): its first writes now, the rest at the next steps.</summary>
    internal static Task<AnimalResult> Reset(IAnimalGame g, AnimalLayout l, AnimalInfo a, bool keepBed)
    {
        var animal = a.Entity;
        var common = g.Read(animal, AnimalComponents.Common) ?? [];
        var dyn = g.Read(animal, AnimalComponents.Dynamic) ?? [];
        var job = new AnimalResetJob
        {
            Animal = animal, Bed = EntityId.None, Displaced = EntityId.None,
            Query = AnimalLayout.U32(common, l.CommonQueryId),
            FoodQuery = AnimalLayout.U32(dyn, l.FoodQueryId), PathQuery = AnimalLayout.U32(dyn, l.PathQueryId),
            StartMs = NowMs(),
        };
        var keep = keepBed ? a.Bed.Value : 0u;
        var targets = AnimalReads.Occupants(g, l);
        var drop = new HashSet<uint>(targets.Keys);
        drop.Remove(keep);
        if (!keepBed && a.Bed.Value != 0) drop.Add(a.Bed.Value);  // a bed that is gone is still the target it walks to
        job.Waiting.Add(g.Edit(animal, AnimalComponents.Dynamic, l.DynSize, l.ResetSearches));
        job.Waiting.Add(g.Edit(animal, AnimalComponents.Common, l.CommonSize, b => l.SetLinks(b, setBed: !keepBed, 0, drop, newSearch: true)));
        foreach (var (t, occupant) in targets)
            if (occupant == animal.Value && t != keep)
                job.Waiting.Add(g.Edit(new EntityId(t), AnimalComponents.Target, l.TargetSize, b => l.SetOccupant(b, animal.Value, 0)));
        Jobs.Add(job);
        EnsureTick();
        return job.Done.Task;
    }

    /// <summary>The animal is in a Reset now.</summary>
    internal static bool Resetting(EntityId animal)
    {
        foreach (var j in Jobs)
            if (j.Animal == animal) return true;
        return false;
    }

    private static void Step(IAnimalGame g, AnimalLayout l, AnimalResetJob j)
    {
        j.Pumps++;
        if (NowMs() - j.StartMs > ResetMs)
        {
            Finish(j, $"the game did not end the animal's searches within {ResetMs / 1000} s ({j.Pumps} steps, at {j.At})");
            return;
        }
        foreach (var w in j.Waiting)
            if (!w.IsCompleted) return;
        foreach (var w in j.Waiting)
        {
            var r = w.IsCompletedSuccessfully ? w.Result
                : AnimalResults.Write(j.Animal, "?", WorldWriteStatus.Faulted, w.Exception?.GetBaseException().Message ?? "a write was cancelled");
            j.Results.Add(r);
            if (!r.Ok)
            {
                j.Waiting.Clear();
                Finish(j, null);
                return;
            }
        }
        j.Waiting.Clear();
        var dyn = g.Read(j.Animal, AnimalComponents.Dynamic);
        var common = g.Read(j.Animal, AnimalComponents.Common);
        if (dyn is null || common is null || dyn.Length < l.DynSize)
        {
            Finish(j, $"{j.Animal} is no tamed animal now (it went away during the reset)");
            return;
        }
        var foodId = AnimalLayout.U32(dyn, l.FoodQueryId);
        var foodStatus = AnimalLayout.U8(dyn, l.FoodQueryStatus);
        // the game's periodic trigger may set WaitForResult over a Canceled in the step it reads it: end it again
        if (foodStatus == AnimalLayout.QueryWait && foodId != 0 && (foodId == j.FoodQuery || foodId == j.Query) ||
            AnimalLayout.U8(dyn, l.PathQueryStatus) == AnimalLayout.QueryWait && j.PathQuery != 0 && AnimalLayout.U32(dyn, l.PathQueryId) == j.PathQuery)
        {
            uint food = foodId == j.FoodQuery || foodId == j.Query ? foodId : uint.MaxValue, path = j.PathQuery == 0 ? uint.MaxValue : j.PathQuery;
            j.Waiting.Add(g.Edit(j.Animal, AnimalComponents.Dynamic, l.DynSize, b => l.CancelFeederSearch(b, food, path)));
            return;
        }
        switch (j.At)
        {
            case AnimalResetJob.Phase.Links:
            case AnimalResetJob.Phase.HandOff:
                if (j.Query == 0 || AnimalLayout.U32(common, l.CommonQueryId) != j.Query)
                {
                    j.At = AnimalResetJob.Phase.Start;  // none, or the game cancelled and replaced it itself
                    goto case AnimalResetJob.Phase.Start;
                }
                j.At = AnimalResetJob.Phase.HandOff;
                if (foodId != 0 || foodStatus == AnimalLayout.QueryWait) return;  // the feeder search's query ends first
                j.At = AnimalResetJob.Phase.HandedOff;
                j.TookQuery = false;
                j.Waiting.Add(g.Edit(j.Animal, AnimalComponents.Dynamic, l.DynSize, b => j.TookQuery = l.HandOffQuery(b, j.Query)));
                return;
            case AnimalResetJob.Phase.HandedOff:
                if (!j.TookQuery)
                {
                    j.At = AnimalResetJob.Phase.HandOff;  // the slot was taken in between: again when it is free
                    return;
                }
                // the game cancels it at its next step; the search forgets it now (it asks a new one at its next search)
                j.At = AnimalResetJob.Phase.Forget;
                j.Waiting.Add(g.Edit(j.Animal, AnimalComponents.Common, l.CommonSize, b => l.DropQuery(b, j.Query)));
                return;
            case AnimalResetJob.Phase.Forget:
            case AnimalResetJob.Phase.Start:
                j.At = AnimalResetJob.Phase.Start;
                if (foodStatus == AnimalLayout.QueryCancel && foodId != 0) return;  // the game has not taken a cancel yet
                if (foodId != 0 || foodStatus != AnimalLayout.QueryIdle)
                {
                    Finish(j, null);  // a search runs already (the game's own trigger started it)
                    return;
                }
                j.At = AnimalResetJob.Phase.Starting;
                j.Waiting.Add(g.Edit(j.Animal, AnimalComponents.Dynamic, l.DynSize, l.StartFeederSearch));
                return;
            case AnimalResetJob.Phase.Starting:
                Finish(j, null);
                return;
        }
    }

    private static void Finish(AnimalResetJob j, string? why)
    {
        Jobs.Remove(j);
        var bad = j.Results.FirstOrDefault(r => !r.Ok);
        j.Done.TrySetResult(new AnimalResult
        {
            Ok = why is null && bad is null, Animal = j.Animal, Bed = j.Bed, Displaced = j.Displaced, Writes = j.Results.ToArray(),
            Reason = why ?? (bad is null ? null : $"{bad.Component} of {bad.Entity}: {bad.Reason ?? bad.Status.ToString()}"),
        });
    }

    // ---- the watch ----

    private struct Seen
    {
        public byte Needs;
        public uint Bed, Food, Path;
        public long WaitSince;  // when Food/Path started waiting (0: not waiting)
        public long RepairedAt;
        public int Pass;
    }

    private static readonly Dictionary<uint, Seen> Watch = [];
    private static readonly List<uint> Gone = [];
    private static int _pass;

    private static bool Watching =>
        Events.HasSubscribers<AnimalHungryChangedEvent>() || Events.HasSubscribers<AnimalBedLostEvent>();

    /// <summary>One pass of the watch: posts the changes and starts AutoRepair's resets. An animal seen for the first time
    /// raises nothing.</summary>
    internal static void Look(IAnimalGame g, AnimalLayout l)
    {
        _pass++;
        var now = NowMs();
        var stuck = AutoRepairAfter;
        Span<byte> b4 = stackalloc byte[4];
        Span<byte> b1 = stackalloc byte[1];
        foreach (var e in g.Find(AnimalComponents.Dynamic))
        {
            if (!g.Has(e, AnimalComponents.Tame)) continue;
            byte needs = g.Peek(e, AnimalComponents.Saved, l.Needs, b1) ? b1[0] : (byte)0;
            uint bed = g.Peek(e, AnimalComponents.Common, l.BedId, b4) ? BinaryPrimitives.ReadUInt32LittleEndian(b4) : 0;
            uint food = g.Peek(e, AnimalComponents.Dynamic, l.FoodQueryStatus, b1) && b1[0] == AnimalLayout.QueryWait &&
                g.Peek(e, AnimalComponents.Dynamic, l.FoodQueryId, b4) ? BinaryPrimitives.ReadUInt32LittleEndian(b4) : 0;
            uint path = g.Peek(e, AnimalComponents.Dynamic, l.PathQueryStatus, b1) && b1[0] == AnimalLayout.QueryWait &&
                g.Peek(e, AnimalComponents.Dynamic, l.PathQueryId, b4) ? BinaryPrimitives.ReadUInt32LittleEndian(b4) : 0;
            if (!Watch.TryGetValue(e.Value, out var was))
            {
                Watch[e.Value] = new Seen { Needs = needs, Bed = bed, Food = food, Path = path, WaitSince = food != 0 || path != 0 ? now : 0, Pass = _pass };
                continue;
            }
            var hungry = (l.NeedsOf(needs) & AnimalNeeds.Food) != 0;
            if (hungry != ((l.NeedsOf(was.Needs) & AnimalNeeds.Food) != 0) && Events.HasSubscribers<AnimalHungryChangedEvent>())
                Events.Post(new AnimalHungryChangedEvent(e, hungry, l.NeedsOf(needs)));
            if (was.Bed != 0 && bed == 0 && Events.HasSubscribers<AnimalBedLostEvent>())
                Events.Post(new AnimalBedLostEvent(e, new EntityId(was.Bed)));
            // the same query waiting on (a new search has a new id): since when
            var waitSince = food == 0 && path == 0 ? 0 : (food != 0 && food == was.Food) || (path != 0 && path == was.Path) ? was.WaitSince : now;
            var repairedAt = was.RepairedAt;
            if (stuck is { } after && waitSince != 0 && now - waitSince >= (long)after.TotalMilliseconds &&
                now - repairedAt >= (long)after.TotalMilliseconds && !Resetting(e) && g.CanWrite(out _))
            {
                repairedAt = now;
                AutoRepaired++;
                Backend.Current.Log(0, LogLevel.Info, $"kiln.creatures: Animals.AutoRepair resets {e} (its feeder search waited " +
                                                      $"{(now - waitSince) / 1000} s on one query)");
                if (AnimalReads.Animal(g, l, e) is { } a) _ = Reset(g, l, a, keepBed: true);
            }
            Watch[e.Value] = new Seen { Needs = needs, Bed = bed, Food = food, Path = path, WaitSince = waitSince, RepairedAt = repairedAt, Pass = _pass };
        }
        Gone.Clear();
        foreach (var (k, v) in Watch)
            if (v.Pass != _pass) Gone.Add(k);
        foreach (var k in Gone) Watch.Remove(k);
    }

    // ---- AutoRepair ----

    private static readonly object RepairGate = new();
    private static readonly List<Repair> Repairs = [];

    /// <summary>How many resets AutoRepair made since the start (a count for /creature animals and the lab).</summary>
    internal static int AutoRepaired;

    internal sealed class Repair(TimeSpan after) : IDisposable
    {
        public readonly TimeSpan After = after;
        public void Dispose()
        {
            lock (RepairGate) Repairs.Remove(this);
        }
    }

    /// <summary>The shortest threshold any holder asked for; null when none.</summary>
    internal static TimeSpan? AutoRepairAfter
    {
        get
        {
            lock (RepairGate)
            {
                TimeSpan? min = null;
                foreach (var r in Repairs)
                    if (min is null || r.After < min) min = r.After;
                return min;
            }
        }
    }

    /// <summary>A late call's answer: a request that was never added (disposing it removes nothing).</summary>
    internal static IDisposable NoRepair => new Repair(TimeSpan.Zero);

    internal static IDisposable AddRepair(TimeSpan after, ModContext? mod)
    {
        var r = new Repair(after);
        void Add()
        {
            lock (RepairGate) Repairs.Add(r);
        }
        if (mod is null) Add();  // an admin's (/creature animals autorepair): Kiln's own
        // the mod's unload takes it back; refused (nothing added) when the mod went meanwhile
        else if (!mod.TryRegister(Add, r.Dispose, r.Dispose)) return r;
        EnsureTick();
        return r;
    }
}

/// <summary>Started at Kiln's first service tick (ServiceTick.AutoStart): the animals' rows and the tick that runs Reset's
/// steps, the watch and AutoRepair (it does nothing while none of them is wanted).</summary>
internal static class AnimalsStartup
{
    static AnimalsStartup()
    {
        CreatureModelSync.TemplateNames = static t => Creatures.Template(t)?.Name;  // CreatureModels, joined clients too
        try { AnimalCaps.Report(); }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException) { /* reported at the first use */ }
        AnimalRuntime.EnsureTick();
    }
}
