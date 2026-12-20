// SPDX-License-Identifier: MIT
// kiln.items' carried pairs (its carried_map row, appended to kiln.items.storage since 1.0.0) read into CarriedMap
// (CarriedItems.cs). Copies only: entity ids, places and record hashes, never a game pointer.
namespace Kiln;

internal static unsafe class CarriedNative
{
    /// <summary>The map of capture <paramref name="id"/> (<see cref="StorageNative.CarriedCapture"/>, the capture's seq) or
    /// join <paramref name="id"/> (<see cref="StorageNative.CarriedJoin"/>, the witness's join), or null with
    /// <paramref name="why"/>: no table, an older kiln-items.dll without the row, or the row's refusal.</summary>
    internal static CarriedMap? Read(StorageNative.Table* table, uint kind, ulong id, out string why) => Read(table, kind, id, out why, out _);

    /// <summary><see cref="Read(StorageNative.Table*, uint, ulong, out string)"/>; <paramref name="off"/>: the row is absent
    /// or kiln.items' carried pairs are off as a whole (no map of anything), not a refusal of this one.</summary>
    internal static CarriedMap? Read(StorageNative.Table* table, uint kind, ulong id, out string why, out bool off)
    {
        off = false;
        var row = StorageNative.CarriedMapRow(table);
        if (row == null)
        {
            off = true;
            why = MissingRowReason(table);
            return null;
        }
        var map = new StorageNative.CarriedMap { Size = (uint)sizeof(StorageNative.CarriedMap) };
        var pairs = new StorageNative.CarriedPair[StorageNative.CarriedMaxPairs];
        int rc;
        fixed (StorageNative.CarriedPair* p = pairs)
        {
            p[0].Size = (uint)sizeof(StorageNative.CarriedPair);
            rc = row(0, kind, id, &map, p, StorageNative.CarriedMaxPairs);
        }
        if (rc != StorageNative.Ok)
        {
            off = rc == StorageNative.Unavailable;
            why = rc switch
            {
                StorageNative.NotFound => "kiln.items kept no carried pairs for it",
                StorageNative.Unavailable => "kiln.items' carried pairs are off (items.storage.carried)",
                _ => $"kiln.items refused the carried pairs ({rc})",
            };
            return null;
        }
        if (map.Kind != kind || map.PairCount > StorageNative.CarriedMaxPairs || map.Size < (uint)sizeof(StorageNative.CarriedMap))
        {
            why = "kiln.items answered a carried map that is not the one asked for";
            return null;
        }
        var list = new CarriedPair[map.PairCount];
        for (var i = 0; i < list.Length; i++)
        {
            var q = pairs[i];
            if (q.Size != (uint)sizeof(StorageNative.CarriedPair) || q.Place is < StorageNative.PlaceWorn or > StorageNative.PlaceExtra)
            {
                why = $"pair {i} has no known place ({q.Place})";
                return null;
            }
            list[i] = new CarriedPair((CarriedPlace)q.Place, q.Index, (q.Flags & StorageNative.PairAmbiguous) != 0, q.Item, q.Count, q.Entity,
                q.Slot, q.Record);
        }
        if (kind == StorageNative.CarriedCapture ? map.Seq != id : map.Join != id)
        {
            why = "kiln.items answered the carried map of another capture or join";
            return null;
        }
        why = "";
        return new CarriedMap(kind == StorageNative.CarriedJoin, (map.Flags & StorageNative.MapComplete) != 0 && (map.Flags & StorageNative.MapRefused) == 0,
            map.Reason, map.Join, map.Seq, map.Witness, map.Account, new Guid(new ReadOnlySpan<byte>(map.Character, 16)), map.Player, list) { Tag = map.Tag, Slot = map.Slot };
    }

    /// <summary>Why the table has no carried_map row (null: it has one).</summary>
    internal static string? Absent(StorageNative.Table* table) =>
        StorageNative.CarriedMapRow(table) == null ? MissingRowReason(table) : null;

    private static string MissingRowReason(StorageNative.Table* table) =>
        table == null ? "kiln.items.storage is not served" : "this kiln-items.dll has no carried pairs (older than 1.0.0)";
}
