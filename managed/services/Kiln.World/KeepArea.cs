// SPDX-License-Identifier: MIT
// World.KeepAreaLoaded (since 0.2.0-dev.32.14): the server keeps a far area loaded, its creatures alive and, for one
// player, relevant, for as long as the mod holds a lease. Wrapper for kiln.world.area
// (native/core/abi/services/kiln_world_area.h; docs/kiln/services/world.md "Keeping a far area"). The sites are Town
// Portals 2.0.4's (GreeneyeDS / Greeneye0, MIT).
using System.Runtime.CompilerServices;
using System.Reflection;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>What a kept area holds (<see cref="World.KeepAreaLoaded"/>). Each part is a sigdb feature of its own
/// (<c>world.keep_area.cells</c>, <c>.creatures</c>, <c>.relevance</c>): a lease gets the parts this game build has.</summary>
[Flags]
public enum KeepAreaParts
{
    /// <summary>Nothing.</summary>
    None = 0,
    /// <summary>The game's scene cells (256 m squares) that touch the circle are not unloaded. This keeps cells that are
    /// loaded; it loads none: the game loads the cells round its players and their second streaming point, so a far
    /// area is loaded only with <see cref="Relevance"/>, and kept after that.</summary>
    Cells = 1,
    /// <summary>Spawned creatures near the centre are not despawned: the game's despawn check sees one more player
    /// standing at the centre.</summary>
    Creatures = 2,
    /// <summary>Only with a player: the entities round the centre are sent to that player too (the game's second streaming
    /// point for the player, which it also loads the area round). Left to the game in a step where it set that point
    /// itself (a teleport) or already sends the player less than their full range (their game cannot keep up).</summary>
    Relevance = 4,
}

/// <summary>Why a kept area ended (<see cref="AreaLease.End"/>).</summary>
public enum AreaLeaseEnd
{
    /// <summary>It is held.</summary>
    Live = 0,
    /// <summary>Its mod released it (<see cref="AreaLease.Dispose"/>).</summary>
    Released = 1,
    /// <summary>Its time ran out (<see cref="AreaLease.Renew"/> keeps it longer).</summary>
    Expired = 2,
    /// <summary>Its mod unloaded.</summary>
    OwnerRetired = 3,
    /// <summary>The server world stopped.</summary>
    WorldStopped = 4,
    /// <summary>Its player slot had a player and then had none: the player left. The next player in that slot never gets
    /// the area.</summary>
    PlayerLeft = 5,
    /// <summary>It ended, and the server no longer knows why: it keeps the reason of the 64 leases that ended last, and
    /// this one was not read since it ended.</summary>
    Forgotten = 6,
}

/// <summary>The answer of <see cref="World.KeepAreaLoaded"/>. Not <see cref="Ok"/>: nothing is kept, and
/// <see cref="Reason"/> says why: <c>NoWorld</c> (no live server world), <c>TooMany</c> (the server holds
/// <see cref="World.KeepAreaMaxLeases"/> kept areas), <c>OwnerLimit</c> (this mod holds <see cref="World.KeepAreaMaxPerMod"/>),
/// <c>PlayerTaken</c> (another kept area holds that player's relevance), <c>PlayerSlot</c> (no such player slot on this
/// build), <c>NoParts</c> (no part works on this build, or each faulted).</summary>
/// <param name="Ok">True when the area is kept: <paramref name="Lease"/> holds it.</param>
/// <param name="Reason">Why nothing is kept; null when <see cref="Ok"/>.</param>
/// <param name="Lease">The lease; null when not <see cref="Ok"/>. Dispose it to release the area.</param>
public sealed record KeepAreaResult(bool Ok, string? Reason, AreaLease? Lease) : IKilnResult;

/// <summary>What kiln.world.area did since the server started (diagnostics: <see cref="World.KeepAreaStatus"/>).</summary>
/// <param name="Parts">The parts that work on this build and have not faulted.</param>
/// <param name="Hooked">The parts whose hook is in (a part is hooked when the first lease asks for it).</param>
/// <param name="Leases">Kept areas held now, by every mod.</param>
/// <param name="HotPoints">Second streaming points set for players (one per player and step).</param>
/// <param name="HotSkipped">Steps a lease's point was left to the game (it set the point itself, or sends that player less).</param>
/// <param name="CreaturePoints">Points added to the despawn check's player list.</param>
/// <param name="CreatureSkipped">Points that found no room in that list (16 places, players first).</param>
/// <param name="CellsKept">Scene cell unloads refused.</param>
/// <param name="Faults">Faults in the hooks (each turns its part off for the process).</param>
public readonly record struct KeepAreaStatus(KeepAreaParts Parts, KeepAreaParts Hooked, int Leases, ulong HotPoints,
    ulong HotSkipped, ulong CreaturePoints, ulong CreatureSkipped, ulong CellsKept, ulong Faults);

/// <summary>A kept area (<see cref="World.KeepAreaLoaded"/>): held by the mod that took it until it is disposed, its time
/// runs out (renew it), the mod unloads, the server world stops, or (with a player) that player leaves. Nothing is kept
/// for ever. The state is the server's: read it again rather than caching it.</summary>
public sealed unsafe class AreaLease : IDisposable
{
    private readonly ulong _owner;
    private AreaLeaseEnd _lastEnd;
    private int _released;

    internal AreaLease(ulong id, ulong owner, WorldPosition center, double radius, int? playerSlot)
    {
        Id = id;
        _owner = owner;
        Center = center;
        Radius = radius;
        PlayerSlot = playerSlot;
    }

    /// <summary>The server's id of the lease (this process only).</summary>
    public ulong Id { get; }
    /// <summary>The circle's centre, in metres.</summary>
    public WorldPosition Center { get; }
    /// <summary>The circle's radius, in metres.</summary>
    public double Radius { get; }
    /// <summary>The player slot (<c>Player.Slot</c>) whose relevance it holds; null without a player.</summary>
    public int? PlayerSlot { get; }

    /// <summary>A name for logs and UI: where and how far. Never null.</summary>
    public string DisplayName => PlayerSlot is { } slot
        ? $"kept area at {Center} ({Radius:0.#} m, player slot {slot})"
        : $"kept area at {Center} ({Radius:0.#} m)";

    /// <summary>The parts it gets now (a part whose hook faulted drops out); <see cref="KeepAreaParts.None"/> once ended. Any thread.</summary>
    [AnyThread]
    public KeepAreaParts Parts => Read(out var i) && i.End == 0 ? (KeepAreaParts)i.Parts : KeepAreaParts.None;

    /// <summary>Live, or why it ended. Any thread.</summary>
    [AnyThread]
    public AreaLeaseEnd End => Read(out var i) ? (AreaLeaseEnd)i.End
        : _lastEnd != AreaLeaseEnd.Live || AreaNative.T == null ? _lastEnd
        : Volatile.Read(ref _released) != 0 ? AreaLeaseEnd.Released : AreaLeaseEnd.Forgotten;

    /// <summary>True while it is held. Any thread.</summary>
    [AnyThread]
    public bool IsActive => End == AreaLeaseEnd.Live;

    /// <summary>How long until it expires; zero once ended. Any thread.</summary>
    [AnyThread]
    public TimeSpan Remaining => Read(out var i) && i.End == 0 ? TimeSpan.FromMilliseconds(i.MsLeft) : TimeSpan.Zero;

    /// <summary>Keeps it for <paramref name="duration"/> from now (default <see cref="World.KeepAreaDefaultDuration"/>). False
    /// when it already ended.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="duration"/> is not 1 second to
    /// <see cref="World.KeepAreaMaxDuration"/>.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [TickThreadOnly]
    public bool Renew(TimeSpan? duration = null)
    {
        const string api = "AreaLease.Renew";
        Services.RequireTickThread(api);
        var seconds = World.KeepAreaSeconds(duration, api);
        var t = AreaNative.T;
        if (t == null || Volatile.Read(ref _released) != 0) return false;
        return t->Renew(_owner, Id, seconds) switch
        {
            AreaNative.Ok => true,
            AreaNative.NotFound => false,
            AreaNative.WrongThread => throw new InvalidOperationException($"{api} must be called on the tick thread (use Scheduler.Post)"),
            var rc => throw new InvalidOperationException($"{api}: kiln.world.area failed ({rc})"),
        };
    }

    /// <summary>Releases the area. Any thread: off the tick thread the release happens at the next step. Twice is fine.</summary>
    [AnyThread]
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) != 0) return;
        if (Backend.Current.IsTickThread && SliceGuard.Depth == 0) AreaNative.Release(_owner, Id);
        else AreaNative.ReleaseLater(_owner, Id);
    }

    private bool Read(out AreaNative.Info info)
    {
        info = default;
        var t = AreaNative.T;
        if (t == null) return false;
        info.Size = (uint)sizeof(AreaNative.Info);
        fixed (AreaNative.Info* p = &info)
            if (t->GetInfo(Id, p) != AreaNative.Ok) return false;
        if (info.End != 0) _lastEnd = (AreaLeaseEnd)info.End;
        return true;
    }

    /// <summary><see cref="DisplayName"/>.</summary>
    public override string ToString() => DisplayName;
}

public static unsafe partial class World
{
    /// <summary>The capability row of <see cref="KeepAreaLoaded"/>: on when at least one part works on this build.</summary>
    public const string KeepAreaCapability = AreaNative.Capability;
    /// <summary>The smallest radius, in metres.</summary>
    public const double KeepAreaMinRadius = 1;
    /// <summary>The largest radius, in metres (one scene cell).</summary>
    public const double KeepAreaMaxRadius = 256;
    /// <summary>Kept areas on the server, every mod together.</summary>
    public const int KeepAreaMaxLeases = 32;
    /// <summary>Kept areas one mod may hold.</summary>
    public const int KeepAreaMaxPerMod = 8;
    /// <summary>How long a kept area lives without a duration (5 minutes).</summary>
    public static readonly TimeSpan KeepAreaDefaultDuration = TimeSpan.FromMinutes(5);
    /// <summary>The longest a kept area lives before it is renewed (30 minutes).</summary>
    public static readonly TimeSpan KeepAreaMaxDuration = TimeSpan.FromMinutes(30);

    /// <summary>True when <see cref="KeepAreaLoaded"/> works here: kiln.world.area is loaded and at least one part works on
    /// this game build (<see cref="KeepAreaParts"/> says which).</summary>
    [AnyThread]
    public static bool KeepAreaAvailable => Capabilities.Is(KeepAreaCapability);

    /// <summary>The parts a kept area gets on this build (and that have not faulted); <see cref="Kiln.KeepAreaParts.None"/>
    /// without kiln.world.area.</summary>
    [AnyThread]
    public static KeepAreaParts KeepAreaParts => AreaNative.T is var t && t != null ? (KeepAreaParts)t->Parts() : Kiln.KeepAreaParts.None;

    /// <summary>What kiln.world.area did since the server started; default without it.</summary>
    [AnyThread]
    public static KeepAreaStatus KeepAreaStatus
    {
        get
        {
            var t = AreaNative.T;
            if (t == null) return default;
            AreaNative.Status s = default;
            s.Size = (uint)sizeof(AreaNative.Status);
            if (t->GetStatus(&s) != AreaNative.Ok) return default;
            return new KeepAreaStatus((KeepAreaParts)s.Parts, (KeepAreaParts)s.Hooked, (int)s.Leases, s.HotPoints, s.HotSkipped,
                s.CreaturePoints, s.CreatureSkipped, s.CellsKept, s.Faults);
        }
    }

    /// <summary>Keeps the area within <paramref name="radius"/> metres of <paramref name="center"/> loaded, its spawned
    /// creatures alive and, with <paramref name="playerSlot"/>, relevant for that player (the game sends them the entities
    /// there), until the lease is disposed, <paramref name="duration"/> runs out (renew it), the mod unloads, the server
    /// world stops, or the player leaves. The lease gets the parts this build has (<see cref="AreaLease.Parts"/>): without
    /// a player, the cells and creatures that are loaded stay; a far area that is not loaded yet loads only for a player
    /// (<see cref="Kiln.KeepAreaParts.Relevance"/>). One lease per player can hold relevance. Budgets:
    /// <see cref="KeepAreaMaxLeases"/> on the server, <see cref="KeepAreaMaxPerMod"/> per mod; past them the answer is a
    /// refusal, not an exception (<see cref="KeepAreaResult.Reason"/>).</summary>
    /// <param name="center">The centre, in metres.</param>
    /// <param name="radius"><see cref="KeepAreaMinRadius"/> to <see cref="KeepAreaMaxRadius"/> metres.</param>
    /// <param name="playerSlot">A player's slot (<c>Player.Slot</c>, Kiln.Players) to send the area to; null for none.</param>
    /// <param name="duration">How long it lives without a renewal: 1 second to <see cref="KeepAreaMaxDuration"/>; null for
    /// <see cref="KeepAreaDefaultDuration"/>.</param>
    /// <exception cref="ArgumentException">The centre is not finite or out of the world's range, or the radius is out of range.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="playerSlot"/> is negative, or <paramref name="duration"/>
    /// is out of range.</exception>
    /// <exception cref="KilnUnavailableException"><c>world.keep_area</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability("world.keep_area")]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // the caller of a mod's await is the calling assembly's (1.0)
    public static KeepAreaResult KeepAreaLoaded(WorldPosition center, double radius, int? playerSlot = null, TimeSpan? duration = null)
    {
        const string api = "World.KeepAreaLoaded";
        var unloaded = new KeepAreaResult(false, "the calling mod has unloaded", null);
        if (!ModContext.TryCallerOrRetired(api, Assembly.GetCallingAssembly(), out var mod)) return unloaded;
        Services.RequireTickThread(api);
        if (!InRange(center.X) || !InRange(center.Y) || !InRange(center.Z))
            throw new ArgumentException($"{api}: centre {center} is not finite or is out of the world's range", nameof(center));
        if (!(radius >= KeepAreaMinRadius && radius <= KeepAreaMaxRadius))
            throw new ArgumentException($"{api}: radius {radius} is not {KeepAreaMinRadius} to {KeepAreaMaxRadius} metres", nameof(radius));
        if (playerSlot is < 0) throw new ArgumentOutOfRangeException(nameof(playerSlot), playerSlot, $"{api}: a player slot is 0 or more");
        var seconds = KeepAreaSeconds(duration, api);
        var t = AreaNative.T;
        if (t == null || !KeepAreaAvailable) throw ServiceCaps.Unavailable(KeepAreaCapability);
        if (ModContext.LateCall(api, mod)) return unloaded;
        // the mod's, so it goes at its unload, also from its own await (1.0)
        var owner = mod?.Owner is { } o && o != 0 ? o : Services.CallerOwner;
        var request = new AreaNative.Request
        {
            Size = (uint)sizeof(AreaNative.Request), PlayerSlot = playerSlot is { } s ? (uint)s : AreaNative.NoPlayer,
            Center = new AreaNative.Vec3 { X = center.X, Y = center.Y, Z = center.Z }, Radius = radius, Seconds = seconds,
        };
        var reply = new AreaNative.Reply { Size = (uint)sizeof(AreaNative.Reply) };
        switch (t->Keep(owner, &request, &reply))
        {
            case AreaNative.Ok: break;
            case AreaNative.InvalidArgument: throw new ArgumentException($"{api}: kiln.world.area refused {center}, {radius} m");
            case AreaNative.WrongThread: throw new InvalidOperationException($"{api} must be called on the tick thread (use Scheduler.Post)");
            case var rc: throw new InvalidOperationException($"{api}: kiln.world.area failed ({rc})");
        }
        if (reply.Ok == 0) return new KeepAreaResult(false, reply.Reason.ToString() is { Length: > 0 } why ? why : "Refused", null);
        return new KeepAreaResult(true, null, new AreaLease(reply.Lease, owner, center, radius, playerSlot));
    }

    private static bool InRange(double v) => double.IsFinite(v) && Math.Abs(v) < 2147483647.0;

    internal static uint KeepAreaSeconds(TimeSpan? duration, string api)
    {
        if (duration is not { } d) return 0;
        if (!(d >= TimeSpan.FromSeconds(1) && d <= KeepAreaMaxDuration))
            throw new ArgumentOutOfRangeException(nameof(duration), d, $"{api}: a duration is 1 second to {KeepAreaMaxDuration}");
        return (uint)Math.Ceiling(d.TotalSeconds);
    }
}

// Mirror of native/core/abi/services/kiln_world_area.h (kiln.world.area v1).
internal static unsafe class AreaNative
{
    public const string Service = "kiln.world.area";
    public const uint Version = 1;
    public const string Capability = "world.keep_area";
    public const int Ok = 0, InvalidArgument = 1, NotFound = 2, Unavailable = 3, WrongThread = 4;
    public const uint NoPlayer = 0xffffffff;

    [StructLayout(LayoutKind.Sequential)]
    public struct Vec3
    {
        public double X, Y, Z;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Request  // 48 bytes
    {
        public uint Size, PlayerSlot;
        public Vec3 Center;
        public double Radius;
        public uint Seconds, Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Reply  // 40 bytes
    {
        public uint Size, Ok;
        public ulong Lease;
        public uint Parts, Refusal;
        public NativeStr Reason;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Info  // 56 bytes
    {
        public uint Size, End, Parts, PlayerSlot;
        public Vec3 Center;
        public double Radius;
        public ulong MsLeft;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Status  // 64 bytes
    {
        public uint Size, Parts, Leases, Hooked;
        public ulong HotPoints, HotSkipped, CreaturePoints, CreatureSkipped, CellsKept, Faults;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<uint> Parts;
        public delegate* unmanaged[Cdecl]<ulong, Request*, Reply*, int> Keep;
        public delegate* unmanaged[Cdecl]<ulong, ulong, uint, int> Renew;
        public delegate* unmanaged[Cdecl]<ulong, ulong, int> Release;
        public delegate* unmanaged[Cdecl]<ulong, Info*, int> GetInfo;
        public delegate* unmanaged[Cdecl]<Status*, int> GetStatus;
    }

    private static Table* _table;

    /// <summary>The table when it is here and complete, else null. Looked up again while it is missing.</summary>
    public static Table* T
    {
        get
        {
            if (_table != null) return _table;
            var t = Services.Get<Table>(Service, Version);
            return t != null && t->Header.Size >= (uint)sizeof(Table) ? _table = t : null;
        }
    }

    /// <summary>Tests: look the table up again.</summary>
    internal static void Forget() => _table = null;

    // releases asked for off the tick thread, done at the next step
    private static readonly ConcurrentQueue<(ulong Owner, ulong Id)> Later = new();
    private static IDisposable? _drain;

    public static void Release(ulong owner, ulong id)
    {
        var t = T;
        if (t != null) t->Release(owner, id);  // NotFound: it ended already
    }

    public static void ReleaseLater(ulong owner, ulong id)
    {
        Later.Enqueue((owner, id));
        if (Volatile.Read(ref _drain) == null)
        {
            var tick = ServiceTick.Add("kiln.world.area releases", static (in TickInfo _) =>
            {
                while (Later.TryDequeue(out var r)) Release(r.Owner, r.Id);
            });
            if (Interlocked.CompareExchange(ref _drain, tick, null) != null) tick.Dispose();
        }
    }
}
