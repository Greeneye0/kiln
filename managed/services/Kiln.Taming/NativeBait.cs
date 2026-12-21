// SPDX-License-Identifier: MIT
using System.Buffers.Binary;

namespace Kiln;

// A NoTrack spawn's SpawnTime can repeat within a step. Also check the engine's actual generation and world.
internal readonly record struct BaitIdentity(EntityId Id, ulong Session, uint Generation);

/// <summary>Only pending placements belong to Kiln. A player may pick one up, and any animal may choose it.</summary>
internal static class NativeBaitRuntime
{
    internal const double Lift = 0.05;
    internal const double Above = 1.5;
    // kiln-game-value: not a game value: Kiln's pending observation window, allowing for the 10 s neediness delay and staggered sensor.
    internal const double SenseSeconds = 15;

    internal static Func<object?> Owner = () => ModContext.CurrentMod;
    internal static Func<ulong> Epoch = () => (ulong)Lifecycle.ServerSession;
    internal static Action<object?, string> Say = SayDefault;
    internal static Func<ServerPhase> Phase = () => Lifecycle.Phase;

    /// <summary>What a placement needs besides a server world, so taming.native_bait follows them (TamingCaps): the game's
    /// taming, the entity identity that tells this bait from a reused id (GameNativeTamingWorld.Identity), the wildlife
    /// scan of a removal (Adopted), Kiln's spawn and destroy, and what GameNativeTamingWorld.BaitReady asks of the session:
    /// kiln.spawn's world (spawn.world: the server world's save is loaded) and the entity serials (identity.entities). A build
    /// without one has the row off with its reason; one that still waits keeps the row waiting, named.</summary>
    internal static readonly string[] Needs =
        [NativeTaming.Capability, "world.entity_incarnation", WorldConcurrent.Capability, "world.find", "spawn.create", "spawn.destroy",
         "spawn.world", "identity.entities"];

    /// <summary>True on the thread the server world steps on while that world is here: a dedicated server's tick, or a world
    /// this game hosts (its own thread drives the mods while it runs, and its stop event runs there with the world intact).
    /// <paramref name="running"/>: Running only (a new placement); else Stopping too (a cleanup at the stop). A game client
    /// also runs Kiln's tick from its main menu (the UI thread) and from a joined game's client world (the main thread):
    /// kiln.spawn and kiln.world answer WRONG_THREAD there, and an entity id names nothing of a hosted world that closed.</summary>
    internal static bool ServerWorld(bool running) =>
        Phase() is var phase && (phase == ServerPhase.Running || !running && phase == ServerPhase.Stopping) &&
        Backend.Current.OnServerWorldThread;

    /// <summary>PlaceBait's switch (NativeTamingRuntime.BaitOn): the row is on, and a server world runs on this thread now.
    /// The row follows the session every 25 steps. Before a refusal it is reported again here, so a world's first steps (a
    /// ServerStartedEvent handler) are not refused by the menu's row, and a refusal names the row's reason of now (in the menu
    /// after a world whose save still loaded: the menu, not "waiting for spawn.world"). Only a refusal pays for the
    /// report.</summary>
    internal static bool On()
    {
        TamingCaps.Rows.Ensure();
        if (ServerWorld(running: true) && Capabilities.Is(NativeTaming.BaitCapability)) return true;
        TamingCaps.Rows.Refresh();
        return ServerWorld(running: true) && Capabilities.Is(NativeTaming.BaitCapability);
    }

    /// <summary>Why a placement cannot run in this step, though the row may still say on: the row follows the session every
    /// 25 steps, and kiln.spawn's spawn.world row too, so in a world's first steps (a host that went from one world straight
    /// into the next) kiln.spawn's world may not be there yet. The first need that is off now, named; null when all are on.
    /// GameNativeTamingWorld.BaitReady's reason, logged with the none a placement answers then.</summary>
    internal static string? NotReady() =>
        !Lifecycle.IsServerRunning ? "no server world runs here"
        : !Spawn.WorldRunning ? "spawn.world: the server world is not running yet (its save loads first)"
        : !WorldConcurrent.IsAvailable ? $"{WorldConcurrent.Capability}: kiln.world's reads are off on this build"
        : Needs.FirstOrDefault(n => !Capabilities.Is(n)) is { } off ? $"{off}: {Capabilities.Why(off)}"
        : !Content.GameDataAvailable ? "kiln.gamedata is not available on this build"
        : null;

    /// <summary>The exception of a PlaceBait the switch refuses: the row's own reason, or, where the row still says available,
    /// that no server world runs on this thread.</summary>
    internal static KilnUnavailableException Refusal() => ServiceCaps.Unavailable(NativeTaming.BaitCapability,
        Capabilities.Is(NativeTaming.BaitCapability) ? "NativeTaming.PlaceBait: " + NativeTaming.NoServerWorld : "NativeTaming.PlaceBait");

    private sealed class Placement
    {
        public required object? Owner;
        public required BaitIdentity Creature;
        public required BaitIdentity Body;
        public required EntityRef Bait;
        public required Guid Favourite;
        public required ulong Epoch;
        public required long Binding;
        public required double PlacedAt;
        public readonly TaskCompletionSource<EntityId> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Cleaning;
        public bool Warned;
    }

    private static readonly object Gate = new();
    private static readonly HashSet<Placement> Pending = [];
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ModContext, object> WatchedMods = new();
    private static INativeTamingWorld World => NativeTamingRuntime.World;
    internal static int Count { get { lock (Gate) return Pending.Count; } }

    // Any live mod whose code runs on the server world's thread (PlaceBait's switch): a server or both mod, and on a host a
    // client mod too, since the hosted world drives every mod there. A placement belongs to its mod until it unloads.
    private static bool Active(object? owner) => owner is not null && (owner is not ModContext mod || mod is { Alive: true, Unloading: false });

    internal static Task<EntityId> Place(object? owner, NativeTamingState s, WorldPosition? at, double distance)
    {
        var creature = s.Creature;
        if (!Active(owner)) return Refuse(owner, "Unloaded", "no live mod");
        if (!s.Bait.IsNone || s.Phase is NativeTamingPhase.PursuingBait or NativeTamingPhase.EatingBait)
            return Refuse(owner, "HasBait", $"{creature} already chose {s.Bait}");
        if (s.Required <= s.Progress) return Refuse(owner, "Complete", $"{creature} has no remaining steps");

        var epoch = Epoch();
        var binding = Capabilities.CurrentBinding.Epoch;
        Placement? p = null;
        try
        {
            if (!World.BaitReady(s.BaitTemplate, out var why))
                return Refuse(owner, "Unavailable", why ?? "bait support is off");
            var target = World.Identity(creature);
            if (target.Id != creature || target.Session == 0 || target.Generation == 0 || World.Position(creature) is not { } from)
                return Refuse(owner, "CreatureGone", $"cannot identify or locate {creature}");

            var range = s.SensorRangeMeters;
            if (!(range > 0) || !double.IsFinite(range))
                return Refuse(owner, "OutOfRange", $"no valid bait sensor range for {creature}");
            WorldPosition where;
            if (at is { } given) where = given;
            else
            {
                if (distance > range) return Refuse(owner, "OutOfRange", $"{distance} m exceeds {range} m");
                var facing = distance == 0 ? 0 : World.Yaw(creature);
                if (facing is not { } yaw || !float.IsFinite(yaw))
                    return Refuse(owner, "CreatureGone", $"cannot read the facing of {creature}");
                var radians = yaw * Math.PI / 180;
                var probe = new WorldPosition(from.X + Math.Sin(radians) * distance, from.Y + Above,
                    from.Z + Math.Cos(radians) * distance);
                var down = Math.Min(Queries.MaxRayLength, Above + range + Lift);
                if (World.GroundBelow(probe, down, out var miss) is not { } ground ||
                    !(ground.Y < probe.Y && ground.Y >= probe.Y - down))
                    return Refuse(owner, "NoGround", miss ?? "no ground under the spot");
                where = probe with { Y = ground.Y + Lift };
            }

            double dx = from.X - where.X, dy = from.Y - where.Y, dz = from.Z - where.Z;
            if (!(Math.Sqrt(dx * dx + dy * dy + dz * dz) <= range))
                return Refuse(owner, "OutOfRange", $"outside {creature}'s bait sensor ({range} m)");

            var now = World.Now;
            var bait = World.SpawnBait(s.BaitTemplate, where, out var refused);
            if (bait.IsNone) return Refuse(owner, "SpawnRefused", refused ?? "the game refused the spawn");
            BaitIdentity body;
            try
            {
                body = World.Identity(bait.Id);
                if (body.Id != bait.Id || body.Session != target.Session)
                    return Refuse(owner, "BaitGone", $"no matching live body for {bait}");
                if (body.Generation == 0) throw new InvalidOperationException($"no incarnation for {bait}");
            }
            catch
            {
                // No notification or tick has intervened. A failed initial generation read cannot be
                // retried safely after a callback or another step, even if the SpawnTime matches.
                if (epoch == Epoch() && binding == Capabilities.CurrentBinding.Epoch &&
                    (!bait.HasSerial || !World.DestroyBait(bait)))
                    Say(owner, $"Failed to roll back unverified transient bait {bait}");
                throw;
            }
            p = new Placement
            {
                Owner = owner, Creature = target, Body = body, Bait = bait, Favourite = s.BaitTemplate,
                Epoch = epoch, Binding = binding, PlacedAt = now,
            };
            var gone = false;
            lock (Gate)
            {
                Pending.Add(p);
                // the mod's unload ends its placements; refused when the mod went meanwhile (nothing is subscribed on it then)
                if (owner is ModContext mod && WatchedMods.TryAdd(mod, new object()) && !mod.TryOnRetiring(() => Retire(mod)))
                {
                    WatchedMods.Remove(mod);
                    gone = true;
                }
            }
            if (gone)
            {
                Cancel(p, "Unloaded", "the mod unloaded while its bait was placed");  // the unclaimed spawn goes with it
                return p.Done.Task;
            }
            World.PublishBait(bait, s.BaitTemplate, where);
            // The handler may unload, change worlds, destroy or replace either entity. Never credit a callback.
            if (!bait.HasSerial) Cancel(p, "Failed", "no spawn serial");
            else Inspect(p, published: true);
            return p.Done.Task;
        }
        catch (Exception e)
        {
            if (p is null) return Refuse(owner, "Failed", e.Message);
            Cancel(p, "Failed", e.Message);
            return p.Done.Task;
        }
    }

    internal static void Tick(ulong step)
    {
        if (step % 5 != 0) return;
        Placement[] all;
        lock (Gate)
        {
            if (Pending.Count == 0) return;
            all = Pending.ToArray();
        }
        foreach (var p in all)
        {
            try { Inspect(p, published: false); }
            catch (Exception e) { Cancel(p, "Failed", e.Message); }
        }
    }

    private static bool SameWorld(Placement p) => p.Epoch == Epoch() && p.Binding == Capabilities.CurrentBinding.Epoch;
    // The placement's world, on its own thread: only there are its entities read or removed.
    private static bool Here(Placement p) => SameWorld(p) && ServerWorld(running: false);
    private static bool Ours(Placement p)
    {
        if (World.Identity(p.Bait.Id) != p.Body || (p.Bait.HasSerial && !World.BaitAlive(p.Bait))) return false;
        var template = World.TemplateOf(p.Bait.Id) ?? throw new InvalidOperationException("cannot inspect live bait");
        return template == p.Favourite && World.Has(p.Bait.Id, "DoNotSave");
    }

    private static void Inspect(Placement p, bool published)
    {
        if (p.Done.Task.IsCompleted) { Cleanup(p); return; }
        if (!SameWorld(p)) { Cancel(p, "WorldEnded", "the world changed"); return; }
        if (!ServerWorld(running: false)) { Cancel(p, "WorldEnded", "no server world runs on this thread (a hosted world closed)"); return; }
        if (!Active(p.Owner)) { Cancel(p, "Unloaded", "the placing mod unloaded"); return; }
        if (!NativeTamingRuntime.Available() || !NativeTamingRuntime.BaitOn() ||
            NativeTamingRuntime.DynamicLayout().Why is not null || !World.BaitReady(p.Favourite, out _))
        {
            Cancel(p, "Unavailable", "placement support ended");
            return;
        }
        if (!Ours(p)) { Cancel(p, "BaitGone", "the placed bait is gone or changed"); return; }
        if (World.Identity(p.Creature.Id) != p.Creature ||
            NativeTamingRuntime.Read(p.Creature.Id, placement: true) is not { } s)
        {
            Cancel(p, "CreatureGone", "the animal is gone or changed");
            return;
        }
        if (!s.Tameable || s.Progress >= s.Required || s.Phase is NativeTamingPhase.Tamed or NativeTamingPhase.Dead ||
            s.BaitTemplate != p.Favourite)
            Cancel(p, "NoLongerWild", "the animal no longer takes this bait");
        else if (World.Now - p.PlacedAt >= SenseSeconds)
            Cancel(p, "NotSensed", "the observation window ended");
        else if (!s.Bait.IsNone && s.Bait != p.Bait.Id)
            Cancel(p, "OtherBait", $"the animal chose {s.Bait}");
        else if (!published && s.Bait == p.Bait.Id)
        {
            lock (Gate)
            {
                if (Active(p.Owner) && p.Done.TrySetResult(p.Bait.Id)) Pending.Remove(p);
            }
        }
    }

    // A pending request can lose to a different animal, or the game may select it just before a timeout
    // or unload. Never take it away in those cases. Scan only on removal, never on a normal tick.
    private static bool Adopted(EntityId bait)
    {
        foreach (var animal in World.Find("DynamicWildlife"))
        {
            var d = World.ReadBytes(animal, "DynamicWildlife");
            if (d is null || d.Length != NativeTamingRuntime.DynamicSize)
            {
                if (World.Exists(animal)) throw new InvalidOperationException($"cannot check bait selection for {animal}");
                continue;
            }
            if (BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(NativeTamingRuntime.Bait)) == bait.Value &&
                d[NativeTamingRuntime.State] != NativeTamingRuntime.StateDead && !World.Has(animal, "IsTame")) return true;
        }
        return false;
    }

    internal static void Retire(object owner)
    {
        Placement[] mine;
        lock (Gate)
        {
            mine = Pending.Where(p => ReferenceEquals(p.Owner, owner)).ToArray();
            if (owner is ModContext mod) WatchedMods.Remove(mod);
            foreach (var p in mine)
            {
                p.Done.TrySetResult(EntityId.None);
                p.Owner = null; // A delayed cleanup must not retain the retiring mod's load context.
            }
        }
        foreach (var p in mine)
        {
            if (Backend.Current.IsTickThread) Cleanup(p);
            Say(owner, $"Unloaded bait {p.Bait} for {p.Creature.Id}");
        }
    }

    private static void Cancel(Placement p, string word, string why)
    {
        var first = p.Done.TrySetResult(EntityId.None);
        Cleanup(p);
        if (first) Say(p.Owner, $"{word}: bait {p.Bait} for {p.Creature.Id}: {why}");
    }

    private static void Cleanup(Placement p)
    {
        lock (Gate)
        {
            if (!Pending.Contains(p) || p.Cleaning || !p.Done.Task.IsCompletedSuccessfully || !p.Done.Task.Result.IsNone) return;
            p.Cleaning = true;
        }
        try
        {
            // Off the world's own thread, or once it ended, nothing is touched: a hosted world that closed took its transient
            // bait with it, and its ids name nothing in the menu or a joined game.
            if (Here(p) && Ours(p) && !Adopted(p.Bait.Id))
            {
                // Even a failed serial capture can be cleaned up with the exact native generation.
                if (p.Bait.HasSerial) World.DestroyBait(p.Bait);
                else World.Destroy(p.Bait.Id);
                if (Here(p) && Ours(p)) throw new InvalidOperationException("the bait is still present");
            }
            lock (Gate) Pending.Remove(p);
        }
        catch (Exception e)
        {
            // A failed removal is not a new observation. Keep the exact stamp and retry on the tick.
            if (!p.Warned)
            {
                p.Warned = true;
                Say(p.Owner, $"Cleanup pending for bait {p.Bait}: {e.Message}");
            }
        }
        finally { lock (Gate) p.Cleaning = false; }
    }

    private static Task<EntityId> Refuse(object? owner, string word, string why)
    {
        Say(owner, $"{word}: {why}");
        return Task.FromResult(EntityId.None);
    }

    private static void SayDefault(object? owner, string line)
    {
        var mod = owner as ModContext;
        if (mod is { Alive: true }) mod.Log.Warn("NativeTaming.PlaceBait: " + line);
        Backend.Current.Log(0, LogLevel.Info, $"Kiln.Taming: NativeTaming.PlaceBait ({mod?.Info.Id ?? "kiln"}): {line}");
    }

    internal static void Reset()
    {
        lock (Gate)
        {
            foreach (var p in Pending) p.Done.TrySetResult(EntityId.None);
            Pending.Clear();
            WatchedMods.Clear();
        }
        Owner = () => ModContext.CurrentMod;
        Epoch = () => (ulong)Lifecycle.ServerSession;
        Say = SayDefault;
        Phase = () => Lifecycle.Phase;
    }
}
