// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Runtime.InteropServices;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Kiln;

// One whole player per message. Only item numbers cross the wire. The receiving game supplies every resource GUID.
// As in the native table, all scalars are little-endian. Place 0 is the wing, with only an item and a rotation.
[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal readonly record struct PlayerModelRow(uint Place, uint Item, byte Source, byte Joint, byte Flags, byte Colours,
    Quaternion Rotation, Vector3 Offset, float Scale, uint Main, uint Second, uint Third)
{
    internal static byte SourceOf(PlayerAttachment a) =>
        a.Slot is { } slot ? (byte)(2 + (int)slot) : a.Item.IsNone ? (byte)0 : (byte)1;

    internal static PlayerModelRow Part(uint place, PlayerAttachment a, ItemId item, VisualColors? dyes)
    {
        var joint = BodyBoneNames.Of(a.Joint)![0];
        return new(place, item.Value, SourceOf(a), (byte)joint, (byte)((a.HideWhenDrawn ? 1 : 0) | (a.HideOriginal ? 2 : 0)),
            (byte)(dyes.HasValue ? 7 : 0), a.Rotation, a.Offset, a.Scale,
            PlaceColors.Rgb(dyes?.Color0) ?? 0, PlaceColors.Rgb(dyes?.Color1) ?? 0, PlaceColors.Rgb(dyes?.Color2) ?? 0);
    }

    internal PlayerAttachment Choice => new(BodyBoneNames.Name(Joint),
        Source >= 2 ? (EquipmentSlot)(Source - 2) : null, Source == 1 ? new ItemId(Item) : default)
    {
        HideWhenDrawn = (Flags & 1) != 0, HideOriginal = (Flags & 2) != 0,
        Rotation = Rotation, Offset = Offset, Scale = Scale,
    };

    internal static bool Unit(Quaternion q) => MathF.Abs(q.LengthSquared() - 1) < 0.001f;

    internal bool Valid => Unit(Rotation) && (Place == 0
        ? this == new PlayerModelRow(0, Item, 0, 0, 0, 0, Rotation, default, 0, 0, 0, 0)
        : (Source < 2 || Enum.IsDefined((EquipmentSlot)(Source - 2))) && (Source != 1 || Item != 0) &&
          Joint < BodyBoneNames.Joints && Flags <= 3 && Colours is 0 or 7 && (Main | Second | Third) <= 0xffffff &&
          Scale > 0 && float.IsFinite(Scale) && float.IsFinite(Offset.LengthSquared()));
}

internal static class PlayerModelWire
{
    private const int RowSize = 56;
    internal static byte[] Encode(EntityId player, PlayerModelRow[] rows)
    {
        var bytes = new byte[8 + rows.Length * RowSize];
        WriteUInt32LittleEndian(bytes, player.Value);
        WriteInt32LittleEndian(bytes.AsSpan(4), rows.Length);
        MemoryMarshal.AsBytes(rows.AsSpan()).CopyTo(bytes.AsSpan(8));
        return bytes;
    }

    internal static bool Decode(ReadOnlySpan<byte> body, out EntityId player, out PlayerModelRow[] rows)
    {
        player = default;
        rows = [];
        if (body.Length < 8 || ReadUInt32LittleEndian(body) == 0) return false;
        var n = ReadInt32LittleEndian(body[4..]);
        if (n is < 0 or > 256) return false;
        var end = 8 + n * RowSize;
        if (body.Length < end || body.Length - end > 3 || body[end..].IndexOfAnyExcept((byte)0) >= 0) return false;
        var decoded = MemoryMarshal.Cast<byte, PlayerModelRow>(body.Slice(8, n * RowSize));
        var places = new HashSet<uint>();
        foreach (var r in decoded)
            if (!r.Valid || !places.Add(r.Place)) return false;
        if (n > 255 && !places.Contains(0)) return false;
        player = new(ReadUInt32LittleEndian(body));
        rows = decoded.ToArray();
        return true;
    }
}
