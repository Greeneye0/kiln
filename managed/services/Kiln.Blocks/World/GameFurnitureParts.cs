// SPDX-License-Identifier: MIT
// The parts a placed piece of the game's furniture gets, and their values. This is the one place for them. FurnitureParts (the parts that make a *template* a chest,
// a seat or a bed) is the list for props of a mod's own: once it is in this tree, what both need is read from it here and the names below go. What a live piece can
// get is less than that list: the game reads a chair's lock, water check and villager mark from the template only, so a piece has none of them.
namespace Kiln;

internal static class GameFurnitureParts
{
    /// <summary>InteractionAttachment: the place a guest takes on the piece. The prompt's three parts are Offers'.</summary>
    internal const uint Place = 0xB5E29B48u;

    /// <summary>The slots of the game's largest storage box.</summary>
    internal const int LargestBox = 72;

    private const string PlaceType = "keen::ecs::InteractionAttachment";

    /// <summary>The place's bytes, laid out as the running build has them; null with the reason on a build that has them in another way.</summary>
    internal static byte[]? Seat(SpotBlock spot, out string why)
    {
        why = "";
        try
        {
            if (!GameTypes.Available || GameTypes.Find(PlaceType) is not { Kind: GameTypeKind.Struct, Size: > 0 and <= 1024 } type)
            {
                why = $"this game build's {PlaceType} can't be read";
                return null;
            }
            // float3 metres in the piece's own axes, and a quaternion about its vertical; the rest stays zero
            if (OffsetOf(type, "guestOffset.localOffset", 12) is not { } at || OffsetOf(type, "guestOffset.orientationOffset", 16) is not { } turned)
            {
                why = $"this game build has another {PlaceType}";
                return null;
            }
            return Seat(spot, type.Size, at, turned);
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException)
        {
            why = $"this game build's {PlaceType} can't be read: {e.Message}";
            return null;
        }
    }

    /// <summary>The place's bytes by its layout: its size, and where the offset and the turn are. Pure.</summary>
    internal static byte[] Seat(SpotBlock spot, int size, int at, int turned)
    {
        var b = new byte[size];
        BitConverter.TryWriteBytes(b.AsSpan(at), spot.At.X);
        BitConverter.TryWriteBytes(b.AsSpan(at + 4), spot.At.Y);
        BitConverter.TryWriteBytes(b.AsSpan(at + 8), spot.At.Z);
        var half = spot.Facing * Math.PI / 360;
        BitConverter.TryWriteBytes(b.AsSpan(turned + 4), (float)Math.Sin(half));
        BitConverter.TryWriteBytes(b.AsSpan(turned + 12), (float)Math.Cos(half));
        return b;
    }

    private static int? OffsetOf(GameType type, string path, int size)
    {
        var offset = 0;
        foreach (var name in path.Split('.'))
        {
            var found = type.AllFields.Where(f => f.Name == name).ToArray();
            if (found.Length != 1) return null;
            offset += found[0].Offset;
            type = found[0].Type.Resolved;
        }
        return type.Size == size ? offset : null;
    }
}
