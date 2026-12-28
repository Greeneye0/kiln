// SPDX-License-Identifier: MIT
// The parts a placed piece of the game's furniture gets, and their values. This is the one place for them. FurnitureParts is the list for a *template*, which a prop of
// a mod's own is: it takes whole parts over from the game's chest, chair or bed. A piece whose template stays the game's gets fewer: only what makes it one, never a
// look (it has its own), and not what the game reads from the template alone (a chair's lock, water check and villager mark).
namespace Kiln;

internal static class GameFurnitureParts
{
    /// <summary>InteractionAttachment: the place a guest takes on the piece. The prompt's three parts are Offers'.</summary>
    internal const uint Place = 0xB5E29B48u;

    /// <summary>An inventory's three parts: how many slots it has, the mark that makes the game set it up (which it takes off again), and whether it is empty.</summary>
    internal const uint Inventory = 0xC24DF82Au, InventoryStart = 0xB4AD5EC0u, InventoryState = 0x37C4CFE7u;

    /// <summary>The slots of the game's largest storage box.</summary>
    internal const int LargestBox = 72;

    /// <summary>The game's storage boxes, by the item that places each: what a filled piece is in the save.</summary>
    internal static readonly (string Item, int Slots)[] Boxes =
    [
        ("Prop_Storage_16_T0_Box_DISABLED", 16), (FurnitureParts.Chest["item:".Length..], 24), ("Prop_Storage_32_T2_Box", 32), ("Prop_Storage_40_T3_Box", 40),
        ("Prop_Storage_56_T4_Box", 56), ("Prop_Storage_72_T6_Magic", 72),
    ];

    private const string PlaceType = "keen::ecs::InteractionAttachment", InventoryType = "keen::ecs::InventorySetup",
        StartType = "keen::ecs::InventorySetupInit", StateType = "keen::ecs::InventoryEmptyState", FlagsType = "keen::ecs::InventoryFlags";

    /// <summary>An inventory's parts, in the order they go on a piece: the setup last, so that the game finds everything when it sets it up.</summary>
    internal sealed record Storage(IReadOnlyList<(uint Kind, byte[] Bytes)> Parts, int SlotsAt, int ReadyAt, int EmptyAt)
    {
        internal const int State = 0, Start = 1, Setup = 2;
        internal SavedFurniture Saved(Guid template, uint item, int slots, string? title) => new(template, item, slots, Parts, Setup, SlotsAt, State, EmptyAt, title);
    }

    /// <summary>A chest's inventory of so many slots, as the game's own boxes have theirs, laid out as the running build has it; null with the reason on a build that has it in another
    /// way.</summary>
    internal static Storage? Chest(int slots, out string why)
    {
        why = "";
        try
        {
            if (!GameTypes.Available) why = "the game's types can't be read";
            else if (GameTypes.Find(InventoryType) is not { Kind: GameTypeKind.Struct } setup || GameTypes.Find(StateType) is not { Kind: GameTypeKind.Struct } state ||
                GameTypes.Find(StartType) is not { Kind: GameTypeKind.Struct } start || setup.Hash != Inventory || state.Hash != InventoryState || start.Hash != InventoryStart)
                why = $"this game build's {InventoryType} can't be read";
            else if (OffsetOf(setup, "genericSlotCount", 1) is not { } generic || OffsetOf(setup, "availableSlotCount", 1) is not { } available ||
                OffsetOf(setup, "isInitialized", 1) is not { } ready || OffsetOf(setup, "inventoryFlags", 1) is not { } flags || OffsetOf(state, "isEmpty", 1) is not { } empty ||
                Bit("ShowContentPreview") is not { } preview || Bit("IndestructibleWhileNotEmpty") is not { } holds)
                why = $"this game build has another {InventoryType}";
            else
            {
                byte[] inventory = Blank(setup), emptiness = Blank(state);
                inventory[generic] = inventory[available] = (byte)slots;
                inventory[flags] = (byte)(preview | holds);
                inventory[ready] = 0;
                emptiness[empty] = 1;
                return new Storage([(InventoryState, emptiness), (InventoryStart, Blank(start)), (Inventory, inventory)], generic, ready, empty);
            }
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException)
        {
            why = $"this game build's {InventoryType} can't be read: {e.Message}";
        }
        return null;

        static byte[] Blank(GameType type) => type.Defaults is { } d && d.Length == type.Size ? d : new byte[type.Size];
        static int? Bit(string name) => GameTypes.Find(FlagsType)?.EnumValues.Where(v => v.Name == name).Select(v => (int?)(1 << (int)v.Value)).FirstOrDefault();
    }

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
