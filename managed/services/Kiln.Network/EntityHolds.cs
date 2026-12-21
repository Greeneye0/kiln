// SPDX-License-Identifier: MIT
// Entity holds (since 0.2.0-dev.32.16): one entity kept out of chosen players' games, a per-entity, per-player relevance
// filter over kiln.net.holds (native/core/abi/services/kiln_net_holds.h; net.cpp's replication queue hook, the one that
// withholds Kiln-only templates). Several mods may hold one entity: a player sees it only when every mod that holds it
// names that player. The book is per mod: a mod's holds go when it unloads, all of them when the server world stops (the
// ids are the world's). docs/kiln/services/network.md "Entity holds".
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>The result of a <see cref="NetEntityHolds"/> call. Since 0.2.0-dev.32.16.</summary>
public sealed record NetHoldResult : IKilnResult
{
    internal NetHoldResult(EntityId entity, string? reason)
    {
        Entity = entity;
        Reason = reason;
    }

    /// <summary>The entity.</summary>
    public EntityId Entity { get; }
    /// <summary>True when the hold is in place.</summary>
    public bool Ok => Reason is null;
    /// <summary>Why not, in words; null when <see cref="Ok"/>.</summary>
    public string? Reason { get; }
}

/// <summary>
/// Keeps one entity out of chosen players' games: the server does not send it (nor its child entities) to any player's
/// game except the host's own and those of the players a hold names, whether their game runs Kiln or not. Players who join
/// later do not get it either. Server side, tick thread. Since 0.2.0-dev.32.16.
/// </summary>
/// <remarks>
/// <para>Mechanism: the hook on the game's replication queue (sigdb feature <c>net.withhold</c>) keeps the entity back when
/// the game queues it for a player (it comes into the player's range, or it changes). What was kept goes out from that
/// player's own replication once nothing keeps it (<see cref="Release"/>, or the player named in a new hold).</para>
/// <para>A game that already has the entity when the hold begins keeps its copy until the entity leaves that player's
/// range or the player joins again: a hold stops what is sent, it sends no removal. So hold an entity when it is made, or
/// before players join.</para>
/// <para>Entity ids are the world's and are reused: release a hold when its entity is destroyed. All holds go when the
/// server world stops; a mod's holds go when it unloads. Several mods may hold one entity: a player sees it only when every
/// mod that holds it names that player. At most 1024 entities are held at once, each hold naming at most 64 players.</para>
/// </remarks>
/// <example><code>
/// if (NetEntityHolds.Available)
/// {
///     var r = NetEntityHolds.Hold(secretChest, seenBy: [owner]);
///     if (!r.Ok) Log.Warn(r.Reason!);
/// }
/// </code></example>
[ServerOnly]
public static class NetEntityHolds
{
    /// <summary>The capability: holds keep entities out of players' games here.</summary>
    public const string Capability = "net.entity_hold";

    static NetEntityHolds() => NetHolds.Rows.Ensure();

    /// <summary>True when holds work here (<see cref="Capability"/>).</summary>
    [AnyThread]
    public static bool Available
    {
        get
        {
            NetHolds.Rows.Ensure();
            return Capabilities.Is(Capability);
        }
    }

    /// <summary>Holds <paramref name="entity"/> (and its child entities) back from every player's game except the host's
    /// and those of <paramref name="seenBy"/> (player entities; null or empty: from every other game). Replaces this mod's
    /// earlier hold of the entity. <see cref="HoldOf"/> reads the mod's hold back.</summary>
    /// <returns>Ok, or not with the reason (1024 entities are held already; kiln.net refused it; this mod already unloaded:
    /// a late call, from its own thread, a timer or an await that resumes after the unload, holds nothing).</returns>
    /// <exception cref="ArgumentException"><paramref name="entity"/> is none, or <paramref name="seenBy"/> names more than
    /// 64 players.</exception>
    /// <exception cref="KilnUnavailableException"><see cref="Capability"/> is off here.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or no server world runs here.</exception>
    /// <seealso cref="HoldOf"/>
    [TickThreadOnly]
    [RequiresCapability("net.entity_hold")]
    public static NetHoldResult Hold(EntityId entity, IReadOnlyCollection<EntityId>? seenBy = null)
    {
        if (entity.IsNone) throw new ArgumentException("no entity", nameof(entity));
        var seen = (seenBy ?? []).Where(p => !p.IsNone).Distinct().ToList();
        if (seen.Count > NetHoldBook.SeenMax) throw new ArgumentException($"a hold names at most {NetHoldBook.SeenMax} players", nameof(seenBy));
        var book = NetHolds.Require("NetEntityHolds.Hold");
        return NetHolds.Caller("NetEntityHolds.Hold") is { } caller
            ? book.Hold(caller, entity, seen)
            : new NetHoldResult(entity, "this mod already unloaded: its holds went with it");
    }

    /// <summary>Lets this mod's hold of <paramref name="entity"/> go. The players it was kept from get it once no other mod
    /// holds it from them.</summary>
    /// <returns>True when this mod held it (false for a late call of a mod that already unloaded, from its own thread, a
    /// timer or an await that resumes after the unload: its holds went with it).</returns>
    /// <exception cref="KilnUnavailableException"><see cref="Capability"/> is off here.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or no server world runs here.</exception>
    /// <seealso cref="HoldOf"/>
    [TickThreadOnly]
    [RequiresCapability("net.entity_hold")]
    public static bool Release(EntityId entity)
    {
        var book = NetHolds.Require("NetEntityHolds.Release");
        return NetHolds.Caller("NetEntityHolds.Release") is { } caller && book.Release(caller, entity);
    }

    /// <summary>True when some mod holds <paramref name="entity"/> back from some players.</summary>
    /// <exception cref="KilnUnavailableException"><see cref="Capability"/> is off here.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or no server world runs here.</exception>
    [TickThreadOnly]
    [RequiresCapability("net.entity_hold")]
    public static bool IsHeld(EntityId entity) => NetHolds.Require("NetEntityHolds.IsHeld").IsHeld(entity);

    /// <summary>This mod's hold of <paramref name="entity"/>: the players its last <see cref="Hold"/> that was in place
    /// names (<c>seenBy</c>), each once, in id order. Empty when the hold names nobody (the entity is kept from every game
    /// but the host's). Null when this mod does not hold it: it never did, it let it go (<see cref="Release"/>), or the
    /// server world stopped since. Since 1.0.</summary>
    /// <remarks>
    /// <para>The mod's own hold only, as <see cref="Hold"/> and <see cref="Release"/> touch only the mod's own: another
    /// mod's hold of the same entity is not in it (<see cref="IsHeld"/> says whether any mod holds it). A player sees the
    /// entity only when every holding mod names them.</para>
    /// <para>A refused <see cref="Hold"/> changed nothing, so this keeps the hold from before. Player entities are kept as
    /// given: one who left stays in the list until the mod holds the entity again. A mod's holds go when it unloads; a late
    /// call of a mod that already unloaded (its own thread, a timer, or an await that resumes after the unload) reads null,
    /// as the same mod loaded again holds its own.</para>
    /// </remarks>
    /// <exception cref="KilnUnavailableException"><see cref="Capability"/> is off here.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or no server world runs here.</exception>
    /// <seealso cref="Hold"/>
    /// <seealso cref="Release"/>
    [TickThreadOnly]
    [RequiresCapability("net.entity_hold")]
    public static IReadOnlyList<EntityId>? HoldOf(EntityId entity)
    {
        var book = NetHolds.Require("NetEntityHolds.HoldOf");
        return NetHolds.Caller("NetEntityHolds.HoldOf") is { } caller ? book.HoldOf(caller, entity) : null;
    }
}

/// <summary>Where <see cref="NetHoldBook"/> sends the combined holds (kiln.net.holds; a fake in tests).</summary>
internal interface INetHoldTarget
{
    /// <summary>kiln.net.holds hold(): a KilnResult code.</summary>
    int Hold(EntityId entity, IReadOnlyList<EntityId> seenBy);

    /// <summary>kiln.net.holds release(): a KilnResult code.</summary>
    int Release(EntityId entity);
}

/// <summary>The holds of every mod, combined per entity (pure; the runtime calls it on the tick thread).</summary>
internal sealed class NetHoldBook(INetHoldTarget target)
{
    internal const int SeenMax = 64, Max = 1024;
    private const int Ok = 0, Unavailable = 3, BufferTooSmall = 5;
    private readonly Dictionary<EntityId, Dictionary<string, HashSet<EntityId>>> _holds = new();

    public NetHoldResult Hold(string owner, EntityId entity, IReadOnlyCollection<EntityId> seenBy)
    {
        var had = _holds.TryGetValue(entity, out var byOwner);
        if (!had && _holds.Count >= Max) return new(entity, $"{Max} entities are held already");
        byOwner ??= new Dictionary<string, HashSet<EntityId>>(StringComparer.Ordinal);
        byOwner.TryGetValue(owner, out var before);
        byOwner[owner] = [.. seenBy];
        var rc = target.Hold(entity, Combined(byOwner));
        if (rc != Ok)
        {
            if (before is null) byOwner.Remove(owner);
            else byOwner[owner] = before;
            return new(entity, rc switch
            {
                BufferTooSmall => $"{Max} entities are held already",
                Unavailable => "kiln.net holds nothing back on this build (net.entity_hold)",
                _ => $"kiln.net refused the hold ({rc})",
            });
        }
        _holds[entity] = byOwner;
        return new(entity, null);
    }

    public bool Release(string owner, EntityId entity)
    {
        if (!_holds.TryGetValue(entity, out var byOwner) || !byOwner.Remove(owner)) return false;
        Push(entity, byOwner);
        return true;
    }

    /// <summary>A mod unloaded: its holds go.</summary>
    public void ReleaseAll(string owner)
    {
        foreach (var (entity, byOwner) in _holds.ToList())
            if (byOwner.Remove(owner)) Push(entity, byOwner);
    }

    public bool IsHeld(EntityId entity) => _holds.ContainsKey(entity);

    /// <summary>Who sees <paramref name="entity"/> now (the players every holding mod names); null when not held.</summary>
    public IReadOnlyList<EntityId>? SeenBy(EntityId entity) => _holds.TryGetValue(entity, out var b) ? Combined(b) : null;

    /// <summary>The players <paramref name="owner"/>'s own hold of <paramref name="entity"/> names, in id order; null
    /// when it holds none (NetEntityHolds.HoldOf).</summary>
    public IReadOnlyList<EntityId>? HoldOf(string owner, EntityId entity) =>
        _holds.TryGetValue(entity, out var b) && b.TryGetValue(owner, out var seen) ? seen.OrderBy(e => e.Value).ToList() : null;

    /// <summary>The server world stopped: its ids mean nothing now (kiln.net let its holds go itself).</summary>
    public void Clear() => _holds.Clear();

    private void Push(EntityId entity, Dictionary<string, HashSet<EntityId>> byOwner)
    {
        if (byOwner.Count == 0)
        {
            _holds.Remove(entity);
            target.Release(entity);
        }
        else
        {
            target.Hold(entity, Combined(byOwner));
        }
    }

    // A player sees the entity only when every mod that holds it names them.
    private static List<EntityId> Combined(Dictionary<string, HashSet<EntityId>> byOwner)
    {
        HashSet<EntityId>? all = null;
        foreach (var seen in byOwner.Values)
        {
            if (all is null) all = [.. seen];
            else all.IntersectWith(seen);
        }
        return all is null ? [] : all.OrderBy(e => e.Value).ToList();
    }
}

/// <summary>Kiln.Network's side of entity holds: the row, the book, the native table.</summary>
internal static unsafe class NetHolds
{
    internal const string Service = "kiln.net.holds";

    /// <summary>The row net.entity_hold (reported with kiln.net's rows' refresh).</summary>
    internal static readonly ServiceCapRows Rows = new(Service, Report);

    private static NetHoldBook? _book;
    private static bool _hooked;

    /// <summary>The calling mod's id for the book ("kiln" for Kiln's own call), or null for a late call: code of a mod that
    /// already unloaded (its thread, a timer, or an await that resumes after the unload; on the tick, since these members are
    /// tick-thread only, a callback of the gone instance that still ran). The book keeps holds by the mod's id and the mod's
    /// went at its unload, so such a call neither holds, lets go nor reads one: nothing would release what it held, and the
    /// same mod loaded again owns the holds of its id. Logged once per mod and <paramref name="api"/>.</summary>
    internal static string? Caller(string api) => NetModCalls.TryCaller(api, out var mod) ? mod?.Info.Id ?? "kiln" : null;

    /// <summary>The book for an API call: tick thread, the row on, a server world.</summary>
    internal static NetHoldBook Require(string api)
    {
        Services.RequireTickThread(api);
        Rows.Ensure();
        var row = Capabilities.Get(NetEntityHolds.Capability);
        if (row.State != CapabilityState.Available) throw ServiceCaps.Unavailable(NetEntityHolds.Capability, $"{api}: {row.ReasonText}");
        if (!Lifecycle.IsServerRunning) throw new InvalidOperationException($"{api}: no server world runs here");
        NetModCalls.Watch(NetModCalls.Caller);
        if (!_hooked)
        {
            _hooked = true;
            NetModCalls.OnRetire(static mod => _book?.ReleaseAll(mod.Info.Id));
            // Kiln's, not the calling mod's: it outlives that mod
            var outer = ModContext.CurrentMod;
            ModContext.CurrentMod = null;
            try
            {
                Events.On<ServerStoppingEvent>(static _ => _book?.Clear(), EventPriority.Monitor);
            }
            finally
            {
                ModContext.CurrentMod = outer;
            }
        }
        return _book ??= new NetHoldBook(new NativeTarget());
    }

    private static void Report()
    {
        if (NetNative.TestTransport != null) return;  // unit tests of the frame transport: no table to read
        var t = T;
        if (t == null)
        {
            if (NetNative.Available)
                ServiceCaps.Report(NetEntityHolds.Capability, CapabilityState.Unavailable, CapabilityReason.ServiceOlder,
                    "kiln.net has no entity holds here (a Kiln before 0.2.0-dev.32.16, or this game serves no world)");
            else
            {
                var (reason, text) = ServiceCaps.Cause(CapabilityReason.ServiceMissing, "kiln.net is not here", "kiln.net");
                ServiceCaps.Report(NetEntityHolds.Capability, CapabilityState.Unavailable, reason, text);
            }
            return;
        }
        var s = new Status { Size = (uint)sizeof(Status) };
        if (t->StatusFn(&s) != 0 || s.Available == 0)
        {
            var detail = Marshal.PtrToStringUTF8((nint)s.Detail) ?? "";
            ServiceCaps.Report(NetEntityHolds.Capability, CapabilityState.Unavailable, CapabilityReason.SymbolMissing,
                detail.Length > 0 ? detail : "the game's replication queue is not hooked on this build (feature net.withhold)");
            return;
        }
        ServiceCaps.Report(NetEntityHolds.Capability, CapabilityState.Available, CapabilityReason.None, "");
    }

    // ---- kiln_net_holds.h ----
    [StructLayout(LayoutKind.Sequential)]
    internal struct Status  // KilnNetHoldsStatus, 192 bytes
    {
        public uint Size, Available, Entities, HeldSlots;
        public ulong Kept, SentLater;
        public fixed byte Detail[160];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<Status*, int> StatusFn;
        public delegate* unmanaged[Cdecl]<uint, uint*, uint, int> HoldFn;
        public delegate* unmanaged[Cdecl]<uint, int> ReleaseFn;
    }

    private static Table* _t;

    private static Table* T => _t != null ? _t : (_t = Services.Get<Table>(Service, 1));

    private sealed class NativeTarget : INetHoldTarget
    {
        public int Hold(EntityId entity, IReadOnlyList<EntityId> seenBy)
        {
            var t = T;
            if (t == null) return 3;
            var ids = stackalloc uint[Math.Max(1, seenBy.Count)];
            for (var i = 0; i < seenBy.Count; i++) ids[i] = seenBy[i].Value;
            return t->HoldFn(entity.Value, ids, (uint)seenBy.Count);
        }

        public int Release(EntityId entity) => T == null ? 3 : T->ReleaseFn(entity.Value);
    }
}
