// SPDX-License-Identifier: MIT
// Villagers: the game's friendly NPCs (npc_active_behavior) commanded through their own event, NpcCommandEvent. It
// addresses an NPC by NpcId, FNV-1a-32 of its template GUID (ActiveNpcState.npcId). Evidence: docs/re/creatures.md 7.6.
//   GoToPosition: state Roam, decision WantsToRoam, NpcCommon.currentTargetPosition = the point.
//   Reset: teleports it, ActiveNpcStateSaved.spawnPosition = the point, state Start (what the game does when a player
//   moves a placed NPC with its summon tool).
// Follow and Stay never send Reset (VillagerFollows.cs): the home must stay, or the game drops the villager's bed.
// Docs: docs/kiln/services/npcs.md ("Villagers: follow, stay, home and bed").

namespace Kiln;

/// <summary>keen::active_npc::State.</summary>
public enum VillagerState : byte
{
    /// <summary>No state: the entity is not a villager, or it is gone.</summary>
    Invalid = 0,
    /// <summary>The state machine's first state. NPCs stay here without a player near, and the game ignores a
    /// <see cref="Villager.GoTo(WorldPosition)"/> while they do.</summary>
    Start,
    /// <summary>Looking for a bed.</summary>
    FindBed,
    /// <summary>Idle.</summary>
    Idle,
    /// <summary>Deciding what to do next.</summary>
    DecideTask,
    /// <summary>Looking for a target to go to.</summary>
    FindTarget,
    /// <summary>Walking to its target.</summary>
    GoToTarget,
    /// <summary>Roaming around its home.</summary>
    Roam,
    /// <summary>Sleeping.</summary>
    Sleep,
    /// <summary>Sitting.</summary>
    Sitting,
    /// <summary>Interacting with something.</summary>
    Interacting,
    /// <summary>Socializing with another NPC.</summary>
    NpcSocializing,
    /// <summary>Eating.</summary>
    Eating,
    /// <summary>Waiting close to a player.</summary>
    WaitingCloseToPlayer,
    /// <summary>Stepping out of the way of a player's building cursor.</summary>
    AvoidBuildingCursor,
    /// <summary>Moving away from water.</summary>
    AvoidWater,
    /// <summary>In water.</summary>
    InsideWater,
    /// <summary>Finishing the task it was on.</summary>
    FinishTask,
}

/// <summary>A villager's state machine changed (<see cref="Villager.State"/>, the game's <c>DynamicActiveNpcState</c>). Polled about four times a second for villagers
/// Kiln commands or <see cref="Villagers.Watch"/>es, and once a second for every villager while someone subscribes. Tick
/// thread. Observe only.</summary>
public sealed class VillagerStateEvent : KilnEvent
{
    internal VillagerStateEvent(EntityId entity, uint npcId, VillagerState from, VillagerState to)
    {
        Entity = entity;
        NpcId = npcId;
        From = from;
        To = to;
    }

    /// <summary>The villager's entity.</summary>
    public EntityId Entity { get; }
    /// <summary>The villager's roster id: FNV-1a-32 of its template GUID (<see cref="Villager.NpcId"/>).</summary>
    public uint NpcId { get; }
    /// <summary>The state it left.</summary>
    public VillagerState From { get; }
    /// <summary>The state it entered.</summary>
    public VillagerState To { get; }
    /// <summary>The villager, its roster id and the change, for a log line.</summary>
    public override string ToString() => $"villager {Entity} (0x{NpcId:x8}): {From} -> {To}";
}

/// <summary>One friendly NPC. Commands are the game's NpcCommandEvent, sent in the next sim step.</summary>
public sealed partial class Villager
{
    internal Villager(EntityId entity, uint npcId)
    {
        Entity = entity;
        NpcId = npcId;
    }

    /// <summary>The villager's entity.</summary>
    public EntityId Entity { get; }
    /// <summary>FNV-1a-32 of its template GUID, the id of the game's roster.</summary>
    public uint NpcId { get; }
    /// <summary>Its state machine now (Invalid when it is gone). Tick thread.</summary>
    public VillagerState State => World.TryRead<byte>(Entity, "DynamicActiveNpcState", out var s) ? (VillagerState)s : VillagerState.Invalid;
    /// <summary>Where it stands, null when it is gone.</summary>
    public WorldPosition? Position => World.Position(Entity);
    /// <summary>A <see cref="Follow"/> is running for it (false for a <see cref="Stay"/>).</summary>
    public bool IsFollowing => Villagers.IsFollowing(Entity);

    /// <summary>Walks to <paramref name="target"/> (the game's GoToPosition). It finds its way with the path grid, which
    /// exists near players; then its normal behaviour goes on, and its home stays where it was. The game ignores this while the
    /// NPC is in state <see cref="VillagerState.Start"/>, where NPCs stay without a player. A target farther from home than the
    /// villager's leash (bed radius + 1 m, 51 m for the game's villagers): the game takes him home on the way. Ends a
    /// <see cref="Follow"/> or a <see cref="Stay"/>.</summary>
    [RequiresCapability("kiln.creatures")]
    public void GoTo(WorldPosition target)
    {
        using var walk = Villagers.Walks.Manual(Entity, "GoTo", stop: false);
        Villagers.StopFollow(Entity);
        Villagers.Holds.End(Entity);
        Villagers.Send(1, NpcId, target, 0);
    }

    /// <summary>Teleports it to <paramref name="at"/> and makes that its home (the game's Reset, what its summon tool does).
    /// The game then drops a bed farther than the villager's bed radius (50 m) from the new home. Ends a
    /// <see cref="Follow"/> or a <see cref="Stay"/>.</summary>
    [RequiresCapability("kiln.creatures")]
    public void Teleport(WorldPosition at, float yawDegrees = 0)
    {
        using var walk = Villagers.Walks.Manual(Entity, "Teleport", stop: false);
        Villagers.StopFollow(Entity);
        Villagers.Holds.End(Entity);
        Villagers.Send(0, NpcId, at, yawDegrees);
    }

    /// <summary>Stays where it stands; its home and its bed stay as they are (since 0.2.0-dev.31.32: before, the spot
    /// became its home). Kiln holds it there: a GoTo back when it is more than 4 m off, the engine's teleport from beyond
    /// 40 m, and its leash widened for it alone when the spot is far from home. Its own routine still runs in between.
    /// Calling it again within 4 m of the spot changes nothing. Ends with <see cref="StopFollowing"/>, <see cref="GoTo"/>,
    /// <see cref="Teleport"/>, <see cref="Follow"/>, its despawn or the calling mod's unload; nothing of it is saved.
    /// Ends a <see cref="Follow"/>.</summary>
    [RequiresCapability("kiln.creatures")]
    public void Stay()
    {
        using var walk = Villagers.Walks.Manual(Entity, "Stay");
        Villagers.Holds.End(Entity);
        Villagers.Follows.Stay(this, ModContext.CurrentMod);
        // since 0.2.0-dev.32.3 (Living Legends #51): a passive hold keeps his home (it decides nothing)
        if (Villagers.Follows.IsStaying(Entity)) Villagers.HoldForStay(this);
    }

    /// <summary>Keeps walking after <paramref name="target"/> (a GoTo when it is farther than <paramref name="distance"/>
    /// + 2 m; since 0.2.0-dev.32, while it walks, the GoTo is aimed again at where the target is now, at most every half
    /// second, until it is within <paramref name="distance"/>: see <see cref="VillagerFollowOptions.ReAim"/>, and
    /// <see cref="FollowWith"/> to set off sooner), and is teleported next to it beyond <paramref name="catchUp"/> metres
    /// with the engine's teleport (fast travel's), which leaves its home alone. Its home and its bed stay as they are (since 0.2.0-dev.31.32: before, each
    /// catch-up moved the home and the game dropped a bed 50 m away). While it has to go farther than its leash (bed
    /// radius + 1 m from home), Kiln widens the leash for it alone, in a private template copy that is never saved. Ends
    /// with <see cref="StopFollowing"/>, <see cref="Stay"/>, <see cref="GoTo"/>, <see cref="Teleport"/>, the target's or
    /// the villager's despawn or the calling mod's unload; the game then takes a villager beyond its leash home.</summary>
    /// <remarks>Since 0.2.0-dev.32.3 (Living Legends #50): a follower who makes no headway for 6 s while the target is
    /// farther than <paramref name="distance"/> + 2 m has no path to it (a bridge, a ladder, a platform), and is
    /// teleported next to it as beyond <paramref name="catchUp"/> (<see cref="VillagerFollowOptions.NoPathCatchUp"/>); he
    /// stands where his walk ended meanwhile (the game's own roam no longer walks him toward home), also when he stands
    /// near the target. A villager asleep in his bed gets up the game's way first (Living Legends #48).</remarks>
    /// <param name="target">Whom he follows.</param>
    /// <param name="distance">How close he keeps, in metres. Less than 1 counts as 1; <see cref="FollowWith"/> takes less.</param>
    /// <param name="catchUp">Beyond this many metres he is teleported next to the target; 0 or less: never.</param>
    public void Follow(EntityId target, double distance = 4, double catchUp = 40) =>
        Villagers.StartFollow(this, target, distance >= 1 ? distance : 1, catchUp);

    /// <summary><see cref="Follow"/> with options (since 0.2.0-dev.32, mod API 0.2.33; Living Legends #45): how close he
    /// keeps, when he catches up, and how soon he sets off (<see cref="VillagerFollowOptions.StartDistance"/>; Follow's is
    /// its distance + 2 m). <see cref="VillagerFollowOptions.Default"/> is exactly <c>Follow(target)</c>. Ends as Follow
    /// does. A name of its own: <see cref="Follow"/> takes no new overload.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A distance is not a number, <see cref="VillagerFollowOptions.Distance"/>
    /// is negative or infinite, or <see cref="VillagerFollowOptions.StartDistance"/> is nearer than it or infinite.</exception>
    public void FollowWith(EntityId target, VillagerFollowOptions options)
    {
        VillagerFollows.Check(options);
        Villagers.StartFollow(this, target, options.Distance, options.CatchUp, options.StartDistance, options.ReAim,
            options.NoPathCatchUp <= TimeSpan.Zero ? 0 : (long)Math.Min(options.NoPathCatchUp.TotalMilliseconds, long.MaxValue / 2),
            options.KeepHome);
    }

    /// <summary>Ends a <see cref="Follow"/> or a <see cref="Stay"/>. Its home and bed are as they were; a villager farther
    /// from home than its leash is taken home by the game (its own teleport), otherwise its routine goes on where it
    /// is.</summary>
    public void StopFollowing()
    {
        using var walk = Villagers.Walks.Manual(Entity, "StopFollowing");
        Villagers.StopFollow(Entity);
    }

    /// <summary>The villager, its roster id and its state now, for a log line.</summary>
    public override string ToString() => $"villager {Entity} (0x{NpcId:x8}) {State}";
}

/// <summary>Friendly NPCs (villagers, crafters, traders, recruited NPCs, clones): find them and command them.</summary>
[ServerOnly]
public static unsafe partial class Villagers
{
    private const long PollMs = 250, AllPollMs = 1000;

    /// <summary>The follows and stays Kiln runs (tests give it a fake game).</summary>
    internal static VillagerFollows Follows = new(new GameVillagers())
    {
        FollowEnded = EndFollowHold, Wake = WakeForFollow, GettingUp = GettingUpForFollow, StayEnded = EndStayHold,
    };

    private static readonly Dictionary<EntityId, (uint Npc, VillagerState State)> Watched = [];
    private static readonly Dictionary<EntityId, (uint Npc, VillagerState State)> All = [];
    private static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();
    private static long _nextPoll, _nextAll;

    /// <summary>True when kiln.creatures can send the game's NpcCommandEvent on this build.</summary>
    public static bool Available
    {
        get
        {
            var t = CreaturesNative.T;
            return t != null && t->Header.Size >= (uint)sizeof(CreaturesNative.Table);
        }
    }

    /// <summary>The roster id of a template: FNV-1a-32 of its GUID bytes.</summary>
    public static uint NpcIdOf(Guid template)
    {
        Span<byte> b = stackalloc byte[16];
        template.TryWriteBytes(b);
        var h = 0x811c9dc5u;
        foreach (var x in b) h = (h ^ x) * 0x01000193u;
        return h;
    }

    /// <summary>The villager behind an entity; null when it is not one (no DynamicActiveNpcState). Tick thread.</summary>
    public static Villager? Of(EntityId entity)
    {
        if (entity.IsNone || !World.Has(entity, "DynamicActiveNpcState")) return null;
        var info = Spawn.Inspect(entity);
        return info?.Template is { } g ? new Villager(entity, NpcIdOf(g)) : null;
    }

    /// <summary>The world's villager of a template (the game keeps one per NpcId); null when it has none. Tick thread.</summary>
    public static Villager? Find(Guid template)
    {
        foreach (var e in Spawn.Find(template)) return new Villager(e, NpcIdOf(template));
        return null;
    }

    /// <summary>Every villager in the world. One pass over the entity map. Tick thread.</summary>
    public static IReadOnlyList<Villager> List()
    {
        var r = new List<Villager>();
        foreach (var e in World.Find("DynamicActiveNpcState"))
            if (Of(e) is { } v) r.Add(v);
        return r;
    }

    /// <summary>Posts <see cref="VillagerStateEvent"/> about four times a second for this villager. Tick thread.</summary>
    public static void Watch(EntityId entity)
    {
        if (Of(entity) is { } v) Watched[entity] = (v.NpcId, v.State);
    }

    internal static void Send(byte type, uint npcId, WorldPosition at, float yawDegrees)
    {
        var t = CreaturesNative.Require("Villagers");
        if (t->Header.Size < (uint)sizeof(CreaturesNative.Table)) throw CreaturesCaps.Older("kiln.creatures has no NPC commands");
        var half = yawDegrees * MathF.PI / 360f;
        var c = new CreaturesNative.NpcCommand
        {
            Size = (uint)sizeof(CreaturesNative.NpcCommand), Type = type, NpcId = npcId, X = at.X, Y = at.Y, Z = at.Z,
            Ry = MathF.Sin(half), Rw = MathF.Cos(half),
        };
        Walks.WithdrawStop(npcId); // the owned queue emits after this legacy command
        Holds.Sent(npcId);         // since 1.0: his worker takes it, so his brain waits (VillagerHolds.Brain.cs)
        Creatures.Check(t->SendNpcCommand(&c), $"npc 0x{npcId:x8}: command {type}");
    }

    internal static bool IsFollowing(EntityId e) => Follows.IsFollowing(e);

    internal static void StartFollow(Villager v, EntityId target, double distance, double catchUp, double? start = null, bool reAim = true,
        long noPathMs = VillagerFollows.NoPathCatchUpMs, bool keepHome = true)
    {
        using var walk = Walks.Manual(v.Entity, "Follow");
        Holds.End(v.Entity);  // a Follow is a new manual command: a HoldAt ends
        Follows.Follow(v, target, distance, catchUp, ModContext.CurrentMod, start, reAim, noPathMs);  // the mod's unload ends it (VillagerFollows)
        HoldForFollow(v, keepHome);  // kiln.routines' hold: it stands at its decisions and stays awake (VillagerHolds.cs)
        Watched[v.Entity] = (v.NpcId, v.State);
    }

    internal static void StopFollow(EntityId e) => Follows.Stop(e);

    private static void Check(EntityId e, (uint Npc, VillagerState State) was, Dictionary<EntityId, (uint Npc, VillagerState State)> into)
    {
        var state = World.TryRead<byte>(e, "DynamicActiveNpcState", out var s) ? (VillagerState)s : VillagerState.Invalid;
        if (state == VillagerState.Invalid)
        {
            into.Remove(e);
            return;
        }
        if (state == was.State) return;
        into[e] = (was.Npc, state);
        if (Events.HasSubscribers<VillagerStateEvent>()) Events.Post(new VillagerStateEvent(e, was.Npc, was.State, state));
    }

    // Called from the creature pump (tick thread, Pre).
    internal static void Pump()
    {
        var now = Clock.ElapsedMilliseconds;
        RangeLayers.Pump();  // an older world's SetRanges layers come off (VillagerRanges.cs)
        Walks.Pump();        // since 0.2.0-dev.33.3: WalkTo leases, before the Follow and HoldAt steering they suspend
        Follows.Pump();
        Holds.Pump();
        if (now >= _nextPoll && Watched.Count > 0)
        {
            _nextPoll = now + PollMs;
            foreach (var (e, w) in Watched.ToList()) Check(e, w, Watched);
        }
        if (now >= _nextAll && Events.HasSubscribers<VillagerStateEvent>())
        {
            _nextAll = now + AllPollMs;
            foreach (var e in World.Find("DynamicActiveNpcState"))
            {
                if (Watched.ContainsKey(e)) continue;
                if (All.TryGetValue(e, out var w)) Check(e, w, All);
                else if (Of(e) is { } v) All[e] = (v.NpcId, v.State);
            }
        }
    }

}

/// <summary>How a villager follows (<see cref="Villager.FollowWith"/>). The defaults are <see cref="Villager.Follow"/>'s.
/// Since mod API 0.2.33.</summary>
public sealed record VillagerFollowOptions
{
    /// <summary>Follow's defaults: 4 m, a catch-up beyond 40 m, setting off beyond 6 m, aimed again while he walks, a
    /// catch-up after 6 s without a path.</summary>
    public static readonly VillagerFollowOptions Default = new();

    /// <summary>How close he keeps (metres, 0 or more, tested 1 m or more; default 4): he walks after the target until he is this near.</summary>
    public double Distance { get; init; } = 4;

    /// <summary>Beyond this he is teleported next to the target with the engine's teleport (metres; 0 or less: never;
    /// default 40).</summary>
    public double CatchUp { get; init; } = 40;

    /// <summary>He sets off once the target is farther than this (metres, at least <see cref="Distance"/>); null: Follow's,
    /// <see cref="Distance"/> + 2 m. Nearer, he starts sooner after a target that walks off: with the default 4 m, 4.5
    /// sets him off 1.5 m sooner, about a second at a walk.</summary>
    public double? StartDistance { get; init; }

    /// <summary>While he walks, his GoTo is aimed again at where the target is now (default true; since 0.2.0-dev.32, Follow
    /// too): when the target has gone on 2 m from his last aim, or he reaches his aim while the target, half a metre or
    /// more from it, is still farther than <see cref="Distance"/>, at most every half second, so he does not stop at an
    /// old point and wait (a target that stands gets no new walk). Each one is
    /// the game's GoTo and a new path for him. False: the follow of before 0.2.0-dev.32 (a GoTo once a second while the
    /// target is farther than <see cref="StartDistance"/>).</summary>
    public bool ReAim { get; init; } = true;

    /// <summary>Since 0.2.0-dev.32.3 (Living Legends #50): when he has made no headway (less than
    /// 1 m) for this long while the target is farther than <see cref="StartDistance"/>, the game has no path for him to it
    /// (the target stands on a bridge, a ladder or a platform his walk cannot reach), and he is teleported next to it as
    /// beyond <see cref="CatchUp"/>, whatever the distance. Meanwhile he stands where his walk ended. The time runs while
    /// he could walk (not while a player talks to him) and the target is on the ground. Default 6 s
    /// (<see cref="Villager.Follow"/>'s too); zero or less: never, he waits where he is.</summary>
    public TimeSpan NoPathCatchUp { get; init; } = TimeSpan.FromMilliseconds(VillagerFollows.NoPathCatchUpMs);

    /// <summary>Since 0.2.0-dev.32.3 (Living Legends #51): keeps his home while he follows (default true,
    /// <see cref="Villager.Follow"/>'s too). The game makes a villager who stands more than 150 m from his home inside a
    /// player base live there (his position becomes his home, at every update, whether he walked in or a catch-up put him
    /// there); only a villager Kiln took that far meets it, and his bed is lost once the Follow ends. With true,
    /// kiln.routines puts the home back in the same update, and for a moment after the Follow so the game's way home can
    /// still take him home. A home your mod sets (<see cref="Villager.SetHome"/>) is the one kept from then on. False: the
    /// game may re-home him (a mod that moves villagers to a new base by walking them there). Without
    /// <c>routines.keep_home</c> on this game build the home is not kept either way.</summary>
    public bool KeepHome { get; init; } = true;
}
