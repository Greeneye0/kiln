// SPDX-License-Identifier: MIT
// The game's ground-target point (since 0.2.0-dev.32.37, ground-reticle): the ring a ground spell shows (Pillar of Flames,
// Shroud Meteor) is the player's cursor, which their client sends with its input every step
// (PlayerInput.fromClient.cursorInput.primaryTransform) and the server judges (ServerCursor.primaryFlags). The game's own
// ground spells spawn there only when that verdict is 0 (server 27235125 ResolveSpawnEntity, spawnTransform Cursor;
// dev32/out/ground-reticle/NOTES.md). Kiln's aim follows it for the spells that show the ring (Kiln.Blocks' cast.aim ground).
// Offsets come from the running build's reflection (kiln.types), never from here. Docs: docs/kiln/services/player-state.md.
using System.Buffers.Binary;
using System.Collections.Concurrent;

namespace Kiln;

/// <summary>Where a player's ground ring is, for the spells that show it.</summary>
internal static class GroundCursor
{
    /// <summary>How much further than the range asked for the ring may be: the game measures its reach from the player,
    /// Kiln from the chest.</summary>
    internal const double RangeSlack = 2;

    // the items whose ring Kiln's aim follows (Kiln.Blocks: a spell with cast.aim ground, and its eternal twin)
    private static readonly ConcurrentDictionary<uint, object?> Items = new();

    /// <summary>A spell item whose ring the aim follows from now on (Kiln.Blocks, when a ground-aimed spell commits). Any thread.</summary>
    internal static void Add(uint item, object? owner = null)
    {
        if (item != 0) Items[item] = owner;
    }

    internal static void Forget(object owner)
    {
        foreach (var pair in Items)
            if (ReferenceEquals(pair.Value, owner)) Items.TryRemove(pair);
    }

    /// <summary>Whether <paramref name="item"/> is one (tests and the spell's own checks).</summary>
    internal static bool Follows(uint item) => item != 0 && Items.ContainsKey(item);

    /// <summary>Tests: forget them all.</summary>
    internal static void Reset() => Items.Clear();

    internal static bool Any => !Items.IsEmpty;

    /// <summary>Whether the ring is the player's aim now: the spell in their spell slot is one whose ring the aim follows, and
    /// what they hold is the staff or that spell (or not known). Pure over the equipment read.</summary>
    internal static bool Shows(uint spell, uint ranged, uint held) =>
        Follows(spell) && (held == 0 || held == ranged || held == spell);

    /// <summary>Whether <paramref name="player"/> holds a ground-aimed spell now (<see cref="Shows"/>): its aim is a point on the
    /// ground, so a creature in the way is aimed at where it stands (aim-entities). Tick thread.</summary>
    internal static bool Holds(EntityId player)
    {
        if (player.IsNone || !Any || !World.Available) return false;
        return PlayerStates.TryGetSpellEquipment(player, out var spell, out var ranged, out var held, out _) &&
            Shows(spell, ranged, held);
    }

    /// <summary>The ring's point for <paramref name="player"/>, or null: no ground spell in hand, no cursor sent, or the
    /// server's verdict on it is not 0 (too far, a zone it may not be in...). Tick thread.</summary>
    internal static WorldPosition? PointOf(EntityId player) => Holds(player) ? PointWhenHeld(player) : null;

    // The aim cache already checked the same Pre's equipment and world before asking for the ring.
    internal static WorldPosition? PointWhenHeld(EntityId player)
    {
        if (Layout() is not { } at) return null;
        var input = World.ReadBytes(player, "PlayerInput");
        var cursor = World.ReadBytes(player, "ServerCursor");
        return input == null || cursor == null ? null : Decode(input, at.Position, cursor, at.Flags);
    }

    /// <summary>The cursor's position in <paramref name="input"/> (a PlayerInput) at <paramref name="positionAt"/> (a
    /// keen::WorldPosition: three 32.32 fixed point metres), when the 32-bit verdict in <paramref name="cursor"/> (a
    /// ServerCursor) at <paramref name="flagsAt"/> is 0. Null when either is too short, the verdict is not 0, or the point is
    /// the world's origin (no cursor sent yet). Pure.</summary>
    internal static WorldPosition? Decode(ReadOnlySpan<byte> input, int positionAt, ReadOnlySpan<byte> cursor, int flagsAt)
    {
        if (positionAt < 0 || flagsAt < 0 || input.Length < positionAt + 24 || cursor.Length < flagsAt + 4) return null;
        if (BinaryPrimitives.ReadUInt32LittleEndian(cursor[flagsAt..]) != 0) return null;
        var x = BinaryPrimitives.ReadInt64LittleEndian(input[positionAt..]);
        var y = BinaryPrimitives.ReadInt64LittleEndian(input[(positionAt + 8)..]);
        var z = BinaryPrimitives.ReadInt64LittleEndian(input[(positionAt + 16)..]);
        if (x == 0 && y == 0 && z == 0) return null;
        const double Fixed = 4294967296.0;  // keen::WorldPosition: 32.32 fixed point metres
        return new WorldPosition(x / Fixed, y / Fixed, z / Fixed);
    }

    /// <summary>Whether <paramref name="point"/> is within <paramref name="range"/> (plus <see cref="RangeSlack"/>) of
    /// <paramref name="chest"/>. Pure.</summary>
    internal static bool Within(WorldPosition chest, WorldPosition point, double range) =>
        AimMath.Distance(chest, point) <= range + RangeSlack;

    private static (int Position, int Flags)? _layout;
    private static int _looked;  // 0 not yet, 1 found or not (not asked again)

    /// <summary>Where the cursor's position is in PlayerInput and its verdict in ServerCursor on this build, from kiln.types;
    /// null (and one line in kiln.log) when a name is missing.</summary>
    internal static (int Position, int Flags)? Layout()
    {
        if (Volatile.Read(ref _looked) == 1) return _layout;
        var found = Resolve(out var why);
        _layout = found;
        Volatile.Write(ref _looked, 1);
        if (found == null) Backend.Current.Log(0, LogLevel.Info, $"kiln.players: the ground ring is not read on this build ({why}): aims follow the view ray");
        return found;
    }

    private static (int Position, int Flags)? Resolve(out string why)
    {
        why = "";
        if (!GameTypes.Available) { why = "no kiln.types"; return null; }
        int? position = Path("keen::ecs::PlayerInput", ["fromClient", "cursorInput", "primaryTransform", "position"], out why);
        if (position == null) return null;
        int? flags = Path("keen::ecs::ServerCursor", ["primaryFlags"], out why);
        return flags == null ? null : (position.Value, flags.Value);
    }

    private static int? Path(string type, string[] fields, out string why)
    {
        why = "";
        var t = GameTypes.Find(type);
        if (t == null) { why = $"{type} is not in the game's reflection"; return null; }
        var at = 0;
        foreach (var name in fields)
        {
            if (t?.Field(name) is not { } f) { why = $"{type}.{string.Join('.', fields)} is not in the game's reflection"; return null; }
            at += f.Offset;
            t = f.Type;
        }
        return at;
    }
}
