// SPDX-License-Identifier: MIT
// Villager holds (since 0.2.0-dev.31.33, mod API 0.2.30; Living Legends' "wait here" and "Follow over routines"):
//  - Villager.HoldAt(spot, hold): the game's GoTo, then Kiln keeps the villager at the spot for a while. Kiln sends the
//    GoTo again when the villager is off the spot and not walking (a socializing call, a dialogue, the game's arrival
//    short of the point), and never moves its home: no Reset, no Teleport. A spot beyond the game's leash gets the
//    leash widened for that villager while the hold lasts (as Follow and Stay do; an owner of its own).
//  - While Kiln holds a villager (such a hold, or a Follow), kiln.routines' hold (kiln_routines.h, Holds) makes it stand
//    at each of its decisions instead of the game's choice (no roam home, no seat, no bed) and keeps it awake.
//  - A Follow's first pump sends a GoTo toward the target when the villager is asleep, on its way to bed, sitting or at
//    work: the game's GoTo takes it out of that state (ProcessCommands takes a GoTo in every state but Start), and the
//    hold keeps it from going back. Since 0.2.0-dev.32.3 (Living Legends #48) a sleeper is the exception when kiln.routines
//    takes KILN_ROUTINES_HOLD_GET_UP: a GoTo leaves him standing on his bed, so his Follow's hold asks kiln.routines to
//    finish his Sleep (the game's FinishTask puts him beside the bed) and the Follow waits until he is up.
//  - Since 0.2.0-dev.31.33 (villager combat): a fight is a hold too, one that skips the villager's worker altogether
//    (kiln.routines' KILN_ROUTINES_HOLD_SKIP_WORKER) while his enemy brain moves him. The villager's one hold carries the
//    flag while a fight holds him, and is held again without it when only a Follow or a spot is left.
//  - Since 0.2.0-dev.32 (Living Legends #44): the game's own unstuck step teleports a villager whose walk makes no
//    headway (in place, then home, then to his bed), whatever holds him, and a spot his walk cannot reach makes every
//    resent GoTo such a walk. Kiln sees a teleport of a held villager (his TeleportCount changed, or a jump) that took him
//    off his spot (since fix-hold-walk also the second of the step's small ones in a row: a spot near his home), posts
//    VillagerHoldMovedEvent, and takes him back to the spot with the engine's teleport unless a handler said no.
//  - Since 1.0: a mod's own brain that drives a villager without a combat body (NpcBlock.Behaviour) is a hold as well, one that
//    rests his worker (KILN_ROUTINES_HOLD_REST_WORKER) and gives way to every other: VillagerHolds.Brain.cs.
// Evidence: docs/re/creatures.md §18 (the worker, the interrupt pass, the way home, the unstuck step). Docs:
// docs/kiln/services/npcs.md.
using System.Runtime.InteropServices;

namespace Kiln;

public sealed partial class Villager
{
    /// <summary>Walks to <paramref name="spot"/> (the game's GoTo) and keeps it there for <paramref name="hold"/>, counted
    /// from this call (<see cref="Timeout.InfiniteTimeSpan"/>: until <see cref="Release"/>). Its home stays where it was: Kiln
    /// never resets or teleports it. While it is held it takes none of the game's own choices at its decisions (no roaming
    /// around home, no seat, no workbench, no bed): it stands, and it stays awake, also at night. When it is more than
    /// <see cref="Villagers.HoldRadius"/> from the spot and not walking (a neighbour called it over, a player talked to it,
    /// the game's walk ended short), Kiln sends the GoTo again, at most every few seconds. Since mod API 0.2.30.
    /// <para>A spot far from home: the game teleports a villager home once it is farther from home than its larger radius
    /// + 1 m (51 m for the vanilla villagers), so for a spot out there Kiln widens that leash for this villager alone while
    /// the hold lasts, as <see cref="Follow"/> and <see cref="Stay"/> do (its bed radius, in Kiln's own layer on its
    /// private template copy, never saved; <see cref="Ranges"/> shows it). When the hold ends there, the game takes it
    /// home, with its home and bed as they were.</para>
    /// <para>Ends with the time, <see cref="Release"/>, <see cref="GoTo(WorldPosition)"/>, <see cref="Teleport"/>,
    /// <see cref="Stay"/>, <see cref="Follow"/>, the villager's despawn, the world's stop or the calling mod's unload; then
    /// its normal behaviour goes on where it stands (send it back yourself if you want).</para>
    /// <para>The game's own rules stay: it arrives within about 2 to 3 m of the point (its walk's arrival radius), on the
    /// nearest place its path grid can reach (a point inside a building's wall or on another floor can end on the floor
    /// above or below); water, a player's building cursor, a player's dialogue and a neighbour's chat still interrupt it.
    /// GoTo is ignored in state <see cref="VillagerState.Start"/> (no player near): Kiln keeps sending it until the
    /// villager takes it.</para>
    /// <para>The game's unstuck step (since 0.2.0-dev.32, mod API 0.2.33): a villager whose walk makes no headway for about
    /// a second (a spot his walk cannot reach, behind a wall, in a cellar) is teleported by the game, in place, then home,
    /// then to his bed. When a teleport takes a held villager off the spot, or two of the step's teleports in a row leave
    /// him off it (a spot near his home, where "home" moves him only a few metres), Kiln posts
    /// <see cref="VillagerHoldMovedEvent"/> and then takes him back to the spot with the engine's teleport (at most once
    /// every 10 s), unless a handler set <see cref="VillagerHoldMovedEvent.Return"/> to false; the hold goes on either
    /// way. Where that teleport lands (the game's ground search) counts as the spot from then on.</para>
    /// <para>Since 0.2.0-dev.32.2: three consecutive walks that end where he stands, still off the spot, post
    /// <see cref="VillagerHoldUnreachableEvent"/> once. The hold stays and retries continue: the holding mod may release
    /// him, give him another spot or do nothing. Renewing at the same spot does not repeat the event; reaching the spot
    /// or changing it arms it again. The reason comes from one ground ray after the failed walks, not a path query.</para>
    /// <para>Server side (a dedicated server, or a game that hosts its world). A joined player's game, with or without
    /// Kiln, sees the villager as the server moves it.</para></summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="hold"/> is zero or negative (other than
    /// <see cref="Timeout.InfiniteTimeSpan"/>); the spot is not finite.</exception>
    /// <exception cref="KilnUnavailableException"><c>villagers.hold</c> is off: kiln.routines is missing or older, or its
    /// <c>routines.decisions</c> is off on this game build.</exception>
    /// <remarks>A name of its own, not a GoTo overload: a method group of mod API 0.2.0-dev.26 takes no new overload.</remarks>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(Villagers.HoldCapability)]
    public void HoldAt(WorldPosition spot, TimeSpan hold) => Villagers.Holds.Start(this, spot, hold);

    /// <summary><see cref="HoldAt"/> with options (since 0.2.0-dev.32.3, Living Legends #51):
    /// <see cref="VillagerHoldOptions.KeepHome"/> (default true, <see cref="HoldAt"/>'s too) keeps the game from moving his
    /// home while he is held far from it; false lets the game re-home him (it makes a villager more than 150 m from his
    /// home who stands inside a player base live there). Ends as <see cref="HoldAt"/> does. A name of its own:
    /// <see cref="HoldAt"/> takes no new overload.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">As <see cref="HoldAt"/>.</exception>
    /// <exception cref="KilnUnavailableException">As <see cref="HoldAt"/>.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(Villagers.HoldCapability)]
    public void HoldAtWith(WorldPosition spot, TimeSpan hold, VillagerHoldOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Villagers.Holds.Start(this, spot, hold, options.KeepHome);
    }

    /// <summary>Kiln holds it now: a <see cref="HoldAt"/> or a <see cref="Follow"/> runs.
    /// Since mod API 0.2.30.</summary>
    public bool IsHeld => Villagers.Holds.IsHeld(Entity) || IsFollowing;

    /// <summary>Ends a <see cref="HoldAt"/>'s hold, a <see cref="Follow"/> and a <see cref="Stay"/>: the game (or the
    /// villager's routine, unless it is suspended) decides for it again from the next step, where it stands. Nothing
    /// happens when Kiln does not hold it. Since mod API 0.2.30.</summary>
    [TickThreadOnly]
    public void Release()
    {
        using var walk = Villagers.Walks.Manual(Entity, "Release");
        Villagers.StopFollow(Entity);
        Villagers.Holds.End(Entity);
    }
}

public static partial class Villagers
{
    /// <summary>The capability of <see cref="Villager.HoldAt"/>: kiln.routines holds villagers on
    /// this build (it needs <c>routines.decisions</c>). Since mod API 0.2.30.</summary>
    public const string HoldCapability = "villagers.hold";

    /// <summary>How far from its spot a held villager may stand before Kiln sends it back (metres): more than the game's
    /// walk falls short of a point. Since mod API 0.2.30.</summary>
    public const double HoldRadius = 4;

    /// <summary>Kiln can hold villagers here (<see cref="HoldCapability"/>): a server world runs with kiln.routines'
    /// holds. Tick thread. Since mod API 0.2.30.</summary>
    public static bool CanHold => HoldsNative.Report();

    internal static readonly VillagerHolds Holds = new() { HooksWorldStop = true };

    // A Follow is a hold too (Villagers.cs: StartFollow, StopFollow, the pump's ends)
    internal static void HoldForFollow(Villager v, bool keepHome = true) => Holds.Retain(v.Entity, v.NpcId, VillagerHolds.ForFollow, keepHome);
    internal static void EndFollowHold(EntityId e) => Holds.Drop(e, VillagerHolds.ForFollow);
    // Since 0.2.0-dev.32.3 (Living Legends #51): a Stay keeps the home with a passive hold (it decides nothing)
    internal static void HoldForStay(Villager v) => Holds.Retain(v.Entity, v.NpcId, VillagerHolds.ForStay, true);
    internal static void EndStayHold(EntityId e) => Holds.Drop(e, VillagerHolds.ForStay);

    // Since 0.2.0-dev.32.3 (Living Legends #48): asleep (or in the FinishTask that gets him up), a follower whose hold gets
    // him up the game's way waits: a GoTo now would leave him standing on the bed
    internal static bool GettingUpForFollow(Villager v) =>
        Holds.GetsUp(v.Entity) && v.State is VillagerState.Sleep or VillagerState.FinishTask;

    // A Follow's first look at its villager (the follow pump, once per Follow): asleep, on its way to bed, sitting or at
    // work, it gets a GoTo toward the target at once, whatever the distance. True when one was sent.
    internal static bool WakeForFollow(Villager v, WorldPosition target, bool first)
    {
        var s = v.State;
        if (!VillagerHolds.WantsWaking(s, first)) return false;
        Send(1, v.NpcId, target, 0);
        return true;
    }
}

/// <summary>The holds of the running world (tick thread): GoTo's spots and the native hold of each held villager (a spot,
/// a Follow, or both). Seams for the tests.</summary>
internal sealed partial class VillagerHolds
{
    public const int ForSpot = 1, ForFollow = 2;
    /// <summary>Since 0.2.0-dev.32.3: a Stay (VillagerFollows): only a passive hold that keeps his home.</summary>
    public const int ForStay = 8;
    /// <summary>Since 0.2.0-dev.31.33: villager combat's fight (VillagerFights): the hold skips his worker.</summary>
    public const int ForFight = 4;
    /// <summary>Since 0.2.0-dev.33.3: a Villager.WalkTo (VillagerWalks): his home kept, no roam of the game's.</summary>
    public const int ForWalk = 16;
    /// <summary>Since 1.0: a mod's own brain drives him (VillagerHolds.Brain.cs). Every other reason goes before it.</summary>
    public const int ForBrain = 32;
    /// <summary>kiln.routines' KILN_ROUTINES_HOLD_SKIP_WORKER.</summary>
    public const uint SkipWorker = 1;
    /// <summary>Since 0.2.0-dev.32.3 (Living Legends #48): kiln.routines' KILN_ROUTINES_HOLD_GET_UP. A Follow's hold asks
    /// for it when kiln.routines takes it: a sleeper gets up the game's own way (FinishTask, which puts him beside his
    /// bed), and the Follow sends him nothing meanwhile (<see cref="GetsUp"/>).</summary>
    public const uint GetUp = 2;
    /// <summary>Since 0.2.0-dev.32.3 (Living Legends #50): kiln.routines' KILN_ROUTINES_HOLD_NO_ROAM. A Follow's hold asks
    /// for it when kiln.routines takes it: the game's own roam (a random walk around his home, after a player's talk, a
    /// seat, or a GoTo whose point it has no path to) becomes the game's Idle; he stands where his walk ended.</summary>
    public const uint NoRoam = 4;
    /// <summary>Since 0.2.0-dev.32.3 (Living Legends #51): kiln.routines' KILN_ROUTINES_HOLD_KEEP_HOME. The game's base
    /// adoption (more than 150 m from home inside a player base, his position becomes his home, at every update) never
    /// moves the home of a villager Kiln holds with it: kiln.routines puts it back in the same update. Asked by a
    /// Follow's, a HoldAt's and a Stay's hold unless the mod said no (KeepHome options).</summary>
    public const uint KeepHome = 8;
    /// <summary>Since 0.2.0-dev.32.3: kiln.routines' KILN_ROUTINES_HOLD_PASSIVE (with KeepHome only): the hold decides
    /// nothing, the game and his routine do. A Stay's hold.</summary>
    public const uint Passive = 16;
    /// <summary>Since 1.0: kiln.routines' KILN_ROUTINES_HOLD_REST_WORKER: his worker rests while he stands in Idle and neither a
    /// command nor a talk asks for it. A brain's hold alone.</summary>
    public const uint RestWorker = 32;
    public const long PumpMs = 1000, ResendMs = 4000;
    public static readonly TimeSpan MaxHold = TimeSpan.FromDays(1);
    /// <summary>Since 0.2.0-dev.32 (Living Legends #44): a teleport that moves a held villager less than this (the unstuck
    /// step's first teleport, where he stands) is no move by itself; see <see cref="StuckTeleports"/>.</summary>
    public const double MovedMetres = Villagers.HoldRadius;
    /// <summary>Since 0.2.0-dev.32 (fix-hold-walk): this many of the game's teleports off the spot since he last stood on it,
    /// each less than <see cref="MovedMetres"/>, are a move too. The unstuck step acts only on a walk that makes no headway,
    /// and its steps (in place, home, his bed) go back to the start only when a walk arrives: a spot near his home makes
    /// its "home" a few metres or centimetres, so none moved him 4 m and he would stand at home for the whole hold, every
    /// resent GoTo feeding the steps. One alone stays no move: a walk held up a moment goes on and arrives. (A spot with
    /// no path node near it, in the air or in rock, is another thing: the game's walk ends at once where he stands, no
    /// teleport; since 0.2.0-dev.32.2 that is observed by the failed-walk attempts below.)</summary>
    public const int StuckTeleports = 2;
    /// <summary>Without his TeleportCount: more than this between two looks at most <see cref="JumpMs"/> apart is a
    /// teleport (a villager walks a few metres a second, also with a speed factor).</summary>
    public const double JumpMetres = 12;
    public const long JumpMs = 2500;
    /// <summary>Kiln takes him back at most once in this time; a move in between waits for it (the hold's GoTo meanwhile).</summary>
    public const long ReturnMs = 10_000;
    /// <summary>Within this of his home, the move was home (<see cref="VillagerHoldMove.Home"/>).</summary>
    public const double HomeMetres = 4;
    // Since 0.2.0-dev.32.2: a walk can end at once at the nearest path node, off the spot, with no unstuck teleport.
    // Use the villager's own walks as evidence, then a single ground ray for the reason: no path query or helper spawn.
    public const int UnreachableAttempts = 3;
    public const long StallMs = ResendMs;
    public const double StoodMetres = 1, HeadroomMetres = 2, InsideMetres = 0.5;

    // HoldAt's own leash layer (since review 0.2.0-dev.31.33): an owner of its own on the villager's private ActiveNpcState
    // copy, apart from Follow's and Stay's ("kiln.villagers:leash"), so neither one's NarrowAll drops the other's.
    private static readonly GameVillagers Leash = new("kiln.villagers:hold");

    // ---- seams (the defaults are the game) ----
    internal Func<WorldPosition, double, VoxelRayResult> GroundBelow = static (from, down) => Queries.GroundBelow(from, down);
    internal Func<long> Clock = static () => Environment.TickCount64;
    internal Func<long> Session = static () => Lifecycle.ServerSession;
    internal Func<EntityId, WorldPosition?> PositionOf = static e => World.TryGetPosition(e, out var p) ? p : null;
    internal Func<EntityId, VillagerState> StateOf = static e => World.TryRead<byte>(e, "DynamicActiveNpcState", out var s) ? (VillagerState)s : VillagerState.Invalid;
    internal Action<uint, WorldPosition> SendGoTo = static (npc, at) => Villagers.Send(1, npc, at, 0);
    /// <summary>kiln.routines' hold and release; false when the hold did not take (no service, an older one, off).</summary>
    internal Func<uint, bool> NativeHold = static npc => HoldsNative.Hold(npc);
    /// <summary>Since 0.2.0-dev.32.3: the hold flags kiln.routines takes (0: none, or an older one).</summary>
    internal Func<uint> NativeFlags = static () => HoldsNative.Flags();
    /// <summary>kiln.routines' hold with flags (since 0.2.0-dev.31.33); false when it did not take (an older one).</summary>
    internal Func<uint, uint, bool> NativeHoldWith = static (npc, flags) => HoldsNative.Hold(npc, flags);
    internal Action<uint> NativeRelease = static npc => HoldsNative.Release(npc);
    internal Func<bool> Available = static () => HoldsNative.Report();
    internal Func<ModContext?> CurrentMod = static () => ModContext.CurrentMod;
    /// <summary>The villager's home (ActiveNpcStateSaved.spawnPosition); null when unreadable or none.</summary>
    internal Func<Villager, WorldPosition?> HomeOf = static v => Leash.TryGetHome(v.Entity, out var h) ? h : null;
    /// <summary>The game's leash as the villager reads it now: max(target radius, bed radius) + 1 m; NaN unknown.</summary>
    internal Func<Villager, double> LeashOf = static v => Leash.LeashOf(v);
    /// <summary>HoldAt's layer on the villager's private copy: bedRadius = the value. False when refused.</summary>
    internal Func<Villager, double, bool> Widen = static (v, r) => Leash.Widen(v, r);
    internal Func<Villager, bool> Narrow = static v => Leash.Narrow(v);
    /// <summary>Drops HoldAt's layer from every villager (an older world's, or one a Narrow could not drop).</summary>
    internal Action NarrowAll = static () => { Leash.NarrowAll(); BrainLeash.NarrowAll(); };
    internal Action<string> Warn = static text => Backend.Current.Log(0, LogLevel.Warn, "Kiln.Creatures: " + text);
    /// <summary>Since 0.2.0-dev.32: his TeleportCount's counter (the engine's teleport program counts each teleport, the
    /// game's own and Kiln's); null when unreadable.</summary>
    internal Func<EntityId, int?> TeleportsOf = static e => World.TryRead<byte>(e, "TeleportCount", out var c) ? c : null;
    /// <summary>Since 0.2.0-dev.32: the engine's teleport (kiln.world, fast travel's: the home stays) with its ground
    /// search; null when it cannot start here.</summary>
    internal Func<Villager, WorldPosition, Task<TeleportResult>?> MoveTo = static (v, at) =>
    {
        if (!Teleport.Available) return null;
        try { return Teleport.To(v.Entity, at, new TeleportOptions { FindGround = true }); }
        catch (Exception x) when (x is KilnUnavailableException or InvalidOperationException) { return null; }
    };
    /// <summary>Since 0.2.0-dev.32: posts an event to the mods, on the tick thread: a handler's choice is read back.</summary>
    internal Action<KilnEvent> Post = static e =>
    {
        if (Events.HasSubscribers(e.GetType())) Events.Post(e);
    };
    /// <summary>The game's instance ends every hold when the server world stops (Kiln's own subscription).</summary>
    internal bool HooksWorldStop;

    // a villager whose leash Kiln widens for a hold: to a spot, or to where his brain took him
    private abstract class Reached
    {
        public required Villager V;
        public double Radius;          // the layer: the bed radius it writes
        public bool Widened, NoWiden;  // the layer is on / the copy was refused (not asked again)
    }

    private sealed class Spot : Reached
    {
        public required WorldPosition At;
        public required long UntilMs;  // long.MaxValue: until released
        public long NextMs, ResendAtMs;
        public ModContext? Mod;
        // since 0.2.0-dev.32 (Living Legends #44): the game's teleports of a held villager
        public WorldPosition? Last;    // where he stood at the last look
        public long LastMs;
        public int? Teleports;         // his TeleportCount then
        public Task<TeleportResult>? Moving;  // Kiln's own teleport back, in flight
        public WorldPosition? Landing; // where that teleport landed, when the ground search put him off the spot
        public bool ReturnDue;         // a move Kiln takes him back from, waiting for ReturnMs
        public long NextReturnMs;
        public int Stuck;              // since fix-hold-walk: the game's small teleports off the spot since he stood on it
        // since 0.2.0-dev.32.2: one observed attempt, even across frequent same-spot renewals
        public WorldPosition? TryFrom;
        public long TryMs;
        public int Stalls;
        public bool Told;             // armed again only by arrival or a new spot
        public int TellTries;          // a budget-refused ground ray is tried at most three times
    }

    private sealed class Held
    {
        public uint NpcId;
        public int Reasons;
        public bool Native;
        public uint Flags;    // the native hold's flags
        public long Session;  // the server world it was made in
        public Spot? Spot;
        public Brain? Brain;  // since 1.0
        public bool KeepHome = true;  // since 0.2.0-dev.32.3: the latest Kiln command's KeepHome option
    }

    private readonly Dictionary<EntityId, Held> _held = [];
    private readonly HashSet<ModContext> _hooked = [];
    private bool _narrowAll, _warnedNoWiden;

    public bool IsHeld(EntityId e) => _held.TryGetValue(e, out var h) && (h.Reasons & ForSpot) != 0 && h.Session == Session();

    /// <summary>Tests: the villager's native hold is on.</summary>
    internal bool NativeOn(EntityId e) => _held.TryGetValue(e, out var h) && h.Native;

    /// <summary>His native hold skips his worker now (a fight holds him).</summary>
    internal bool SkipsWorker(EntityId e) => _held.TryGetValue(e, out var h) && h.Native && (h.Flags & SkipWorker) != 0;

    // the flags of the one hold: a fight skips his worker; a Follow gets a sleeper up the game's way and takes no roam of
    // the game's; a Follow and a HoldAt keep his home, and a Stay alone is a passive hold that only keeps it (since
    // 0.2.0-dev.32.3, when kiln.routines takes them: an older one, or a build without routines.keep_home, would refuse the
    // hold for a flag it does not take)
    private uint FlagsFor(Held h)
    {
        var reasons = h.Reasons;
        var takes = NativeFlags();
        // since 1.0: a brain's hold alone. Never without RestWorker: the plain hold left over would only stand him still
        if (reasons == ForBrain) return (takes & RestWorker) != 0 ? takes & (RestWorker | GetUp | NoRoam | KeepHome) : 0;
        var flags = ((reasons & ForFight) != 0 ? SkipWorker : 0) | ((reasons & ForFollow) != 0 ? takes & (GetUp | NoRoam) : 0) |
                    ((reasons & ForWalk) != 0 ? takes & NoRoam : 0);
        if ((reasons & ForWalk) != 0) return flags | (takes & KeepHome);  // leave the other command's option intact
        if ((reasons & (ForFollow | ForSpot)) != 0) return flags | (h.KeepHome ? takes & KeepHome : 0);
        if ((reasons & ForStay) != 0 && h.KeepHome && (takes & (KeepHome | Passive)) == (KeepHome | Passive))
            flags |= KeepHome | ((reasons & ForFight) == 0 ? Passive : 0);  // a fight still skips the worker; PASSIVE must stand alone
        return flags;
    }

    // a Stay's hold is only its home-keeping: without the flags no native hold (his routine and the game decide, as before)
    private static bool WantsNative(Held h, uint flags) => (h.Reasons & ~(ForStay | ForBrain)) != 0 || flags != 0;

    /// <summary>Since 0.2.0-dev.32.3: his native hold keeps his home (<see cref="KeepHome"/>).</summary>
    internal bool KeepsHome(EntityId e) => _held.TryGetValue(e, out var h) && h.Native && (h.Flags & KeepHome) != 0 && h.Session == Session();

    internal Func<EntityId, bool> Walking = static e => Villagers.Walks.IsWalking(e);

    internal bool CanPause(EntityId e, ModContext? owner) =>
        !_held.TryGetValue(e, out var h) || h.Session != Session() || h.Spot is not { } s ||
        (ReferenceEquals(s.Mod, owner) && s.Moving is not { IsCompleted: false });

    internal object? GenerationOf(EntityId e) =>
        _held.TryGetValue(e, out var h) && h.Session == Session() ? h.Spot : null;

    internal void AfterWalk(EntityId e)
    {
        if (!_held.TryGetValue(e, out var h) || h.Session != Session() || h.Spot is not { } s) return;
        if (Clock() >= s.UntilMs) { Drop(e, ForSpot); return; }
        ResetAttempts(s);
        s.Last = null;
        s.Stuck = 0;
        s.ReturnDue = false;
        s.NextMs = s.ResendAtMs = 0;
    }

    internal bool WalkReady(EntityId e) => _held.TryGetValue(e, out var h) && h.Session == Session() &&
        h.Native && (NativeFlags() & (NoRoam | KeepHome)) == (NoRoam | KeepHome) &&
        (h.Reasons & ForWalk) != 0 && (h.Flags & (NoRoam | KeepHome | SkipWorker | Passive)) == (NoRoam | KeepHome);

    private bool HoldNative(uint npc, ref uint flags)
    {
        if (flags == 0 ? NativeHold(npc) : NativeHoldWith(npc, flags)) return true;
        // The first native hold installs its links. If the optional adoption link just failed, the advertised flags
        // have lost only KEEP_HOME/PASSIVE: retry the active hold once without them, retaining get-up/no-roam/combat.
        // A passive Stay must never fall back to an active Idle hold, and no other failure is retried.
        var lost = flags & ~NativeFlags();
        if (lost == 0 || (lost & ~(KeepHome | Passive)) != 0 || (flags & Passive) != 0) return false;
        flags &= ~lost;
        return flags == 0 ? NativeHold(npc) : NativeHoldWith(npc, flags);
    }

    /// <summary>Since 0.2.0-dev.32.3: his native hold gets him up out of bed the game's way (<see cref="GetUp"/>).</summary>
    internal bool GetsUp(EntityId e) => _held.TryGetValue(e, out var h) && h.Native && (h.Flags & GetUp) != 0 && h.Session == Session();

    /// <summary>Tests: the bed radius HoldAt's layer writes for the villager now; null without one.</summary>
    internal double? Widened(EntityId e) => _held.TryGetValue(e, out var h) && h.Spot is { Widened: true } s ? s.Radius : null;

    internal int Count => _held.Count;

    public void Start(Villager v, WorldPosition target, TimeSpan hold, bool keepHome = true)
    {
        Game.AssertTickThread();
        if (hold != Timeout.InfiniteTimeSpan && hold <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(hold), hold, "a hold must be greater than zero or Timeout.InfiniteTimeSpan");
        if (!double.IsFinite(target.X) || !double.IsFinite(target.Y) || !double.IsFinite(target.Z))
            throw new ArgumentOutOfRangeException(nameof(target), target, "the target is not a finite position");
        if (!Available()) throw ServiceCaps.Unavailable(Villagers.HoldCapability, "kiln.routines cannot hold villagers on this build");
        // the same spot again (Living Legends gives a worker his hold again at each new cycle of his station): where Kiln's
        // teleport back landed, its pace and one in flight carry over
        var again = _held.TryGetValue(v.Entity, out var was) && was.Session == Session() && was.Spot is { } w &&
                    w.At.DistanceTo(target) < 0.5 ? w : null;
        // a new manual command: a WalkTo (since 0.2.0-dev.33.3) and a Follow end (as GoTo ends them), an older hold's spot is replaced
        using var walk = Villagers.Walks.Manual(v.Entity, "HoldAt");
        Villagers.StopFollow(v.Entity);
        End(v.Entity);
        var now = Clock();
        var mod = CurrentMod();
        if (hold != Timeout.InfiniteTimeSpan && hold > MaxHold)
            SoftLimits.WarnOnce("VillagerHolds.Duration",
                () => $"Villager.HoldAt: hold duration {hold} exceeds the tested 1 day maximum; long holds stay active until released, interrupted, or the world stops",
                mod, scope: this, sink: Warn);
        var untilMs = hold == Timeout.InfiniteTimeSpan || hold.TotalMilliseconds >= long.MaxValue - now
            ? long.MaxValue
            : now + (long)hold.TotalMilliseconds;
        var at = PositionOf(v.Entity);
        var spot = new Spot
        {
            V = v, At = target, UntilMs = untilMs,
            NextMs = again?.NextMs ?? now + PumpMs, ResendAtMs = again?.ResendAtMs ?? now + ResendMs, Mod = mod,
            Last = again?.Last ?? at, LastMs = again?.LastMs ?? now,
            Teleports = again is null ? TeleportsOf(v.Entity) : again.Teleports,
            Landing = again?.Landing, NextReturnMs = again?.NextReturnMs ?? 0, Moving = again?.Moving,
            ReturnDue = again?.ReturnDue ?? false, Stuck = again?.Stuck ?? 0,
            TryFrom = again?.TryFrom, TryMs = again?.TryMs ?? 0,
            Stalls = again?.Stalls ?? 0, Told = again?.Told ?? false,
            TellTries = again?.TellTries ?? 0,
        };
        Retain(v.Entity, v.NpcId, ForSpot, keepHome);
        _held[v.Entity].Spot = spot;
        Hook(mod);
        Reach(spot);
        if (spot.Moving is null && !spot.ReturnDue &&
            !(spot.Landing is { } landing && at is { } current && On(current, landing)))
        {
            SendToSpot(_held[v.Entity], spot, at, now);
        }
    }

    // the mod's unload ends its holds
    private void Hook(ModContext? mod)
    {
        if (mod != null && _hooked.Add(mod)) mod.Retiring += () =>
        {
            if (HooksWorldStop) Villagers.Walks.RetireOrder(mod, server => Retire(mod, server));
            else Retire(mod, true);
        };
    }

    private int _stopHooked;

    // Kiln's own subscription (not the calling mod's): the world's stop ends every hold
    private void HookWorldStop()
    {
        if (!HooksWorldStop || Interlocked.Exchange(ref _stopHooked, 1) == 1) return;
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        try { Events.On<ServerStoppingEvent>(_ => Clear()); }
        catch (Exception x) when (x is InvalidOperationException or NotSupportedException) { _stopHooked = 0; }
        finally { ModContext.CurrentMod = outer; }
    }

    /// <summary>Ends the spot hold (a Follow's hold is the Follow's).</summary>
    public void End(EntityId e) => Drop(e, ForSpot);

    /// <summary>A mod's <c>Villager.SetRanges</c> or <c>ResetRanges</c> on this villager: HoldAt's layer goes back on top
    /// (the layer written last is the one the game reads), or is made now when the new ranges no longer reach the spot.</summary>
    public void RangesChanged(EntityId e)
    {
        if (_held.TryGetValue(e, out var h) && h.Session == Session())
        {
            if (h.Spot is { } s) Reach(s);
            if (h.Brain is { } b) b.NextMs = 0;  // at the next pump
        }
        Villagers.Walks.RangesChanged(e);
    }

    /// <summary>Adds a reason to the villager's one hold. <paramref name="keepHome"/> (since 0.2.0-dev.32.3): a Kiln
    /// command's KeepHome option (null keeps the last; a fight leaves it).</summary>
    public void Retain(EntityId e, uint npcId, int reason, bool? keepHome = null)
    {
        HookWorldStop();  // a Follow's hold too
        var session = Session();
        // an entry of an older server world names another entity now (or the same villager of a world loaded again):
        // kiln.routines forgot its hold with that world, so this one starts afresh
        if (_held.TryGetValue(e, out var h) && h.Session != session) Forget(e, h);
        if (!_held.TryGetValue(e, out h)) _held[e] = h = new Held { NpcId = npcId, Session = session };
        h.Reasons |= reason;
        if (keepHome is { } keep) h.KeepHome = keep;
        var want = FlagsFor(h);
        if (!WantsNative(h, want))
        {
            if (h.Native) NativeRelease(npcId);  // since 0.2.0-dev.32.3: a Stay that lets the game re-home him
            h.Native = false;
            h.Flags = 0;
            return;
        }
        if (!h.Native)
        {
            h.Native = HoldNative(npcId, ref want);
            if (h.Native) h.Flags = want;
        }
        else if (h.Flags != want && HoldNative(npcId, ref want))
        {
            h.Flags = want;  // the one hold, held again with the flags its reasons want
        }
    }

    internal void EndWalk(EntityId e)
    {
        if (Backend.Current.OnServerWorldThread) Drop(e, ForWalk);
        else if (_held.TryGetValue(e, out var h))
        {
            // An idle host has no world to write to. Native routines already dropped that world's holds.
            h.Reasons &= ~ForWalk;
            if (h.Reasons == 0) _held.Remove(e);
        }
    }

    public void Drop(EntityId e, int reason)
    {
        if (!_held.TryGetValue(e, out var h)) return;
        if (h.Session != Session())
        {
            Forget(e, h);
            return;
        }
        h.Reasons &= ~reason;
        if ((reason & ForSpot) != 0 && h.Spot is { } s)
        {
            h.Spot = null;
            if (s.Widened && !Narrow(s.V)) _narrowAll = true;  // dropped with all of HoldAt's at the next pump
        }
        if ((reason & ForBrain) != 0 && h.Brain is { } b)
        {
            h.Brain = null;
            if (b.Widened && !NarrowBrain(b.V)) _narrowAll = true;
        }
        if (h.Reasons != 0)
        {
            // a fight ended under a Follow or a spot: the hold goes on without skipping his worker
            var want = FlagsFor(h);
            if (!WantsNative(h, want))
            {
                if (h.Native) NativeRelease(h.NpcId);
                h.Native = false;
                h.Flags = 0;
                return;
            }
            if (h.Native && h.Flags != want && HoldNative(h.NpcId, ref want)) h.Flags = want;
            return;
        }
        _held.Remove(e);
        if (h.Native) NativeRelease(h.NpcId);
    }

    // An entry of an older server world: nothing is released (kiln.routines forgets its holds when the world stops), and
    // a layer it had goes with all of HoldAt's at the next pump (kiln.creatures keeps a copy for an entity of the same
    // template, so it would come back on the next world's villager with that id).
    private void Forget(EntityId e, Held h)
    {
        _held.Remove(e);
        if (Layered(h)) _narrowAll = true;
    }

    private static bool Layered(Held h) => h.Spot is { Widened: true } || h.Brain is { Widened: true };

    /// <summary>The world stops: every hold goes (kiln.routines forgets its own when the world stops), and HoldAt's
    /// layers with them.</summary>
    public void Clear()
    {
        var widened = _narrowAll || _held.Values.Any(Layered);
        _held.Clear();
        _narrowAll = false;
        if (widened) NarrowAll();
    }

    private void Retire(ModContext mod, bool server)
    {
        _hooked.Remove(mod);
        foreach (var (e, h) in _held.ToList())
        {
            var theirs = (h.Spot is { } s && s.Mod == mod ? ForSpot : 0) | (h.Brain is { } b && b.Mod == mod ? ForBrain : 0);
            if (theirs == 0) continue;
            if (server) Drop(e, theirs);
            else Forget(e, h);
        }
    }

    /// <summary>A Follow's villager wants a GoTo at once: asleep or on its way to bed (every look), or at the Follow's first
    /// look, busy with something of its own (seated, at work, socializing, eating, walking to a target).</summary>
    internal static bool WantsWaking(VillagerState s, bool first) => s switch
    {
        VillagerState.Sleep or VillagerState.FindBed => true,
        VillagerState.Sitting or VillagerState.Interacting or VillagerState.NpcSocializing or VillagerState.Eating
            or VillagerState.FindTarget or VillagerState.GoToTarget => first,
        _ => false,
    };

    // The game's way home teleports a villager home once it is farther from home than max(target radius, bed radius) +
    // 1 m. A spot beyond that (with VillagerFollows' trigger to spare) gets HoldAt's layer on the villager's private copy,
    // as Follow and Stay widen theirs; the layer goes back on top when a mod's SetRanges was written over it since.
    private void Reach(Spot s) => Reach(s, s.At, Widen, "HoldAt's spot is");

    private void Reach(Reached s, WorldPosition at, Func<Villager, double, bool> widen, string what)
    {
        if (s.NoWiden || HomeOf(s.V) is not { } home) return;  // no home: the game has nothing to pull it back to
        var leash = LeashOf(s.V);
        var need = home.DistanceTo(at) + Villagers.HoldRadius;  // it may stand HoldRadius off the spot
        var radius = Math.Ceiling((need + VillagerFollows.LeashMargin) / VillagerFollows.LeashStep) * VillagerFollows.LeashStep;
        if (s.Widened)
        {
            // the home is read at each pump: Villager.SetHome (since 0.2.0-dev.31.33) may have moved it farther away
            if (need > s.Radius - VillagerFollows.LeashTrigger) s.Radius = Math.Max(s.Radius, radius);
            else if (double.IsNaN(leash) || leash >= s.Radius + 1) return;  // this layer is the one it reads
        }
        else
        {
            if (!double.IsNaN(leash) && need <= leash - VillagerFollows.LeashTrigger) return;
            s.Radius = radius;
        }
        if (widen(s.V, s.Radius))
        {
            s.Widened = true;
            return;
        }
        s.NoWiden = true;  // asked once per hold: a refusal is the build's
        if (_warnedNoWiden) return;
        _warnedNoWiden = true;
        Warn($"villager {s.V.Entity}: {what} {home.DistanceTo(at):F0} m from its home, and the game's leash " +
             $"({leash:F0} m) cannot be widened on this build (kiln.creatures' private ActiveNpcState copy refused): the " +
             "game takes it home from there");
    }

    // The creature pump (tick thread, Pre).
    public void Pump()
    {
        if (_held.Count == 0 && !_narrowAll) return;
        var session = Session();
        if (_narrowAll || _held.Values.Any(h => h.Session != session)) DropLeftovers(session);
        var now = Clock();
        foreach (var (e, h) in _held.ToList())
        {
            if (!_held.TryGetValue(e, out var live) || !ReferenceEquals(h, live)) continue;
            if (h.Brain is { } brain) PumpBrain(e, h, brain, now);
            if (h.Spot is not { } s) continue;
            if (Walking(e))
            {
                if (now >= s.UntilMs)
                {
                    Drop(e, ForSpot);  // suspend steering only, never the deadline
                    if (s.Widened) Villagers.Walks.RangesChanged(e);
                }
                continue;
            }
            if (now < s.NextMs) continue;
            s.NextMs = now + PumpMs;
            if (PositionOf(e) is not { } at)
            {
                Drop(e, ForSpot);  // despawned, or the world is gone
                continue;
            }
            if (now >= s.UntilMs)
            {
                Drop(e, ForSpot);
                continue;
            }
            Reach(s);
            if (!Watch(e, h, s, at, now)) continue;  // a handler ended or replaced the hold, or Kiln's teleport is in flight
            if (On(at, s.At) || (s.Landing is { } l && On(at, l)))
            {
                s.ReturnDue = false;
                s.Stuck = 0;  // there: as the game's steps start again once a walk arrives
                ResetAttempts(s);
                s.TellTries = 0;  // only arrival (or a new spot) refills the per-notification ray budget
                s.Told = false;
                if (On(at, s.At)) s.Landing = null;
                continue;
            }
            if (s.ReturnDue && now >= s.NextReturnMs)
            {
                s.ReturnDue = false;
                if (MoveTo(s.V, s.At) is { } task)
                {
                    s.Moving = task;
                    s.NextReturnMs = now + ReturnMs;
                    continue;
                }
                // no engine teleport here: the hold's GoTo walks him back
            }
            // off the spot and not walking (the game's GoTo walks in Roam: one still on its way is left to it), at most
            // every ResendMs; one the game ignored in Start is taken once it leaves Start
            VillagerState? state = null;
            if (!CheckAttempt(e, h, s, at, now, ref state)) continue;  // a handler ended or replaced it
            if (now < s.ResendAtMs || (state ??= StateOf(e)) == VillagerState.Roam) continue;
            SendToSpot(h, s, at, now, state);
        }
    }

    private static bool CanObserveWalk(VillagerState state) => state is not (VillagerState.Invalid or VillagerState.Start
        or VillagerState.WaitingCloseToPlayer or VillagerState.AvoidBuildingCursor or VillagerState.AvoidWater or VillagerState.InsideWater);

    private static void ResetAttempts(Spot s)
    {
        s.TryFrom = null;
        s.Stalls = 0;
    }

    private void SendToSpot(Held h, Spot s, WorldPosition? at, long now, VillagerState? state = null)
    {
        if (!s.Told && s.TryFrom is null && at is { } from && !On(from, s.At) &&
            !(s.Landing is { } l && On(from, l)) && CanObserveWalk(state ?? StateOf(s.V.Entity)))
        {
            s.TryFrom = from;
            s.TryMs = now;
        }
        SendGoTo(h.NpcId, s.At);
        s.ResendAtMs = now + ResendMs;  // a renewal that sends its GoTo starts the resend pace again too
    }

    // Judge a walk only after StallMs: Roam is still walking, Idle/DecideTask is done. Observe interruptions at every
    // look while a window is open, even before it is due: one that ends before judgement still ate the GoTo.
    // State is read at most once at a look. Renewals keep an uninterrupted window.
    private bool CheckAttempt(EntityId e, Held h, Spot s, WorldPosition at, long now, ref VillagerState? state)
    {
        if (s.TryFrom is { } from)
        {
            state = StateOf(e);
            if (state is not (VillagerState.Roam or VillagerState.Idle or VillagerState.DecideTask))
                s.TryFrom = null;  // unjudged: an interruption ate the GoTo, however early it happened
            else if (now - s.TryMs >= StallMs && state != VillagerState.Roam)
            {
                s.Stalls = at.DistanceTo(from) < StoodMetres ? s.Stalls + 1 : 0;
                s.TryFrom = null;
            }
        }
        if (s.Told || s.Stalls < UnreachableAttempts) return true;
        var reason = UnreachableReason(s);
        if (reason is null) return true;  // a spent ray budget: the next look, not a ray on every step
        s.Told = true;  // before posting: a handler may renew the same spot
        Post(new VillagerHoldUnreachableEvent(s.V, s.At, at, reason.Value, s.Stalls, s.Mod?.Info));
        return _held.TryGetValue(e, out var still) && still == h && h.Spot == s && !Walking(e);
    }

    private VillagerHoldUnreachableReason? UnreachableReason(Spot s)
    {
        if (s.TellTries >= 3) return VillagerHoldUnreachableReason.NoPath;
        s.TellTries++;
        VoxelRayResult ray;
        try { ray = GroundBelow(s.At with { Y = s.At.Y + HeadroomMetres }, HeadroomMetres + Villagers.HoldRadius); }
        catch (Exception) { return VillagerHoldUnreachableReason.NoPath; }  // unavailable query/service: the stalls still count
        if (!ray.Ok)
        {
            if (ray.Reason is "BudgetExceeded" or "FrameBudget" && s.TellTries < 3) return null;
            return VillagerHoldUnreachableReason.NoPath;
        }
        if (ray.Hit is not { } hit) return VillagerHoldUnreachableReason.NoGround;
        return hit.Position.Y > s.At.Y + InsideMetres ? VillagerHoldUnreachableReason.InsideGround : VillagerHoldUnreachableReason.NoPath;
    }

    private static bool On(WorldPosition at, WorldPosition spot)
    {
        double dx = at.X - spot.X, dy = at.Y - spot.Y, dz = at.Z - spot.Z;
        return dx * dx + dy * dy + dz * dz <= Villagers.HoldRadius * Villagers.HoldRadius;
    }

    // Since 0.2.0-dev.32 (Living Legends #44): the game's teleports of a held villager. False when the pump has nothing
    // more to do for this hold now: a handler ended or replaced it, or Kiln's own teleport back is still in flight.
    private bool Watch(EntityId e, Held h, Spot s, WorldPosition at, long now)
    {
        if (s.Moving is { } moving)
        {
            ResetAttempts(s);  // Kiln's own teleport is not a failed walk either
            if (!moving.IsCompleted)
            {
                s.Last = at;
                s.LastMs = now;
                return false;
            }
            // Kiln's own teleport is no move of the game's; where its ground search put him counts as the spot
            s.Moving = null;
            s.Teleports = TeleportsOf(e);
            s.Last = at;
            s.LastMs = now;
            if (moving.IsCompletedSuccessfully && moving.Result is { Moved: true } r && !On(r.Position, s.At)) s.Landing = r.Position;
            return true;
        }
        var count = TeleportsOf(e);
        var last = s.Last;
        var jumped = last is { } p && count is null && s.Teleports is null && now - s.LastMs <= JumpMs && p.DistanceTo(at) > JumpMetres;
        // the teleports since the last look (TeleportCount.counter is a byte: it wraps)
        var teleports = count is { } c && s.Teleports is { } t ? (c - t) & 0xff : jumped ? 1 : 0;
        s.Teleports = count;
        s.Last = at;
        s.LastMs = now;
        if (teleports != 0) ResetAttempts(s);  // even the unstuck step's first, in-place teleport breaks a walk attempt
        // a teleport that left him on the spot (or where Kiln's landed him) is none of this
        if (teleports == 0 || last is not { } from || On(at, s.At) || (s.Landing is { } l && On(at, l))) return true;
        // one that barely moved him (the unstuck step's teleport where he stands, or to a home or bed a few metres off) is
        // none by itself: his walk to the spot made no headway, and the second such since he last stood on the spot is a
        // move (since fix-hold-walk: a spot near his home, where "home" moved him a few centimetres)
        if (from.DistanceTo(at) < MovedMetres && (s.Stuck += teleports) < StuckTeleports) return true;
        s.Stuck = 0;
        var home = HomeOf(s.V);
        var reason = home is { } hp && hp.DistanceTo(at) <= HomeMetres ? VillagerHoldMove.Home : VillagerHoldMove.Elsewhere;
        // a spot beyond a leash Kiln could not widen (NoWiden): the game's way home would take him straight back, so
        // a teleport back is off unless a handler asks for it
        var leash = LeashOf(s.V);
        var returns = !(s.NoWiden && home is { } hl && !double.IsNaN(leash) && hl.DistanceTo(s.At) + Villagers.HoldRadius > leash);
        var ev = new VillagerHoldMovedEvent(s.V, s.At, from, at, reason, s.Mod?.Info) { Return = returns };
        Post(ev);
        // the handler may have ended the hold (Release) or given a new one (HoldAt, Follow)
        if (!_held.TryGetValue(e, out var still) || still != h || h.Spot != s || Walking(e)) return false;
        s.Landing = null;
        s.ReturnDue = ev.Return;
        s.ResendAtMs = Math.Min(s.ResendAtMs, now);  // no return now (a handler's no, the 10 s, no teleport here): the GoTo at once
        return true;
    }

    // Entries of an older server world go (nothing released), then HoldAt's layers left on villagers: all of them at
    // once, and this world's holds widen again in this pump.
    private void DropLeftovers(long session)
    {
        foreach (var (e, h) in _held.Where(x => x.Value.Session != session).ToList()) Forget(e, h);
        if (!_narrowAll) return;
        _narrowAll = false;
        NarrowAll();
        foreach (var h in _held.Values)
            if (h.Spot is { Widened: true } s)
            {
                s.Widened = false;
                Reach(s);
            }
        foreach (var h in _held.Values)
            if (h.Brain is { Widened: true } b) b.Widened = false;  // since 1.0: his next look widens again
    }
}

/// <summary>How Kiln holds a villager at a spot (<see cref="Villager.HoldAtWith"/>). The defaults are
/// <see cref="Villager.HoldAt"/>'s. Since 0.2.0-dev.32.3.</summary>
public sealed record VillagerHoldOptions
{
    /// <summary><see cref="Villager.HoldAt"/>'s defaults.</summary>
    public static readonly VillagerHoldOptions Default = new();

    /// <summary>Keeps his home while he is held (default true; Living Legends #51). The game makes a villager who stands
    /// more than 150 m from his home inside a player base live there (his position becomes his home, at every update);
    /// only a villager Kiln took that far meets it, and his bed is lost once the hold ends. With true, kiln.routines puts
    /// the home back in the same update, and for a moment after the hold so the game's way home can still take him home.
    /// A home your mod sets (<see cref="Villager.SetHome"/>, <see cref="Villager.Teleport"/>) is the one kept from then
    /// on. False: the game may re-home him (a mod that moves villagers between bases this way). Without
    /// <c>routines.keep_home</c> on this game build the home is not kept either way.</summary>
    public bool KeepHome { get; init; } = true;
}

/// <summary>kiln.routines' hold members (kiln_routines.h, since 0.2.0-dev.31.33) and the row <c>villagers.hold</c>.</summary>
internal static unsafe class HoldsNative
{
    private const string Service = "kiln.routines";
    private const int Ok = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct V1
    {
        public ServiceHeader Header;
        public nint Assign, Remove, Resume, Inspect, RevokeOwner, SubscribeEvents, UnsubscribeEvents;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Table
    {
        public ServiceHeader Header;
        public nint Assign, Remove, Resume, Inspect, RevokeOwner, SubscribeEvents, UnsubscribeEvents, Restore, SetRevisionFloor, ClaimMod;
        public delegate* unmanaged[Cdecl]<ulong, uint, uint, int> Hold;
        public delegate* unmanaged[Cdecl]<ulong, uint, int> Release;
    }

    private static ulong _owner;

    private static Table* T
    {
        get
        {
            // asked by the members every kiln.routines has: a table without holds is an older one, not a missing one
            var t = (Table*)Services.Get<V1>(Service, 1);
            return t != null && t->Header.Size >= (uint)sizeof(Table) && t->Hold != null && t->Release != null ? t : null;
        }
    }

    private static ulong Owner => _owner != 0 ? _owner : _owner = Backend.Current.OwnerCreate("kiln.creatures.holds");

    public static bool Hold(uint npcId) => Hold(npcId, 0);

    /// <summary>A hold with kiln.routines' flags (since 0.2.0-dev.31.33): an older kiln.routines refuses a flag.</summary>
    public static bool Hold(uint npcId, uint flags)
    {
        var t = T;
        return t != null && npcId != 0 && t->Hold(Owner != 0 ? Owner : 1, npcId, flags) == Ok;
    }

    // since 0.2.0-dev.31.33: the member after release
    [StructLayout(LayoutKind.Sequential)]
    private struct Table34
    {
        public Table Base;
        public delegate* unmanaged[Cdecl]<uint> HoldFlags;
    }

    // since 1.0: the last member
    [StructLayout(LayoutKind.Sequential)]
    private struct TableRest
    {
        public Table34 Base;
        public nint SetPlace, SettleJob, TravelFlags;
        public delegate* unmanaged[Cdecl]<uint, int> WorkerRests;
    }

    /// <summary>Since 1.0: the villager worker of a villager held with KILN_ROUTINES_HOLD_REST_WORKER rested in the last step, and
    /// nothing kiln.routines took since wakes it. Good for this step only; tick thread.</summary>
    public static bool Rests(uint npcId)
    {
        var t = (TableRest*)T;
        return t != null && t->Base.Base.Header.Size >= (uint)sizeof(TableRest) && t->WorkerRests != null && npcId != 0 && t->WorkerRests(npcId) == Ok;
    }

    /// <summary>Since 1.0: a routine decides for him now (assigned, and not suspended). Tick thread.</summary>
    public static bool RoutineDecides(uint npcId)
    {
        var t = T;
        if (t == null || t->Inspect == 0 || npcId == 0) return false;
        var inspect = (delegate* unmanaged[Cdecl]<uint, byte*, nuint, nuint*, int>)t->Inspect;
        nuint length = 0;
        _ = inspect(npcId, null, 0, &length);  // none: not assigned
        if (length == 0) return false;
        var json = new byte[length];
        fixed (byte* p = json)
            if (inspect(npcId, p, length, &length) != Ok) return false;
        return json.AsSpan().IndexOf("\"assignment\":\"Assigned\""u8) >= 0;
    }

    /// <summary>The hold flags kiln.routines takes (0: none, or an older one).</summary>
    public static uint Flags()
    {
        var t = (Table34*)T;
        return t != null && t->Base.Header.Size >= (uint)sizeof(Table34) && t->HoldFlags != null ? t->HoldFlags() : 0;
    }

    public static void Release(uint npcId)
    {
        var t = T;
        if (t != null && npcId != 0) t->Release(Owner != 0 ? Owner : 1, npcId);
    }

    /// <summary>Reports <c>villagers.hold</c> as it is now and says whether it is on.</summary>
    public static bool Report()
    {
        const string Decisions = "routines.decisions";
        if (T == null)
        {
            ServiceCaps.Report(Villagers.HoldCapability, CapabilityState.Unavailable, CapabilityReason.ServiceMissing,
                "kiln.routines with villager holds (0.2.0-dev.31.33 or later) is not here");
            return false;
        }
        if (Capabilities.Is(Decisions))
        {
            ServiceCaps.Report(Villagers.HoldCapability, CapabilityState.Available);
            return true;
        }
        // routines.decisions' own reason when it has a row (the core's sigdb feature, kiln.routines' lowering), else ours
        var row = Capabilities.Get(Decisions);
        var (reason, text) = row.Reason != CapabilityReason.Unknown && row.ReasonText.Length > 0
            ? (row.Reason, $"needs {Decisions}: {row.ReasonText}")
            : (CapabilityReason.ServiceMissing, $"{Decisions} is off on this build: kiln.routines cannot choose for villagers");
        ServiceCaps.Report(Villagers.HoldCapability, CapabilityState.Unavailable, reason, text);
        return false;
    }
}
