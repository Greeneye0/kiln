// SPDX-License-Identifier: MIT
// NativeTaming.PlaceBait's placements (docs/re/taming.md 11). The game's bait sensor takes the nearest entity of the
// animal's favourite bait template that carries the FoodBait marker in its template, is within its sensor range, in its
// view beyond a short distance and in its line of sight; it does not ask how the entity was made, so a bait Kiln spawns
// from that template is the same bait the player's item use throws. Kiln places one on the ground in front of the animal
// (or at the mod's spot), refuses every player its pickup (it is no player's item: a free bait otherwise), and answers with
// it only once the game's own state names that exact entity (DynamicWildlife.foodBaitEntityId). Every other ending takes
// Kiln's bait back and answers none; nothing of the game's is written, nothing is forced, no sensing is made up.
// Whether the animal reaches the bait and eats it stays the game's.
namespace Kiln;

/// <summary>The baits Kiln placed for animals, from the spawn until the game ate them or Kiln took them back.</summary>
internal static class NativeBaitRuntime
{
    /// <summary>Metres above the ground's surface: a body spawned into the ground can stick in it or fall through.</summary>
    internal const double Lift = 0.05;
    /// <summary>The ground is looked for from this high above the spot in front of the animal (a slope up) ...</summary>
    internal const double Above = 1.5;
    /// <summary>... down to this far below the animal's height (a slope down; deeper is a ledge, and no place for it).</summary>
    internal const double Below = 4.0;
    /// <summary>How long the animal's sensor has to name a placed bait: the game senses no new bait for 10 s after the
    /// animal's last one, reacts 0.5 s after it sensed one, and Kiln looks every 5 steps.</summary>
    /// <remarks>Kiln's own waiting budget, not the game's: no game memory is read or bound by it. It only outlasts those
    /// game times (taming.md 11); were a build to lengthen them, a placement would end NotSensed early (the bait taken
    /// back, none answered), never misread anything.</remarks>
    // kiln-game-value: not a game value: Kiln's own wait for the animal's sensor (outlasts the game's 10 s + 0.5 s)
    internal const double SenseSeconds = 15;
    /// <summary>How long a named bait may lie with no animal after it (its path failed, it fled, it forgot it) before Kiln
    /// takes it back: nothing of Kiln's is left lying, unpickable, for the session.</summary>
    internal const double AbandonSeconds = 30;

    // seams (tests): who places (ModContext.CurrentMod), the world's session, where a line goes
    internal static Func<object?> Owner = () => ModContext.CurrentMod;
    internal static Func<ulong> Epoch = () => (ulong)Lifecycle.ServerSession;
    internal static Action<object?, string> Say = SayDefault;

    private sealed class Placement
    {
        public required object? Owner;
        public required EntityId Creature;
        public required EntityRef Bait;
        public required IDisposable Guard;
        public required ulong Epoch;
        public required double PlacedAt;
        public readonly TaskCompletionSource<EntityId> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Named;
        public double NamedAt;
        public bool Retired;
    }

    private static readonly object Gate = new();
    private static readonly List<Placement> Placements = new();
    private static readonly HashSet<ModContext> WatchedMods = new();

    /// <summary>How many of Kiln's baits are out now (placed and not yet eaten, gone or taken back).</summary>
    internal static int Count
    {
        get { lock (Gate) return Placements.Count; }
    }

    private static INativeTamingWorld World => NativeTamingRuntime.World;

    /// <summary>Places the bait for <paramref name="s"/> (PlaceBait checked the caller, the animal and the distance).</summary>
    internal static Task<EntityId> Place(NativeTamingState s, WorldPosition? at, double distance)
    {
        var owner = Owner();
        var creature = s.Creature;
        lock (Gate)
            if (Placements.Any(p => p.Creature == creature && !p.Named))
                return Refuse(owner, "Pending", $"{creature} has a bait Kiln placed that it has not chosen yet; one at a time");
        // the game's sensor looks only while the animal has no bait (docs/re/taming.md 11)
        if (!s.Bait.IsNone || s.Phase is NativeTamingPhase.PursuingBait or NativeTamingPhase.EatingBait)
            return Refuse(owner, "HasBait", $"{creature} is after or eating a bait already ({s.Bait}); it senses no other until that is done");
        if (s.Required > 0 && s.Progress >= s.Required)
            return Refuse(owner, "Complete", $"{creature} has its {s.Required} steps already");
        if (World.Position(creature) is not { } from)
            return Refuse(owner, "CreatureGone", $"{creature} has no position");

        WorldPosition where;
        if (at is { } given) where = given;   // the mod's spot is the mod's: no ground snap, no nudge
        else
        {
            if (NativeTamingRuntime.Before(creature, distance) is not { } front)
                return Refuse(owner, "CreatureGone", $"{creature} has no position");
            var probe = front with { Y = front.Y + Above };
            if (World.GroundBelow(probe, Above + Below, out var noGround) is not { } ground)
                return Refuse(owner, "NoGround", $"no ground {distance:0.#} m in front of {creature}: {noGround}");
            where = ground with { Y = ground.Y + Lift };
        }

        var range = s.SensorRangeMeters;
        var far = Distance(from, where);
        if (!(far <= range))
            return Refuse(owner, "OutOfRange", $"{Show(where)} is {far:0.##} m from {creature}, beyond its bait sensor's {range:0.##} m");
        if (!World.CanProtect(out var noGuard))
            return Refuse(owner, "NoPickupGuard", $"a bait Kiln places must refuse every player its pickup, and it cannot here: {noGuard}");

        var bait = World.SpawnBait(s.BaitTemplate, where, out var refused);
        if (bait.IsNone)
            return Refuse(owner, "SpawnRefused", $"its bait {s.BaitTemplate} could not be spawned at {Show(where)}: {refused}");
        // refused from the step it exists; when that fails it goes again in this step, before any game program saw it
        var guard = World.ProtectBait(bait.Id, out var unguarded);
        if (guard is null)
        {
            var gone = TryDestroy(bait);
            return Refuse(owner, "NoPickupGuard", $"the pickup of bait {bait} could not be refused ({unguarded}); " +
                (gone is null ? "taken back" : "and taking it back failed: " + gone));
        }

        var p = new Placement
        {
            Owner = owner, Creature = creature, Bait = bait, Guard = guard, Epoch = Epoch(), PlacedAt = World.Now,
        };
        lock (Gate) Placements.Add(p);
        if (owner is ModContext mod)
        {
            bool watch;
            lock (Gate) watch = WatchedMods.Add(mod);
            if (watch) mod.Retiring += () => Retire(mod);
        }
        return p.Done.Task;
    }

    /// <summary>One look at every bait out (the taming tick calls it every step; it works every 5th, as the watch).</summary>
    internal static void Tick(ulong step)
    {
        if (step % 5 != 0) return;
        Placement[] all;
        lock (Gate)
        {
            if (Placements.Count == 0) return;
            all = Placements.ToArray();
        }
        var epoch = Epoch();
        var now = World.Now;
        foreach (var p in all)
        {
            try { Look(p, epoch, now); }
            catch (Exception x) when (x is KilnUnavailableException or InvalidOperationException or ArgumentException or NotSupportedException)
            {
                End(p, destroy: true, "Failed", $"Kiln could not look at bait {p.Bait} for {p.Creature} ({x.Message}); taken back");
            }
        }
    }

    private static void Look(Placement p, ulong epoch, double now)
    {
        // another world: its ids name nothing here, and the old world took its entities with it
        if (p.Epoch != epoch)
        {
            End(p, destroy: false, "WorldEnded", $"the world bait {p.Bait} was placed in ended");
            return;
        }
        if (p.Retired)
        {
            End(p, destroy: true, "Unloaded", $"the mod that placed bait {p.Bait} for {p.Creature} unloaded; taken back");
            return;
        }
        if (!World.BaitAlive(p.Bait))
        {
            // before it was named: someone else's doing (a mod's destroy). After: the game ate it, or it went
            if (!p.Named) End(p, destroy: false, "BaitGone", $"bait {p.Bait} was gone before {p.Creature} chose it");
            else End(p, destroy: false, null, null);
            return;
        }
        var s = NativeTamingRuntime.Read(p.Creature);
        var names = s is not null && s.Bait == p.Bait.Id;
        if (p.Named)
        {
            if (names) p.NamedAt = now;
            else if (now - p.NamedAt >= AbandonSeconds)
                End(p, destroy: true, "Abandoned", $"{p.Creature} left bait {p.Bait} for {AbandonSeconds:0} s; taken back");
            return;
        }
        if (names)
        {
            // the game's own sensor chose exactly this entity: placed. The guard stays until the bait is gone
            p.Named = true;
            p.NamedAt = now;
            p.Done.TrySetResult(p.Bait.Id);
            return;
        }
        if (s is null) End(p, destroy: true, "CreatureGone", $"{p.Creature} is gone; bait {p.Bait} taken back");
        else if (s.Phase is NativeTamingPhase.Tamed or NativeTamingPhase.Dead)
            End(p, destroy: true, "NoLongerWild", $"{p.Creature} is {s.Phase} now; bait {p.Bait} taken back");
        else if (!s.Bait.IsNone)
            End(p, destroy: true, "OtherBait", $"{p.Creature} chose another bait ({s.Bait}); bait {p.Bait} taken back");
        else if (now - p.PlacedAt >= SenseSeconds)
            End(p, destroy: true, "NotSensed", $"{p.Creature} did not choose bait {p.Bait} within {SenseSeconds:0} s; taken back");
    }

    /// <summary>A mod unloads: its baits go back (one it is still waiting for answers none). Another mod's stay.</summary>
    internal static void Retire(object owner)
    {
        Placement[] mine;
        lock (Gate)
        {
            mine = Placements.Where(p => ReferenceEquals(p.Owner, owner)).ToArray();
            if (owner is ModContext m) WatchedMods.Remove(m);
        }
        // the host unloads on the tick thread; off it the next look takes them back (they stay refused until then)
        var now = Backend.Current.IsTickThread;
        foreach (var p in mine)
        {
            if (now) End(p, destroy: true, "Unloaded", $"the mod that placed bait {p.Bait} for {p.Creature} unloaded; taken back");
            else
            {
                p.Retired = true;
                p.Done.TrySetResult(EntityId.None);
            }
        }
    }

    private static void End(Placement p, bool destroy, string? word, string? why)
    {
        lock (Gate)
            if (!Placements.Remove(p)) return;
        string? failed = destroy ? TryDestroy(p.Bait) : null;
        // after the destroy: no step in which a player could pick it up
        try { p.Guard.Dispose(); }
        catch (Exception x) when (x is InvalidOperationException or KilnUnavailableException) { failed ??= "its pickup guard: " + x.Message; }
        p.Done.TrySetResult(EntityId.None);   // a named bait's task has its answer already
        if (word is null && failed is not null) (word, why, failed) = ("Failed", $"bait {p.Bait} is gone, and dropping its guard failed: {failed}", null);
        // PlaceBait's own words, for the mod's log (its result is the entity or none): not TamingResult's refusals
        if (word is not null) Say(p.Owner, $"{word}: {why}" + (failed is null ? "" : $" (taking it back failed: {failed})"));
    }

    private static string? TryDestroy(EntityRef bait)
    {
        try
        {
            World.DestroyBait(bait);   // false: it was gone already, nothing to take back
            return null;
        }
        catch (Exception x) when (x is KilnUnavailableException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            return x.Message;
        }
    }

    private static Task<EntityId> Refuse(object? owner, string word, string why)
    {
        Say(owner, $"{word}: {why}");
        return Task.FromResult(EntityId.None);
    }

    private static double Distance(WorldPosition a, WorldPosition b)
    {
        double dx = a.X - b.X, dy = a.Y - b.Y, dz = a.Z - b.Z;
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    private static string Show(WorldPosition p) => FormattableString.Invariant($"({p.X:0.##}, {p.Y:0.##}, {p.Z:0.##})");

    // the mod's own log (it asked) and Kiln's
    private static void SayDefault(object? owner, string line)
    {
        var mod = owner as ModContext;
        mod?.Log.Warn("NativeTaming.PlaceBait: " + line);
        Backend.Current.Log(0, LogLevel.Info, $"Kiln.Taming: NativeTaming.PlaceBait ({mod?.Info.Id ?? "kiln"}): {line}");
    }

    /// <summary>Forgets every bait (tests, the service's reset): nothing is destroyed, no task is answered.</summary>
    internal static void Reset()
    {
        lock (Gate)
        {
            Placements.Clear();
            WatchedMods.Clear();
        }
        Owner = () => ModContext.CurrentMod;
        Epoch = () => (ulong)Lifecycle.ServerSession;
        Say = SayDefault;
        NativeBaitLab.Reset();
    }
}

/// <summary>PlaceBait's lab switch: on a lab server (<c>labbot.join</c>, kiln.labbot's own rule) with the file
/// <c>kiln/control/taming-bait.lab</c> only, so a lab can run the exact production code while <c>taming.native_bait</c>
/// stays off (policy) everywhere else. The file alone never turns it on.</summary>
internal static class NativeBaitLab
{
    internal const string FileName = "taming-bait.lab";
    internal const string LabRow = "labbot.join";

    internal static Func<bool> LabServer = () => Capabilities.Is(LabRow);
    internal static Func<bool> SwitchFile = () => File.Exists(Path.Combine(KilnPaths.Control, FileName));
    private static int _said;

    internal static bool Enabled()
    {
        if (!LabServer() || !SwitchFile()) return false;
        if (Interlocked.Exchange(ref _said, 1) == 0)
            Backend.Current.Log(0, LogLevel.Warn, $"Kiln.Taming: NativeTaming.PlaceBait runs on this lab server only ({LabRow} and " +
                $"kiln/control/{FileName}); {NativeTaming.BaitCapability} stays off (policy) for everyone else");
        return true;
    }

    internal static void Reset()
    {
        LabServer = () => Capabilities.Is(LabRow);
        SwitchFile = () => File.Exists(Path.Combine(KilnPaths.Control, FileName));
        _said = 0;
    }
}
