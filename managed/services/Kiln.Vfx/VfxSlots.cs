// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>The public slot and relay byte are Kiln's stable ids, not the running game's enum numbers.</summary>
internal static class VfxSlots
{
    internal const string Type = "keen::AttachmentSlot";

    // Every Kiln slot id's game number (or why there is none), read once per kiln.types type: plays, relays and block
    // programs ask per request. GameTypes.Find is a dictionary lookup after its first hit; another type (a test's table)
    // builds a new map. A map never changes once published, so any thread reads it without a lock; two threads that build
    // at once build the same map.
    private sealed class Map(GameType? source)
    {
        public readonly GameType? Source = source;
        public readonly uint[] Values = new uint[byte.MaxValue + 1];
        public readonly string?[] Why = new string?[byte.MaxValue + 1];  // null: resolved
    }

    private static Map? _map;

    internal static bool TryNative(Slot slot, out uint value, out string why)
    {
        var map = Current();
        value = map.Values[(byte)slot];
        why = map.Why[(byte)slot] ?? "";
        return map.Why[(byte)slot] is null;
    }

    /// <summary>The Kiln slot whose game number is <paramref name="value"/> on this build (kiln.vfx's info answers the game's);
    /// false when none resolves to it.</summary>
    internal static bool TryKiln(uint value, out Slot slot)
    {
        var map = Current();
        for (var id = 0; id <= byte.MaxValue; id++)
            if (map.Why[id] is null && map.Values[id] == value)
            {
                slot = (Slot)id;
                return true;
            }
        slot = default;
        return false;
    }

    private static Map Current()
    {
        var type = GameTypes.Find(Type);
        var map = Volatile.Read(ref _map);
        if (map is null || !ReferenceEquals(map.Source, type)) Volatile.Write(ref _map, map = Build(type));
        return map;
    }

    private static Map Build(GameType? type)
    {
        var map = new Map(type);
        var values = type?.EnumValues;
        var invalid = type is not null && (type.Kind != GameTypeKind.Enum || type.Size != sizeof(byte) || values!.Count != type.FieldCount);
        for (var id = 0; id <= byte.MaxValue; id++)
        {
            var name = Enum.GetName((Slot)id);
            if (name is null)
            {
                map.Why[id] = $"unknown Kiln VFX slot {id}";
                continue;
            }
            if (invalid)
            {
                map.Why[id] = $"kiln.types has an incomplete or invalid {Type} on this build";
                continue;
            }
            var found = false;
            string? why = null;
            if (values is not null)
                foreach (var (n, v) in values)
                {
                    if (n != name) continue;
                    if (found || v < 0 || v > byte.MaxValue)
                    {
                        why = $"kiln.types has an ambiguous or out-of-range {Type}.{name} on this build";
                        break;
                    }
                    map.Values[id] = (uint)v;
                    found = true;
                }
            if (why is null && !found) why = $"kiln.types has no {Type}.{name} on this build";
            if (why is not null) map.Values[id] = 0;
            map.Why[id] = why;
        }
        return map;
    }
}
