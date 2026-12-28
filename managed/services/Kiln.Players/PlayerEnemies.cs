// SPDX-License-Identifier: MIT
// Enemies near a player, by the game's own rule (KilnPlayerStateApi.enemies_near; native/services/players/near_enemies.h):
// the test its building cursor makes for a tool that may not be used with enemies nearby, around the player instead of the
// cursor. The game keeps no such flag for a player, so each read is a look at the world, and the event looks only while a
// handler subscribes. Docs: docs/kiln/modding/player-states.md, "In a fight, noticed, or only near".
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>An enemy near a player (<see cref="PlayerStates.EnemiesNear"/>). Since mod API 1.0.0.</summary>
/// <param name="Entity">The creature.</param>
/// <param name="Position">Where it stands, in metres.</param>
/// <param name="Distance">Metres from the player to it, in a straight line.</param>
public readonly record struct NearbyEnemy(EntityId Entity, WorldPosition Position, double Distance);

/// <summary>Enemies came near a player, or the last one is gone (<see cref="Player.EnemiesNearby"/>). While a handler
/// subscribes, Kiln looks about twice a second for each player (one player a step, so less often with more than 15
/// players); without one it never looks. The first look at a player raises nothing: read <see cref="Player.EnemiesNearby"/>
/// for the state at the start. On the server and on a host for every player, on a joined client for its own. Tick thread.
/// Observe only. Since mod API 1.0.0.</summary>
public sealed class PlayerEnemiesNearbyEvent : KilnEvent
{
    static PlayerEnemiesNearbyEvent() => EnemiesNearbyWatch.Start();

    internal PlayerEnemiesNearbyEvent(Player player, IReadOnlyList<NearbyEnemy> enemies)
    {
        Player = player;
        Enemies = enemies;
    }

    /// <summary>The player.</summary>
    public Player Player { get; }
    /// <summary>True: there are enemies near the player now. False: the last one is gone, or dead and cleared away.</summary>
    public bool Nearby => Enemies.Count > 0;
    /// <summary>The enemies near the player at this look, nearest first; empty when there are none any more.</summary>
    public IReadOnlyList<NearbyEnemy> Enemies { get; }
}

public static unsafe partial class PlayerStates
{
    /// <summary>How far the game itself looks for "enemies nearby": this many metres to each side, up and down (a box, not
    /// a ball). Since mod API 1.0.0.</summary>
    public const double EnemiesNearbyReach = 20;  // kiln-game-value: kept: the 20 m box of the game's own "enemies nearby" test (docs/re/player-state.md "Enemies nearby"); part of the API, a mod asks for another reach

    /// <summary>The enemies near a player, nearest first, by the rule the game has for tools that may not be used with
    /// enemies nearby: creatures with the game's enemy brain whose faction is hostile to players, less than
    /// <paramref name="reach"/> metres away on each axis. <b>Asleep or awake, seen or not:</b> for "in a fight" take
    /// <see cref="PlayerStateId.InCombat"/>, for "noticed" <see cref="PlayerStateId.HasAggro"/>. Game animals and villagers
    /// are never in it. A dead enemy counts until the game takes it away. Every call looks through the world, so call it
    /// when you need it, not every frame; <see cref="PlayerEnemiesNearbyEvent"/> tells you when it changes.</summary>
    /// <param name="player">A player: any on the server or a host, your own on a joined client.</param>
    /// <param name="reach">Metres to each side, up and down. A joined client knows only the creatures it has loaded.</param>
    /// <returns>The enemies, an empty list when there are none, or null when it cannot be known: no such player here, not on
    /// the world's thread, or this game build lacks a part.</returns>
    /// <exception cref="ArgumentException"><paramref name="reach"/> is not a finite number above 0.</exception>
    /// <remarks>World's thread. Since mod API 1.0.0.</remarks>
    public static IReadOnlyList<NearbyEnemy>? EnemiesNear(EntityId player, double reach = EnemiesNearbyReach)
    {
        if (!double.IsFinite(reach) || reach <= 0)
            throw new ArgumentException($"PlayerStates.EnemiesNear: reach {reach} is not a finite number above 0", nameof(reach));
        return PlayerEnemiesRuntime.Near(player, reach);
    }
}

public sealed partial record Player
{
    /// <summary>Whether an enemy is within <see cref="PlayerStates.EnemiesNearbyReach"/> metres of the player, asleep or
    /// awake (<see cref="PlayerStates.EnemiesNear"/>); null when it cannot be known. For "in a fight" take
    /// <see cref="IsInCombat"/>. World's thread; a look through the world, so not for every frame. Since mod API 1.0.0.</summary>
    public bool? EnemiesNearby => PlayerEnemiesRuntime.Any(Entity, PlayerStates.EnemiesNearbyReach);

    /// <summary>The enemies near this player, nearest first (<see cref="PlayerStates.EnemiesNear"/>). World's thread. Since
    /// mod API 1.0.0.</summary>
    /// <param name="reach">Metres to each side, up and down.</param>
    /// <returns>The enemies, or null when it cannot be known.</returns>
    /// <exception cref="ArgumentException"><paramref name="reach"/> is not a finite number above 0.</exception>
    public IReadOnlyList<NearbyEnemy>? EnemiesNear(double reach = PlayerStates.EnemiesNearbyReach) => PlayerStates.EnemiesNear(Entity, reach);
}

internal static unsafe class PlayerEnemiesRuntime
{
    // KilnNearEnemy
    [StructLayout(LayoutKind.Sequential)]
    internal struct Row
    {
        public uint Entity, Faction;
        public double X, Y, Z, Distance;
    }

    // Appended in 1.0 (KilnPlayerStateApi.enemies_near); Services.Get answers null for a shorter table.
    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeTable
    {
        public PlayerUpdraftRuntime.NativeTable Updraft;
        public delegate* unmanaged[Cdecl]<uint, double, Row*, uint, uint*, int> EnemiesNear;
    }

    internal static bool? Any(EntityId player, double reach)
    {
        var t = Table(player);
        if (t == null) return null;
        uint n = 0;
        var rc = t->EnemiesNear(player.Value, reach, null, 0, &n);
        return rc is PlayerStates.Native.Ok or PlayerStates.Native.BufferTooSmall ? n > 0 : null;
    }

    internal static IReadOnlyList<NearbyEnemy>? Near(EntityId player, double reach)
    {
        var t = Table(player);
        if (t == null) return null;
        var rows = new Row[32];
        for (var attempt = 0; attempt < 3; attempt++)
        {
            uint n = 0;
            int rc;
            fixed (Row* p = rows) rc = t->EnemiesNear(player.Value, reach, p, (uint)rows.Length, &n);
            if (rc == PlayerStates.Native.BufferTooSmall)
            {
                rows = new Row[n + 16];
                continue;
            }
            if (rc != PlayerStates.Native.Ok) return null;
            if (n == 0) return [];
            var list = new NearbyEnemy[n];
            for (var i = 0; i < list.Length; i++)
                list[i] = new NearbyEnemy(new EntityId(rows[i].Entity), new WorldPosition(rows[i].X, rows[i].Y, rows[i].Z), rows[i].Distance);
            Array.Sort(list, static (a, b) => a.Distance != b.Distance ? a.Distance.CompareTo(b.Distance) : a.Entity.Value.CompareTo(b.Entity.Value));
            return list;
        }
        return null;
    }

    private static NativeTable* Table(EntityId player)
    {
        if (player.IsNone) return null;
        var t = Services.Get<NativeTable>("kiln.playerstate", 1);
        return t != null && t->EnemiesNear != null ? t : null;
    }
}

/// <summary>Behind <see cref="PlayerEnemiesNearbyEvent"/>: looks only while a handler subscribes, at one player a step.</summary>
internal static unsafe class EnemiesNearbyWatch
{
    /// <summary>How long after a look at a player the next one is due.</summary>
    internal const long EveryMs = 500;

    private sealed class Slot
    {
        public required Player Player;
        public long DueMs;
        public bool? Nearby;  // null: not known yet
    }

    private static readonly object Lock = new();
    private static readonly Dictionary<uint, Slot> Slots = [];
    private static IDisposable? _tick;
    private static long _rosterMs;

    /// <summary>Whose surroundings are looked at, and the look itself; tests set their own.</summary>
    internal static Func<IReadOnlyList<Player>> Roster = Present;
    internal static Func<EntityId, IReadOnlyList<NearbyEnemy>?> Look = static e => PlayerEnemiesRuntime.Near(e, PlayerStates.EnemiesNearbyReach);

    public static void Start()
    {
        lock (Lock) _tick ??= ServiceTick.Add("kiln.playerstate enemies nearby", static (in TickInfo _) => Pump(Environment.TickCount64));
    }

    internal static void Pump(long now)
    {
        if (!Events.HasSubscribers<PlayerEnemiesNearbyEvent>())
        {
            if (Slots.Count > 0) Slots.Clear();  // who subscribes next starts afresh
            _rosterMs = 0;
            return;
        }
        if (now - _rosterMs >= EveryMs || now < _rosterMs) Refresh(now);
        Slot? next = null;
        foreach (var s in Slots.Values)
            if (s.DueMs <= now && (next is null || s.DueMs < next.DueMs)) next = s;
        if (next is null) return;
        next.DueMs = now + EveryMs;
        if (Look(next.Player.Entity) is not { } enemies) return;  // not known now: what was known stays
        var nearby = enemies.Count > 0;
        var before = next.Nearby;
        next.Nearby = nearby;
        if (before is { } was && was != nearby) Events.Post(new PlayerEnemiesNearbyEvent(next.Player, enemies));
    }

    private static void Refresh(long now)
    {
        _rosterMs = now;
        var here = Roster();
        var gone = Slots.Keys.ToHashSet();
        foreach (var p in here)
        {
            if (p.Entity.IsNone) continue;
            gone.Remove(p.Entity.Value);
            if (Slots.TryGetValue(p.Entity.Value, out var s)) s.Player = p;
            else Slots[p.Entity.Value] = new Slot { Player = p, DueMs = now };
        }
        foreach (var e in gone) Slots.Remove(e);
    }

    // Everybody on the server or a host; on a joined client its own player.
    private static IReadOnlyList<Player> Present()
    {
        try
        {
            if (Players.Available && Players.All is { Count: > 0 } all) return all;
        }
        catch (NotSupportedException)
        {
        }
        var t = PlayerStates.T;
        var local = t != null && PlayerStates.Native.Has(t, &t->LocalPlayer) && t->LocalPlayer != null ? t->LocalPlayer() : 0;
        return local == 0 ? [] : [new Player { Entity = new EntityId(local), State = PlayerState.InGame }];
    }
}
